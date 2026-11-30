using System.Globalization;
using System.Text.Json;
using Octopus.Core.Bots;
using Octopus.Platform;

namespace Octopus.Storage;

/// <summary>
/// Stores Bot definitions, chats, connectors, and work items in <c>&lt;DataDirectory&gt;/bots.json</c>.
/// <see cref="Update"/> updates <see cref="Current"/> immediately and debounces disk writes onto a pool thread,
/// avoiding synchronous <c>FlushFileBuffers</c> stalls on the UI thread (for example when closing a tab updates both
/// chat state and dock layout). <see cref="Flush"/> and <see cref="Dispose"/> persist any pending change immediately.
/// </summary>
public sealed class JsonBotStore(IAppPaths paths) : IBotStore, IDisposable
{
    private static readonly TimeSpan WriteDelay = TimeSpan.FromMilliseconds(400);

    private readonly string _path = Path.Combine(paths.DataDirectory, "bots.json");
    private readonly object _gate = new();
    private readonly object _writeGate = new();
    private Timer? _timer;
    private volatile bool _loaded;
    private bool _dirty;
    private bool _disposed;

    public BotsDocument Current
    {
        get
        {
            EnsureLoaded();
            return field;
        }
        private set;
    } = new();

    public Exception? LastError { get; private set; }

    public event EventHandler? Changed;

