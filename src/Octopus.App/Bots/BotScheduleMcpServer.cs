using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Octopus.App.Collab;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Bots;

namespace Octopus.App.Bots;

/// <summary>
/// The <c>octopus-bot</c> MCP server: lets a bot schedule its own future work through <see cref="BotScheduler"/>, the
/// same way for every agent. Only bot chats get it: tokens are issued for bot chats alone, and every call checks again
/// that the caller is a chat of a bot.
/// </summary>
public sealed class BotScheduleMcpServer : ICollabToolHandler, IDisposable
{
    public const string ServerName = "octopus-bot";

    private const string Instructions =
        "Octopus bot tools. Use schedule_create to run a prompt in this bot at a later time or on a recurring cron schedule " +
        "(reminders, daily reports, periodic checks). Octopus saves schedules with the bot and delivers each run into this chat, " +
        "so they survive closing the chat and restarting. Prefer these over any built-in, session-only cron tool. " +
        "Use schedule_list to see schedules and schedule_delete to cancel one.";

    private readonly object _gate = new();
    private Dictionary<string, string> _openChatOwners = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _chatCloseEpochs = new(StringComparer.Ordinal);
    private readonly CollabMcpServer _server;
    private readonly IBotService _bots;
    private readonly BotScheduler _scheduler;
    private readonly TimeProvider _time;
    private bool _disposed;

    public BotScheduleMcpServer(IBotService bots, BotScheduler scheduler, TimeProvider? time = null)
    {
        _bots = bots;
        _scheduler = scheduler;
        _time = time ?? TimeProvider.System;
        _server = new CollabMcpServer(ServerName, Instructions, BuildToolSchemas);
        _server.AttachHandler(this);
        RefreshOpenChatsSnapshot(revokedBot: null, revokedChatId: null);
        _bots.Changed += OnBotsChanged;
    }

    public bool Start() => _server.Start();

    /// <summary>The MCP server entry for one open bot chat's ACP session, or null when the chat is closed, unowned, or shutting down.</summary>
    public AcpMcpServerConfig? BuildAcpServerConfig(string chatId) =>
        BuildAcpServerConfigOnUi(chatId, CollabMcpServer.AcpDefaultLeaseId)?.Config;

    private sealed class PendingLeaseHandoff
    {
        private const int StatePending = 0;
        private const int StateDelivered = 1;
        private const int StateCanceled = 2;

        private int _state = StatePending;
        private readonly TaskCompletionSource<(AcpMcpServerConfig Config, IDisposable Lease)?> _tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<(AcpMcpServerConfig Config, IDisposable Lease)?> Task => _tcs.Task;

        public bool IsCanceled => Volatile.Read(ref _state) == StateCanceled;

        public void Cancel(CancellationToken cancellationToken)
        {
            if (Interlocked.CompareExchange(ref _state, StateCanceled, StatePending) == StatePending)
            {
                _tcs.TrySetCanceled(cancellationToken);
            }
        }

        public void Complete((AcpMcpServerConfig Config, IDisposable Lease)? issued)
        {
            if (Interlocked.CompareExchange(ref _state, StateDelivered, StatePending) == StatePending)
            {
                if (!_tcs.TrySetResult(issued))
                {
                    issued?.Lease.Dispose();
                }
            }
            else
            {
                issued?.Lease.Dispose();
            }
        }

        public void Fail(Exception exception)
        {
            if (Interlocked.CompareExchange(ref _state, StateDelivered, StatePending) == StatePending)
            {
                _tcs.TrySetException(exception);
            }
        }
    }

    internal int GetActiveLeaseCount(string chatId) => _server.GetActiveLeaseCount(chatId);

