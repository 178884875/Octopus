using System.Collections.Specialized;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotGroupIssuesTests : IDisposable
{
    private readonly string _tempRoot = Directory.CreateTempSubdirectory("octopus-bot-group-issues-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempRoot, true);
        }
        catch (IOException)
        {
        }
    }

    // ---- Issue #43: Copyable messages & error text ----

    [AvaloniaFact]
    public async Task Issue43_OwnerMessagesAndBotTurnsExposeCopyableTextAndErrorFallback()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = CreateHarness();
        var botA = harness.CreateBot("Sage");
        var botB = harness.CreateBot("Atlas");
        var group = harness.Groups.CreateGroup(new CreateBotGroupRequest(
            "Copy Team",
            [botA.Id, botB.Id],
            new BotGroupReplyMode { Kind = BotGroupReplyModeKind.All }));

        var sent = await harness.Groups.SendMessageAsync(group.Id, group.Revision, "Please review PR #43", cancellationToken: ct);
        Assert.Equal(2, harness.Deliveries.Count);

        var dA = harness.Deliveries.Single(d => d.BotId == botA.Id);
        var dB = harness.Deliveries.Single(d => d.BotId == botB.Id);

        await harness.Groups.HandleTurnSettledAsync(dA.ChatId, dA.OperationId, "## Review\nLooks good!", cancelled: false, error: null);
        await harness.Groups.HandleTurnSettledAsync(dB.ChatId, dB.OperationId, null, cancelled: false, error: "Connection timed out");

        using var vm = harness.CreateRoomViewModel();
        Dispatcher.UIThread.RunJobs();
        var msgVm = Assert.Single(vm.Messages);

        // Owner message exposes full text for copy button & selection.
        Assert.True(msgVm.CanCopy);
        Assert.Equal("Please review PR #43", msgVm.CopyableText);
        Assert.Equal(sent.Id, msgVm.MessageId);

        // Completed bot turn exposes its markdown body as CopyableText.
        var turnA = Assert.Single(msgVm.Turns, t => t.BotId == botA.Id);
        Assert.True(turnA.CanCopy);
        Assert.True(turnA.HasBody);
        Assert.Equal("## Review\nLooks good!", turnA.CopyableText);

        // Failed bot turn with empty body falls back to ErrorText for CopyableText.
        var turnB = Assert.Single(msgVm.Turns, t => t.BotId == botB.Id);
        Assert.True(turnB.CanCopy);
        Assert.False(turnB.HasBody);
        Assert.True(turnB.HasError);
        Assert.Equal("Connection timed out", turnB.CopyableText);
    }

    // ---- Issue #44: Work mode / permission mode setting, persistence & auto-approval ----

    [Fact]
    public void Issue44_PermissionModeNormalizationAndJsonRoundTripAreAotSafe()
    {
        Assert.Equal(BotGroupPermissionModes.Auto, BotGroupPermissionModes.Normalize("auto"));
        Assert.Equal(BotGroupPermissionModes.Auto, BotGroupPermissionModes.Normalize("FULL"));
        Assert.Equal(BotGroupPermissionModes.Auto, BotGroupPermissionModes.Normalize("bypass"));
        Assert.Equal(BotGroupPermissionModes.AcceptEdits, BotGroupPermissionModes.Normalize("acceptEdits"));
        Assert.Equal(BotGroupPermissionModes.Ask, BotGroupPermissionModes.Normalize("ask"));
        Assert.Equal(BotGroupPermissionModes.ReadOnly, BotGroupPermissionModes.Normalize("plan"));
        Assert.Null(BotGroupPermissionModes.Normalize("default"));
        Assert.Null(BotGroupPermissionModes.Normalize(null));

        Assert.Equal(PermissionModes.Full, BotGroupPermissionModes.ToAgentPermissionMode(BotGroupPermissionModes.Auto));
        Assert.Equal(PermissionModes.AcceptEdits, BotGroupPermissionModes.ToAgentPermissionMode(BotGroupPermissionModes.AcceptEdits));
        Assert.Equal(PermissionModes.Default, BotGroupPermissionModes.ToAgentPermissionMode(BotGroupPermissionModes.Ask));
        Assert.Equal(PermissionModes.Plan, BotGroupPermissionModes.ToAgentPermissionMode(BotGroupPermissionModes.ReadOnly));
        Assert.Equal(PermissionModes.Plan, BotGroupPermissionModes.ToAgentPermissionMode(null, "read_only"));

        var doc = new BotGroupsDocument
        {
            Groups =
            [
                new BotGroupDefinition
                {
                    Id = "g1",
                    Name = "Ops",
                    PermissionMode = BotGroupPermissionModes.Auto,
                },
            ],
        };

        var json = JsonSerializer.Serialize(doc, OctopusJsonContext.FileTypeInfo<BotGroupsDocument>());
        var roundTripped = JsonSerializer.Deserialize(json, OctopusJsonContext.FileTypeInfo<BotGroupsDocument>());
        Assert.NotNull(roundTripped);
        Assert.Equal(BotGroupPermissionModes.Auto, Assert.Single(roundTripped!.Groups).PermissionMode);
    }

    [AvaloniaFact]
    public async Task Issue44_SetPermissionModePersistsPropagatesToMembersAndAutoApprovesSafeRequests()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = CreateHarness();
        var botA = harness.CreateBot("Sage");
        var botB = harness.CreateBot("Atlas");
        var group = harness.Groups.CreateGroup(new CreateBotGroupRequest("Deploy Team", [botA.Id, botB.Id]));
        var thread = await harness.Groups.CreateThreadAsync(group.Id, ct);

        // Start in "ask" mode: approvals must dock and wait for the owner.
        var askGroup = await harness.Groups.SetPermissionModeAsync(group.Id, BotGroupPermissionModes.Ask, ct);
        Assert.Equal(BotGroupPermissionModes.Ask, askGroup.PermissionMode);
        Assert.True(harness.AppliedPermissions.Count >= 4); // 2 main members + 2 thread members
        Assert.All(harness.AppliedPermissions, p => Assert.Equal(PermissionModes.Default, p.AgentPermissionMode));

        // Verify backing ProjectItem launch permissions were updated for both main room and thread chats.
        foreach (var member in askGroup.Members.Concat(thread.Members))
        {
            var backing = harness.Bots.GetGroupMemberBackingItem(member.BotId, member.ChatId);
            Assert.NotNull(backing);
            Assert.Equal(PermissionModes.Default, backing!.Launch?.Permission);
        }

        string? safeApprovedOption = null;
        string? warningApprovedOption = null;
        IReadOnlyList<AcpPermissionOption> options =
        [
            new() { OptionId = "opt-allow", Name = "Allow once", Kind = "allow_once" },
            new() { OptionId = "opt-reject", Name = "Reject", Kind = "reject_once" },
        ];

        var safePending = new BotGroupPendingApproval(
            "ap-safe",
            group.Id,
            null,
            botA.Id,
            botA.Name,
            botA.Color,
            askGroup.Members.Single(m => m.BotId == botA.Id).ChatId,
            "Edit Program.cs",
            "Modify lines 10-20",
            warningMessage: null,
            options,
            opt => { safeApprovedOption = opt; return true; });

        var warningPending = new BotGroupPendingApproval(
            "ap-warn",
            group.Id,
            null,
            botB.Id,
            botB.Name,
            botB.Color,
            askGroup.Members.Single(m => m.BotId == botB.Id).ChatId,
            "Run destructive command",
            "rm -rf /tmp/foo",
            warningMessage: "Requires explicit confirmation",
            options,
            opt => { warningApprovedOption = opt; return true; });

        Assert.True(harness.Groups.RegisterPendingApproval(safePending));
        Assert.True(harness.Groups.RegisterPendingApproval(warningPending));
        Assert.Equal(2, harness.Groups.GetPendingApprovals(group.Id).Count);

        // Switch group to Auto-approve: propagates Full permission, retroactively approves safe pending request,
        // and keeps security-warning requests docked for manual confirmation.
        harness.AppliedPermissions.Clear();
        var autoGroup = await harness.Groups.SetPermissionModeAsync(group.Id, BotGroupPermissionModes.Auto, ct);
        Assert.Equal(BotGroupPermissionModes.Auto, autoGroup.PermissionMode);
        Assert.All(harness.AppliedPermissions, p => Assert.Equal(PermissionModes.Full, p.AgentPermissionMode));
        Assert.Equal("opt-allow", safeApprovedOption);
        Assert.Null(warningApprovedOption);
        var remaining = Assert.Single(harness.Groups.GetPendingApprovals(group.Id));
        Assert.Equal("ap-warn", remaining.ApprovalId);

        // Subsequent safe approvals in Auto mode are auto-approved immediately without docking.
        string? nextAutoOption = null;
        var nextSafe = new BotGroupPendingApproval(
            "ap-safe-2",
            group.Id,
            null,
            botA.Id,
            botA.Name,
            botA.Color,
            autoGroup.Members.Single(m => m.BotId == botA.Id).ChatId,
            "Write test file",
            "tests/FooTests.cs",
            warningMessage: null,
            options,
            opt => { nextAutoOption = opt; return true; });

        Assert.False(harness.Groups.RegisterPendingApproval(nextSafe));
        Assert.Equal("opt-allow", nextAutoOption);

        // Delivering a new turn in Auto mode also propagates Full permission before delivery.
        harness.AppliedPermissions.Clear();
        await harness.Groups.SendMessageAsync(group.Id, autoGroup.Revision, "@Sage run tests", cancellationToken: ct);
        Assert.Contains(harness.AppliedPermissions, p => p.BotId == botA.Id && p.AgentPermissionMode == PermissionModes.Full);

        // ViewModel picker reflects persisted mode and can switch mode via choice command.
        using var vm = harness.CreateRoomViewModel();
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.IsAutoApproveMode);
        Assert.Equal(5, vm.PermissionModeChoices.Count);
        var readOnlyChoice = Assert.Single(vm.PermissionModeChoices, c => c.Mode == BotGroupPermissionModes.ReadOnly);
        await readOnlyChoice.SelectCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(BotGroupPermissionModes.ReadOnly, harness.Groups.FindGroup(group.Id)!.PermissionMode);
        Assert.True(vm.IsReadOnlyMode);
    }

    // ---- Issue #52: Throttled streaming coalescing, in-place mutation & plain-text threshold ----

    [AvaloniaFact]
    public async Task Issue52_StreamingUpdatesCoalesceInPlaceWithoutRebuildingMessagesAndSwitchToPlainTextAboveThreshold()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = CreateHarness();
        var botA = harness.CreateBot("Sage");
        var group = harness.Groups.CreateGroup(new CreateBotGroupRequest("Perf Room", [botA.Id]));

        using var vm = harness.CreateRoomViewModel();
        // Use a long throttle interval so rapid synchronous bursts stay buffered until explicit flush.
        vm.StreamingThrottleInterval = TimeSpan.FromSeconds(10);

        await harness.Groups.SendMessageAsync(group.Id, group.Revision, "@Sage generate a long report", cancellationToken: ct);
        Dispatcher.UIThread.RunJobs();
        var delivery = Assert.Single(harness.Deliveries);

        var initialMsg = Assert.Single(vm.Messages);
        var initialTurn = Assert.Single(initialMsg.Turns);
        Assert.True(initialTurn.IsRunning);

        var resetCount = 0;
        vm.Messages.CollectionChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Reset) resetCount++;
        };

        var bodyChanges = 0;
        var renderedMarkdownChanges = 0;
        initialTurn.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(BotGroupTurnItemViewModel.BodyMarkdown)) bodyChanges++;
            if (args.PropertyName == nameof(BotGroupTurnItemViewModel.RenderedMarkdown)) renderedMarkdownChanges++;
        };

        // Emit 50 rapid streaming deltas crossing the 2KB plain-text streaming threshold.
        var accumulated = "";
        for (var i = 1; i <= 50; i++)
        {
            accumulated += $"Line {i}: " + new string('x', 60) + "\n";
            harness.Groups.PublishStreamingPreview(group.Id, null, delivery.OperationId, accumulated);
        }

        // Before flush, nothing spammed the UI thread yet.
        Assert.Equal(0, bodyChanges);

        // Flush once -> all 50 deltas coalesced into 1 update!
        vm.FlushPendingStreamingUpdates();
        Assert.Equal(1, bodyChanges);
        Assert.Equal(0, resetCount);
        Assert.Same(initialMsg, Assert.Single(vm.Messages));
        Assert.Same(initialTurn, Assert.Single(initialMsg.Turns));

        // Above 2KB while running: switches to fast plain-text rendering and suppresses Markdown reparsing.
        Assert.True(accumulated.Length > BotGroupTurnItemViewModel.PlainStreamingThresholdChars);
        Assert.True(initialTurn.UsePlainStreamingBody);
        Assert.False(initialTurn.UseMarkdownBody);
        Assert.Equal("", initialTurn.RenderedMarkdown);
        Assert.Equal(accumulated, initialTurn.StreamingPlainText);
        Assert.Equal(accumulated, initialTurn.CopyableText);
        Assert.Equal(0, renderedMarkdownChanges);

        // Additional long streaming updates must NOT notify RenderedMarkdown at all.
        var moreText = accumulated + new string('y', 1000);
        harness.Groups.PublishStreamingPreview(group.Id, null, delivery.OperationId, moreText);
        vm.FlushPendingStreamingUpdates();
        Assert.Equal(0, renderedMarkdownChanges);
        Assert.Equal(moreText, initialTurn.StreamingPlainText);

        // Settling the turn updates the existing VM in-place (no Messages reset!) and switches back to Markdown once.
        var finalReply = "# Final Report\n\n" + moreText;
        await harness.Groups.HandleTurnSettledAsync(delivery.ChatId, delivery.OperationId, finalReply, cancelled: false, error: null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(0, resetCount);
        Assert.Same(initialMsg, Assert.Single(vm.Messages));
        Assert.Same(initialTurn, Assert.Single(initialMsg.Turns));
        Assert.True(initialTurn.IsCompleted);
        Assert.False(initialTurn.UsePlainStreamingBody);
        Assert.True(initialTurn.UseMarkdownBody);
        Assert.Equal(finalReply, initialTurn.RenderedMarkdown);
        Assert.Equal("", initialTurn.StreamingPlainText);
        Assert.Equal(1, renderedMarkdownChanges);
    }

    // ---- Issue #51: Team modified/created files overview ----

    [AvaloniaFact]
    public async Task Issue51_AggregatesImpactedFilesAcrossBotsIsolatesThreadsAndPopulatesViewModel()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = CreateHarness();
        var botA = harness.CreateBot("Sage");
        var botB = harness.CreateBot("Atlas");
        var group = harness.Groups.CreateGroup(new CreateBotGroupRequest(
            "Feature Squad",
            [botA.Id, botB.Id],
            new BotGroupReplyMode { Kind = BotGroupReplyModeKind.All }));

        await harness.Groups.SendMessageAsync(group.Id, group.Revision, "Implement feature X", cancellationToken: ct);
        Assert.Equal(2, harness.Deliveries.Count);
        var dA = harness.Deliveries.Single(d => d.BotId == botA.Id);
        var dB = harness.Deliveries.Single(d => d.BotId == botB.Id);

        await harness.Groups.HandleTurnSettledAsync(
            dA.ChatId,
            dA.OperationId,
            "Created service and updated models.",
            cancelled: false,
            error: null,
            impactedFiles:
            [
                new BotGroupFileChange { Path = "src/App/FeatureService.cs", Kind = "create", AddedLines = 120, RemovedLines = 0 },
                new BotGroupFileChange { Path = "src/Core/Models.cs", Kind = "edit", AddedLines = 15, RemovedLines = 3 },
            ]);

        await harness.Groups.HandleTurnSettledAsync(
            dB.ChatId,
            dB.OperationId,
            "Added tests and refined models.",
            cancelled: false,
            error: null,
            impactedFiles:
            [
                new BotGroupFileChange { Path = "src/Core/Models.cs", Kind = "edit", AddedLines = 8, RemovedLines = 2 },
                new BotGroupFileChange { Path = "tests/FeatureServiceTests.cs", Kind = "create", AddedLines = 64, RemovedLines = 0 },
            ]);

        // Also create a separate thread with its own file change to verify thread isolation.
        var thread = await harness.Groups.CreateThreadAsync(group.Id, ct);
        var currentRev = harness.Groups.FindGroup(group.Id)!.Revision;
        await harness.Groups.SendMessageAsync(group.Id, currentRev, "@Sage update README", threadId: thread.Id, cancellationToken: ct);
        var threadDelivery = harness.Deliveries.Last();
        await harness.Groups.HandleTurnSettledAsync(
            threadDelivery.ChatId,
            threadDelivery.OperationId,
            "Updated README.",
            cancelled: false,
            error: null,
            impactedFiles:
            [
                new BotGroupFileChange { Path = "README.md", Kind = "edit", AddedLines = 4, RemovedLines = 1 },
            ]);

        // Main room has 3 unique files (overlapping Models.cs merged with accumulated line stats).
        var mainFiles = harness.Groups.GetImpactedFiles(group.Id, threadId: null);
        Assert.Equal(3, mainFiles.Count);
        var modelsFile = Assert.Single(mainFiles, f => f.Path == "src/Core/Models.cs");
        Assert.Equal(23, modelsFile.AddedLines);
        Assert.Equal(5, modelsFile.RemovedLines);
        Assert.Equal("Atlas", modelsFile.BotName);
        Assert.Contains(mainFiles, f => f.Path == "src/App/FeatureService.cs" && f.Kind == "create" && f.BotName == "Sage");
        Assert.Contains(mainFiles, f => f.Path == "tests/FeatureServiceTests.cs" && f.Kind == "create" && f.BotName == "Atlas");

        // Thread only has README.md.
        var threadFiles = harness.Groups.GetImpactedFiles(group.Id, threadId: thread.Id);
        var readme = Assert.Single(threadFiles);
        Assert.Equal("README.md", readme.Path);

        // Verify persisted room JSON round-trip via NativeAOT source-gen context.
        var roomDoc = harness.GroupStore.ReadRoom(group.Id);
        var roomJson = JsonSerializer.Serialize(roomDoc, OctopusJsonContext.FileTypeInfo<BotGroupRoomDocument>());
        var deserializedRoom = JsonSerializer.Deserialize(roomJson, OctopusJsonContext.FileTypeInfo<BotGroupRoomDocument>());
        Assert.NotNull(deserializedRoom);
        Assert.Contains(deserializedRoom!.Messages.SelectMany(m => m.Turns), t => t.ImpactedFiles is { Count: 2 });

        // Select main room and verify ViewModel binds ImpactedFiles cleanly.
        harness.Groups.SelectGroup(group.Id, threadId: null);
        using var vm = harness.CreateRoomViewModel();
        Assert.True(vm.HasImpactedFiles);
        Assert.Equal(3, vm.ImpactedFileCount);
        Assert.Equal(3, vm.ImpactedFiles.Count);
        Assert.Contains("3", vm.ImpactedFilesSummaryText);
        var vmModels = Assert.Single(vm.ImpactedFiles, f => f.Path == "src/Core/Models.cs");
        Assert.Equal("Models.cs", vmModels.FileName);
        Assert.Equal("src/Core", vmModels.DirectoryHint);
        Assert.Equal("+23", vmModels.AddedText);
        Assert.Equal("-5", vmModels.RemovedText);
    }

    // ---- Headless UI smoke test covering all new XAML controls & compiled bindings ----

    [AvaloniaFact]
    public async Task BotGroupRoomView_RendersCopyButtonsPermissionPickerVirtualizedTranscriptAndImpactedFilesCleanly()
    {
        var bots = AppHost.Get<IBotService>();
        var groups = AppHost.Get<IBotGroupService>();
        var bot = bots.CreateBot(new NewBotRequest("测试Bot", "claude", "#d97757", null, null));
        var group = groups.CreateGroup(new CreateBotGroupRequest("UI Smoke Group", [bot.Id]));
        await groups.SetPermissionModeAsync(group.Id, BotGroupPermissionModes.Auto);

        var roomVm = AppHost.Get<BotGroupRoomViewModel>();
        roomVm.Refresh();

        var window = new Window
        {
            Width = 960,
            Height = 700,
            Content = new BotGroupRoomView { DataContext = roomVm },
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.True(roomVm.IsAutoApproveMode);
        Assert.Equal(5, roomVm.PermissionModeChoices.Count);

        window.Close();
        Dispatcher.UIThread.RunJobs();

        await groups.DeleteGroupAsync(group.Id);
        bots.DeleteBot(bot.Id);
    }

    // ---- helpers ----

    private IssueHarness CreateHarness()
    {
        var dir = Path.Combine(_tempRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return new IssueHarness(dir);
    }

    private sealed record DeliveryRecord(string BotId, string ChatId, string OperationId, string Prompt);
    private sealed record AppliedPermRecord(string BotId, string ChatId, string? AgentPermissionMode);

    private sealed class IssueHarness : IDisposable
    {
        public InMemoryBotStore BotStore { get; } = new();
        public InMemoryBotGroupStore GroupStore { get; } = new();
        public AgentCatalog Catalog { get; }
        public BotService Bots { get; }
        public BotGroupService Groups { get; }
        public List<DeliveryRecord> Deliveries { get; } = [];
        public List<AppliedPermRecord> AppliedPermissions { get; } = [];

        public IssueHarness(string rootDir)
        {
            var paths = new FixedAppPaths(rootDir);
            var settings = new InMemorySettingsStore();
            Catalog = new AgentCatalog(paths);
            var scanner = new FakeAgentScanner("claude", "codex");
            var home = new BotHomeManager(new BotRootOptions(rootDir));

            Bots = new BotService(BotStore, Catalog, scanner, settings, new PathComparer(ignoreCase: false), home);
            Groups = new BotGroupService(GroupStore, Bots, () => null)
            {
                DeliverOverride = (bot, chatId, opId, prompt) =>
                {
                    Deliveries.Add(new DeliveryRecord(bot.Id, chatId, opId, prompt));
                    return Task.FromResult(true);
                },
                StopOverride = (_, _) => Task.CompletedTask,
                PermissionModeAppliedOverride = (botId, chatId, mode) =>
                    AppliedPermissions.Add(new AppliedPermRecord(botId, chatId, mode)),
            };
        }

        public BotDefinition CreateBot(string name, string agentId = "claude") =>
            Bots.CreateBot(new NewBotRequest(name, agentId, "#5b5bd6", "blank", $"{name} role"));

        public BotGroupRoomViewModel CreateRoomViewModel() =>
            new(Groups, Bots, new FakeDialogService(), Catalog);

        public void Dispose() => Groups.Dispose();
    }
}