    public void Load()
    {
        Flush();
        lock (_gate)
        {
            Current = Read();
            _loaded = true;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Update(Action<BotsDocument> mutate)
    {
        var writeNow = false;
        lock (_gate)
        {
            if (!_loaded)
            {
                Current = Read();
                _loaded = true;
            }
            mutate(Current);
            Current = Normalize(Current);
            _dirty = true;
            if (_disposed)
            {
                writeNow = true;
            }
            else
            {
                _timer ??= new Timer(_ => WritePending());
                _timer.Change(WriteDelay, Timeout.InfiniteTimeSpan);
            }
        }
        if (writeNow)
        {
            WritePending();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Flush()
    {
        lock (_gate)
        {
            _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        WritePending();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
        WritePending();
    }

    private void WritePending()
    {
        lock (_writeGate)
        {
            byte[] utf8;
            lock (_gate)
            {
                if (!_dirty)
                {
                    return;
                }
                _dirty = false;
                utf8 = JsonSerializer.SerializeToUtf8Bytes(Current, OctopusJsonContext.FileTypeInfo<BotsDocument>());
            }
            try
            {
                AtomicFile.WriteAllBytes(_path, utf8);
                LastError = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                LastError = e;
                lock (_gate)
                {
                    _dirty = true;
                }
            }
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded) return;
        lock (_gate)
        {
            if (_loaded) return;
            Current = Read();
            _loaded = true;
        }
    }

    private BotsDocument Read()
    {
        if (!File.Exists(_path) || !AtomicFile.TryReadAllText(_path, out var text)) return new BotsDocument();
        try
        {
            return Normalize(JsonSerializer.Deserialize(text, OctopusJsonContext.FileTypeInfo<BotsDocument>()));
        }
        catch (JsonException)
        {
            AtomicFile.Quarantine(_path);
            return new BotsDocument();
        }
    }

    public static BotsDocument Normalize(BotsDocument? document)
    {
        document ??= new BotsDocument();
        document.Version = Math.Max(1, document.Version);
        document.Bots ??= [];

        var bots = document.Bots;
        var seenIds = new HashSet<string>(Math.Max(bots.Count, 4), StringComparer.Ordinal);
        var writeIdx = 0;
        for (var i = 0; i < bots.Count; i++)
        {
            var b = bots[i];
            if (b is null || string.IsNullOrWhiteSpace(b.Id))
            {
                continue;
            }
            var trimmedId = TrimIfNeeded(b.Id);
            if (!seenIds.Add(trimmedId))
            {
                continue;
            }
            b.Id = trimmedId;
            if (writeIdx != i) bots[writeIdx] = b;
            writeIdx++;
        }
        if (writeIdx < bots.Count)
        {
            bots.RemoveRange(writeIdx, bots.Count - writeIdx);
        }

        var hasActiveBot = false;
        var allSlugsAlreadyValidAndUnique = true;
        var fastSlugs = new HashSet<string>(Math.Max(bots.Count, 4), StringComparer.OrdinalIgnoreCase);

        for (var bi = 0; bi < bots.Count; bi++)
        {
            var bot = bots[bi];
            if (document.ActiveBotId is not null && string.Equals(bot.Id, document.ActiveBotId, StringComparison.Ordinal))
            {
                hasActiveBot = true;
            }

            bot.Name = string.IsNullOrWhiteSpace(bot.Name) ? "Bot" : TrimIfNeeded(bot.Name);
            bot.AgentId = string.IsNullOrWhiteSpace(bot.AgentId) ? "claude" : TrimIfNeeded(bot.AgentId);
            bot.Color = string.IsNullOrWhiteSpace(bot.Color) ? BotCatalog.AvatarPalette[0] : TrimIfNeeded(bot.Color);
            bot.Chats ??= [];
            bot.Connectors ??= [];
            bot.Items ??= [];

            if (allSlugsAlreadyValidAndUnique)
            {
                if (!IsAlreadyCleanSlug(bot.Slug) || !fastSlugs.Add(bot.Slug!))
                {
                    allSlugsAlreadyValidAndUnique = false;
                }
            }

            var chats = bot.Chats;
            if (chats.Count > 0)
            {
                seenIds.Clear();
                var cw = 0;
                var hasHomeChat = false;
                var hasActiveChat = false;
                string? firstHomeChatId = null;

                for (var i = 0; i < chats.Count; i++)
                {
                    var chat = chats[i];
                    if (chat is null || string.IsNullOrWhiteSpace(chat.Id)) continue;
                    var cid = TrimIfNeeded(chat.Id);
                    if (!seenIds.Add(cid)) continue;
                    chat.Id = cid;
                    chat.Title = string.IsNullOrWhiteSpace(chat.Title)
                        ? (chat.Kind == BotChatKind.Home ? "Home Chat" : "Chat")
                        : TrimIfNeeded(chat.Title);
                    if (chat.LastActivityAt == default)
                    {
                        chat.LastActivityAt = chat.CreatedAt == default ? DateTimeOffset.UtcNow : chat.CreatedAt;
                    }
                    if (firstHomeChatId is null && chat.Kind == BotChatKind.Home) firstHomeChatId = cid;
                    if (bot.HomeChatId is not null && string.Equals(cid, bot.HomeChatId, StringComparison.Ordinal)) hasHomeChat = true;
                    if (bot.ActiveChatId is not null && string.Equals(cid, bot.ActiveChatId, StringComparison.Ordinal)) hasActiveChat = true;
                    if (cw != i) chats[cw] = chat;
                    cw++;
                }
                if (cw < chats.Count) chats.RemoveRange(cw, chats.Count - cw);

                if (bot.HomeChatId is not null && !hasHomeChat)
                {
                    bot.HomeChatId = firstHomeChatId;
                }
                if (bot.ActiveChatId is not null && !hasActiveChat)
                {
                    bot.ActiveChatId = bot.HomeChatId ?? (chats.Count > 0 ? chats[0].Id : null);
                }
            }
            else
            {
                if (bot.HomeChatId is not null) bot.HomeChatId = null;
                if (bot.ActiveChatId is not null) bot.ActiveChatId = null;
            }

            var conns = bot.Connectors;
            if (conns.Count > 0)
            {
                seenIds.Clear();
                var kw = 0;
                for (var i = 0; i < conns.Count; i++)
                {
                    var c = conns[i];
                    if (c is null || string.IsNullOrWhiteSpace(c.Id)) continue;
                    if (!seenIds.Add(TrimIfNeeded(c.Id))) continue;
                    if (kw != i) conns[kw] = c;
                    kw++;
                }
                if (kw < conns.Count) conns.RemoveRange(kw, conns.Count - kw);
            }

            var items = bot.Items;
            if (items.Count > 0)
            {
                seenIds.Clear();
                var iw = 0;
                for (var i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    if (item is null || string.IsNullOrWhiteSpace(item.Id)) continue;
                    if (!seenIds.Add(TrimIfNeeded(item.Id))) continue;
                    item.Options ??= [];
                    if (iw != i) items[iw] = item;
                    iw++;
                }
                if (iw < items.Count) items.RemoveRange(iw, items.Count - iw);
            }
        }

        if (!allSlugsAlreadyValidAndUnique)
        {
            // Assign/reserve slugs in priority order without reordering document.Bots:
            // explicit non-empty slugs first, then older bots first, then original list index.
            var usedSlugs = new HashSet<string>(bots.Count, StringComparer.OrdinalIgnoreCase);
            var slugOrder = bots
                .Select((bot, index) => (
                    Bot: bot,
                    Index: index,
                    HasExplicitSlug: !string.IsNullOrWhiteSpace(bot.Slug),
                    CreatedAt: bot.CreatedAt == default ? DateTimeOffset.MaxValue : bot.CreatedAt))
                .OrderByDescending(x => x.HasExplicitSlug)
                .ThenBy(x => x.CreatedAt)
                .ThenBy(x => x.Index);
            foreach (var entry in slugOrder)
            {
                entry.Bot.Slug = MakeUniqueSlug(entry.Bot.Slug, entry.Bot.Name, usedSlugs);
            }
        }

        if (document.ActiveBotId is not null && !hasActiveBot)
        {
            document.ActiveBotId = bots.Count > 0 ? bots[0].Id : null;
        }
        if (document.ActiveBotId is null && bots.Count > 0)
        {
            document.ActiveBotId = bots[0].Id;
        }

        return document;
    }

    private static string TrimIfNeeded(string value) =>
        value.Length > 0 && (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]))
            ? value.Trim()
            : value;

    private static bool IsAlreadyCleanSlug(string? slug)
    {
        if (string.IsNullOrEmpty(slug)) return false;
        if (slug[0] == '-' || slug[^1] == '-') return false;
        var prevDash = false;
        for (var i = 0; i < slug.Length; i++)
        {
            var ch = slug[i];
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                prevDash = false;
            }
            else if (ch == '-' && !prevDash)
            {
                prevDash = true;
            }
            else
            {
                return false;
            }
        }
        return true;
    }

    public static string SanitizeSlug(string? raw, string? fallbackName = null)
    {
        var source = string.IsNullOrWhiteSpace(raw) ? fallbackName ?? "" : raw;
        if (IsAlreadyCleanSlug(source))
        {
            return source;
        }
        var span = source.AsSpan().Trim();
        var chars = span.Length <= 128 ? stackalloc char[span.Length] : new char[span.Length];
        var len = 0;
        var lastDash = false;
        for (var i = 0; i < span.Length; i++)
        {
            var ch = char.ToLowerInvariant(span[i]);
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                chars[len++] = ch;
                lastDash = false;
            }
            else if ((ch is '-' or '_' or ' ') && len > 0 && !lastDash)
            {
                chars[len++] = '-';
                lastDash = true;
            }
        }
        while (len > 0 && chars[len - 1] == '-') len--;
        return len > 0 ? new string(chars[..len]) : "bot";
    }

    /// <summary>Allocates a unique slug against <paramref name="existingSlugs"/> (case-insensitive) without modifying any existing slug.</summary>
    public static string AllocateUniqueSlug(string? raw, string fallbackName, IEnumerable<string> existingSlugs)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (existingSlugs is not null)
        {
            foreach (var slug in existingSlugs)
            {
                if (!string.IsNullOrWhiteSpace(slug))
                {
                    used.Add(slug.Trim());
                }
            }
        }
        return MakeUniqueSlug(raw, fallbackName, used);
    }

    private static string MakeUniqueSlug(string? raw, string fallbackName, HashSet<string> used)
    {
        var baseSlug = SanitizeSlug(raw, fallbackName);
        if (used.Add(baseSlug))
        {
            return baseSlug;
        }

        var stem = StripDedupSuffix(baseSlug);
        var suffix = 2;
        while (true)
        {
            var candidate = $"{stem}-{suffix++}";
            if (used.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private static string StripDedupSuffix(string slug)
    {
        var lastDash = slug.LastIndexOf('-');
        if (lastDash <= 0 || lastDash >= slug.Length - 1)
        {
            return slug;
        }

        var tail = slug.AsSpan(lastDash + 1);
        if (tail[0] == '0')
        {
            return slug;
        }

        return int.TryParse(tail, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 2
            ? slug[..lastDash]
            : slug;
    }
}