    internal Task<(AcpMcpServerConfig Config, IDisposable Lease)?> TryBuildAcpServerConfigLeaseAsync(
        string chatId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(chatId))
        {
            return Task.FromResult<(AcpMcpServerConfig Config, IDisposable Lease)?>(null);
        }
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<(AcpMcpServerConfig Config, IDisposable Lease)?>(cancellationToken);
        }
        if (Dispatcher.UIThread.CheckAccess())
        {
            var issued = BuildAcpServerConfigOnUi(chatId, leaseId: null, cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                issued?.Lease.Dispose();
                return Task.FromCanceled<(AcpMcpServerConfig Config, IDisposable Lease)?>(cancellationToken);
            }
            return Task.FromResult(issued);
        }
        // Inspect IBotService on the UI thread so concurrent bot/chat list mutations cannot throw InvalidOperationException.
        return MarshalLeaseIssuanceAsync(
            ct => BuildAcpServerConfigOnUi(chatId, leaseId: null, ct),
            static (work, ct) => Dispatcher.UIThread.InvokeAsync(work, DispatcherPriority.Normal, ct).GetTask(),
            cancellationToken);
    }

    internal static async Task<(AcpMcpServerConfig Config, IDisposable Lease)?> MarshalLeaseIssuanceAsync(
        Func<CancellationToken, (AcpMcpServerConfig Config, IDisposable Lease)?> issueOnOwnerThread,
        Func<Action, CancellationToken, Task> scheduleOnOwnerThread,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var handoff = new PendingLeaseHandoff();
        using var registration = cancellationToken.Register(
            static state =>
            {
                var (h, ct) = ((PendingLeaseHandoff, CancellationToken))state!;
                h.Cancel(ct);
            },
            (handoff, cancellationToken));

        Task scheduled;
        try
        {
            scheduled = scheduleOnOwnerThread(() =>
            {
                if (handoff.IsCanceled || cancellationToken.IsCancellationRequested)
                {
                    handoff.Cancel(cancellationToken);
                    return;
                }
                try
                {
                    var issued = issueOnOwnerThread(cancellationToken);
                    handoff.Complete(issued);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    handoff.Cancel(cancellationToken);
                }
                catch (Exception ex)
                {
                    handoff.Fail(ex);
                }
            }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            handoff.Cancel(cancellationToken);
            throw;
        }
        catch (Exception ex)
        {
            handoff.Fail(ex);
            throw;
        }

        _ = scheduled.ContinueWith(
            static (t, state) =>
            {
                var (h, ct) = ((PendingLeaseHandoff, CancellationToken))state!;
                if (t.IsCanceled)
                {
                    h.Cancel(ct);
                }
                else if (t.IsFaulted && t.Exception is { } agg)
                {
                    h.Fail(agg.InnerException ?? agg);
                }
                else
                {
                    h.Complete(null);
                }
            },
            (handoff, cancellationToken),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        var accepted = await handoff.Task.ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested)
        {
            accepted?.Lease.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
        }
        return accepted;
    }

    private (AcpMcpServerConfig Config, IDisposable Lease)? BuildAcpServerConfigOnUi(
        string chatId,
        string? leaseId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(chatId) || cancellationToken.IsCancellationRequested) return null;
        var forwarder = ItemLaunchService.ResolveForwarderPath();
        lock (_gate)
        {
            if (_disposed || cancellationToken.IsCancellationRequested || !_openChatOwners.ContainsKey(chatId)) return null;
            var epochBefore = _chatCloseEpochs.GetValueOrDefault(chatId);
            var issued = _server.TryBuildAcpServerConfigLease(chatId, forwarder, leaseId);
            if (issued is null) return null;
            if (_disposed
                || cancellationToken.IsCancellationRequested
                || _chatCloseEpochs.GetValueOrDefault(chatId) != epochBefore
                || !_openChatOwners.ContainsKey(chatId))
            {
                issued.Value.Lease.Dispose();
                return null;
            }
            return issued;
        }
    }

    /// <summary>Revokes all schedule MCP bearer tokens bound to <paramref name="chatId"/>.</summary>
    public void RevokeToken(string chatId)
    {
        if (string.IsNullOrWhiteSpace(chatId)) return;
        lock (_gate)
        {
            _server.RevokeToken(chatId);
        }
    }

    private void OnBotsChanged(object? sender, BotChangedEventArgs e)
    {
        if (e.Kind is not (BotChangeKind.Bots or BotChangeKind.Chats or BotChangeKind.ActiveChat))
        {
            return;
        }
        var removedBot = e.Kind == BotChangeKind.Bots && e.Bot is { } bot && _bots.Bots.All(b => b.Id != bot.Id)
            ? bot
            : null;
        var closedChatId = e.Kind == BotChangeKind.Chats ? e.Chat?.Id : null;
        RefreshOpenChatsSnapshot(removedBot, closedChatId);
    }

    private void RefreshOpenChatsSnapshot(BotDefinition? revokedBot, string? revokedChatId)
    {
        // Build the immutable open-chat snapshot on the mutating/UI thread so background ACP startup calls never
        // enumerate live mutable List<T> collections in JsonBotStore.Current.Bots.
        var next = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var bot in _bots.Bots)
        {
            foreach (var chat in bot.Chats)
            {
                if (chat.IsOpen && chat.Status != BotChatStatus.Closed)
                {
                    next[chat.Id] = bot.Id;
                }
            }
        }

        lock (_gate)
        {
            if (_disposed) return;
            foreach (var (chatId, previousOwner) in _openChatOwners)
            {
                if (!next.TryGetValue(chatId, out var currentOwner)
                    || !string.Equals(previousOwner, currentOwner, StringComparison.Ordinal))
                {
                    BumpChatCloseEpochLocked(chatId);
                    _server.RevokeToken(chatId);
                }
            }
            if (!string.IsNullOrWhiteSpace(revokedChatId) && !next.ContainsKey(revokedChatId))
            {
                BumpChatCloseEpochLocked(revokedChatId);
                _server.RevokeToken(revokedChatId);
            }
            if (revokedBot is not null)
            {
                foreach (var chat in revokedBot.Chats)
                {
                    if (!next.ContainsKey(chat.Id))
                    {
                        BumpChatCloseEpochLocked(chat.Id);
                        _server.RevokeToken(chat.Id);
                    }
                }
            }
            _openChatOwners = next;
        }
    }

    private void BumpChatCloseEpochLocked(string chatId) =>
        _chatCloseEpochs[chatId] = _chatCloseEpochs.GetValueOrDefault(chatId) + 1;
    private BotDefinition? FindOpenBotByChatId(string chatId)
    {
        if (string.IsNullOrWhiteSpace(chatId)) return null;
        var bot = _bots.FindBotByChatId(chatId);
        if (bot is null) return null;
        var chat = bot.Chats.FirstOrDefault(c => string.Equals(c.Id, chatId, StringComparison.Ordinal));
        return chat is { IsOpen: true } && chat.Status != BotChatStatus.Closed ? bot : null;
    }

    public async Task<JsonObject> CallToolAsync(string callerItemId, string toolName, JsonObject? arguments, CancellationToken cancellationToken)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            return await CallOnUiAsync(callerItemId, toolName, arguments).ConfigureAwait(true);
        }
        return await Dispatcher.UIThread.InvokeAsync(() => CallOnUiAsync(callerItemId, toolName, arguments)).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal Task<JsonObject> CallOnUiAsync(string callerItemId, string toolName, JsonObject? args)
    {
        var bot = FindOpenBotByChatId(callerItemId);
        if (bot is null)
        {
            return Task.FromResult(Error("These tools are only available inside an open Octopus bot chat."));
        }

        try
        {
            return Task.FromResult(toolName switch
            {
                "schedule_create" => Create(bot, callerItemId, args),
                "schedule_list" => List(bot.Id),
                "schedule_delete" => Delete(bot.Id, Str(args, "id")),
                _ => Error($"Unknown tool: {toolName}"),
            });
        }
        catch (ArgumentException ex)
        {
            return Task.FromResult(Error(ex.Message));
        }
    }

    private JsonObject Create(BotDefinition bot, string chatId, JsonObject? args)
    {
        var prompt = Str(args, "prompt") ?? "";
        var cron = Str(args, "cron");
        var runAtText = Str(args, "run_at");
        DateTimeOffset? runAt = null;
        if (!string.IsNullOrWhiteSpace(runAtText))
        {
            runAt = ParseLocalTime(runAtText)
                ?? throw new ArgumentException($"run_at '{runAtText}' is not an ISO 8601 date-time such as 2026-11-27T09:00.");
        }

        var schedule = _scheduler.Create(bot.Id, prompt, cron, runAt, Str(args, "title"), chatId, createdBy: "agent");
        var next = schedule.NextRunAt is { } n ? FormatLocal(n) : "unknown";
        var kind = schedule.IsRecurring ? $"recurring ({schedule.Cron})" : "one-shot";
        return Text($"Scheduled {kind} run {schedule.Id}. Next run: {next} (local time). Octopus will send the prompt into this chat; it is saved with the bot and shown in the bot panel. Cancel with schedule_delete id={schedule.Id}.");
    }

    private JsonObject List(string botId)
    {
        var bot = _bots.Bots.FirstOrDefault(b => b.Id == botId);
        var schedules = bot?.Schedules ?? [];
        if (schedules.Count == 0) return Text("No schedules.");

        var sb = new StringBuilder();
        foreach (var s in schedules.OrderBy(s => s.IsBuiltIn).ThenBy(s => s.NextRunAt ?? DateTimeOffset.MaxValue))
        {
            sb.Append("- ").Append(s.Id);
            if (s.IsBuiltIn) sb.Append(" [built-in, owner controls it]");
            sb.Append(s.IsRecurring ? $" cron \"{s.Cron}\"" : $" once at {(s.RunAt is { } at ? FormatLocal(at) : "?")}");
            sb.Append(s.Enabled ? (s.NextRunAt is { } n ? $", next {FormatLocal(n)}" : "") : ", off");
            if (s.LastRunStatus is { } status) sb.Append($", last run {status}");
            if (!string.IsNullOrWhiteSpace(s.Title)) sb.Append($", title \"{s.Title}\"");
            sb.Append(": ").AppendLine(Shorten(s.Prompt, 160));
        }
        return Text(sb.ToString().TrimEnd());
    }

    private JsonObject Delete(string botId, string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return Error("id is required.");
        var schedule = _bots.Bots.FirstOrDefault(b => b.Id == botId)?.Schedules.FirstOrDefault(s => s.Id == id);
        if (schedule is null) return Error($"No schedule with id {id}.");
        if (schedule.IsBuiltIn) return Error("Built-in automations (look-around, memory maintenance) are switched on and off by the owner in the bot panel.");
        _scheduler.Delete(botId, id);
        return Text($"Deleted schedule {id}.");
    }

    private DateTimeOffset? ParseLocalTime(string text)
    {
        var styles = DateTimeStyles.AllowWhiteSpaces;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, styles, out var withOffset)
            && (text.EndsWith('Z') || text.LastIndexOfAny(['+', '-']) > 9))
        {
            return withOffset;
        }
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, styles, out var local))
        {
            var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
            return new DateTimeOffset(unspecified, _time.LocalTimeZone.GetUtcOffset(unspecified));
        }
        return null;
    }

    private string FormatLocal(DateTimeOffset at) =>
        TimeZoneInfo.ConvertTime(at, _time.LocalTimeZone).ToString("yyyy-MM-dd HH:mm (ddd)", CultureInfo.InvariantCulture);

    private static string Shorten(string text, int max)
    {
        var single = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return single.Length > max ? single[..max] + "…" : single;
    }

    private static string? Str(JsonObject? args, string name)
    {
        if (args?[name] is not JsonValue v) return null;
        return v.TryGetValue<string>(out var s) ? s : v.ToJsonString();
    }

    private static JsonObject Text(string text) => new()
    {
        ["content"] = new JsonArray { (JsonNode)new JsonObject { ["type"] = "text", ["text"] = text } },
    };

    private static JsonObject Error(string text)
    {
        var result = Text(text);
        result["isError"] = true;
        return result;
    }

    public static JsonArray BuildToolSchemas() => new(
        Tool(
            "schedule_create",
            "Schedule a prompt to run in this bot later. Give `cron` for a recurring run (standard 5-field cron in the owner's local time, e.g. \"3 9 * * *\" every day at 09:03, \"0 9 * * 1-5\" weekdays at 09:00) or `run_at` for a single run (ISO 8601 local date-time, e.g. \"2026-11-27T15:30\"). At each run Octopus sends the prompt into this chat as a new message, so write it as an instruction to yourself (e.g. \"Remind the owner to tidy up their documents.\"). Saved with the bot; runs while Octopus is open.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["prompt"] = new JsonObject { ["type"] = "string", ["description"] = "What to do at each run." },
                    ["cron"] = new JsonObject { ["type"] = "string", ["description"] = "Recurring: 5-field cron in local time." },
                    ["run_at"] = new JsonObject { ["type"] = "string", ["description"] = "One-shot: ISO 8601 local date-time." },
                    ["title"] = new JsonObject { ["type"] = "string", ["description"] = "Short label for the owner's panel (optional)." },
                },
                ["required"] = new JsonArray("prompt"),
            }),
        Tool(
            "schedule_list",
            "List this bot's schedules with their ids, timing, next run and last result.",
            new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }),
        Tool(
            "schedule_delete",
            "Cancel one of this bot's schedules by id.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["id"] = new JsonObject { ["type"] = "string", ["description"] = "Schedule id from schedule_create or schedule_list." },
                },
                ["required"] = new JsonArray("id"),
            }));

    private static JsonObject Tool(string name, string description, JsonObject inputSchema) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = inputSchema,
    };

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _server.Dispose();
        }
        _bots.Changed -= OnBotsChanged;
    }
}
