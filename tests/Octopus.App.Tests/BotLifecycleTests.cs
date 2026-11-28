using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Core.Terminals;
using Octopus.FileSystem;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.Avalonia;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Regression tests for Bot &amp; workspace lifecycle, owner-specific tab release,
/// HostWorkspace lookup/reopen rules, TabContentRegistry thread safety &amp; confirmation tracking,
/// and thread-safe BotScheduleMcpServer snapshots.
/// </summary>
public sealed class BotLifecycleTests
{
    [AvaloniaFact, FreshApp]
    public async Task HostWorkspace_PassiveOperations_DoNotReopenClosedBotChat()
    {
        var bots = AppHost.Get<IBotService>();
        var settings = AppHost.Get<ISettingsStore>();
        using var host = CreateHostWorkspace(bots);

        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
        var bot = bots.CreateBot(new NewBotRequest("Alpha", "claude", "#2f9e63", "blank", null));
        var guiChat = bots.CreateChat(bot.Id, "claude", "GUI Chat", activate: false)!;

        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Terminal);
        var termChat = bots.CreateChat(bot.Id, "claude", "Term Chat", activate: false)!;

        bots.CloseChat(bot.Id, guiChat.Id);
        bots.CloseChat(bot.Id, termChat.Id);
        AssertClosed(bots, bot.Id, guiChat.Id);
        AssertClosed(bots, bot.Id, termChat.Id);

        // Passive terminal & GUI operations must fail NotFound and preserve closed state.
        var restartEx = await Assert.ThrowsAsync<RemoteException>(() => host.RestartAsync(termChat.Id));
        Assert.Equal(RemoteMethods.NotFound, restartEx.Code);
        AssertClosed(bots, bot.Id, termChat.Id);

        var cancelEx = await Assert.ThrowsAsync<RemoteException>(() => host.CancelTurnAsync(guiChat.Id));
        Assert.Equal(RemoteMethods.NotFound, cancelEx.Code);
        AssertClosed(bots, bot.Id, guiChat.Id);

        var respondEx = await Assert.ThrowsAsync<RemoteException>(() => host.RespondAsync(new AcpRespondMessage { ItemId = guiChat.Id, EntryId = "e1" }));
        Assert.Equal(RemoteMethods.NotFound, respondEx.Code);
        AssertClosed(bots, bot.Id, guiChat.Id);

        var optionEx = await Assert.ThrowsAsync<RemoteException>(() => host.SetConversationOptionAsync(new AcpSetOptionMessage { ItemId = guiChat.Id, Kind = "mode", Value = "default" }));
        Assert.Equal(RemoteMethods.NotFound, optionEx.Code);
        AssertClosed(bots, bot.Id, guiChat.Id);

        var mentionsEx = await Assert.ThrowsAsync<RemoteException>(() => host.ListMentionTargetsAsync(new AcpMentionTargetsRequestMessage { ItemId = guiChat.Id, Query = "" }));
        Assert.Equal(RemoteMethods.NotFound, mentionsEx.Code);
        AssertClosed(bots, bot.Id, guiChat.Id);

        var removeEx = await Assert.ThrowsAsync<RemoteException>(() => host.RemoveItemAsync(guiChat.Id));
        Assert.Equal(RemoteMethods.NotFound, removeEx.Code);
        AssertClosed(bots, bot.Id, guiChat.Id);

        var renameEx = await Assert.ThrowsAsync<RemoteException>(() => host.RenameItemAsync(guiChat.Id, "Renamed"));
        Assert.Equal(RemoteMethods.NotFound, renameEx.Code);
        AssertClosed(bots, bot.Id, guiChat.Id);

        var uploadEx = await Assert.ThrowsAsync<RemoteException>(() => host.UploadAsync(guiChat.Id, "up1", "a.png", [1], last: true));
        Assert.Equal(RemoteMethods.NotFound, uploadEx.Code);
        AssertClosed(bots, bot.Id, guiChat.Id);
    }

    [AvaloniaFact, FreshApp]
    public async Task HostWorkspace_OnlyValidatedActiveOperations_ReopenClosedBotChat()
    {
        var bots = AppHost.Get<IBotService>();
        var settings = AppHost.Get<ISettingsStore>();
        var tabs = AppHost.Get<ITabContentRegistry>();
        var sessions = AppHost.Get<TerminalSessionRegistry>();
        var acpFactory = AppHost.Get<FakeAcpSessionFactory>();
        var prompts = new List<string>();
        acpFactory.ConfigureNext = s =>
        {
            s.PromptHandler = (_, text, _, _) =>
            {
                prompts.Add(text);
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        };

        using var host = CreateHostWorkspace(bots, sessions, tabs);

        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
        var bot = bots.CreateBot(new NewBotRequest("Beta", "opencode", "#3b82d6", "blank", null));
        var guiChat = bots.CreateChat(bot.Id, "opencode", "GUI Chat", activate: false)!;

        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Terminal);
        var termChat = bots.CreateChat(bot.Id, "opencode", "Term Chat", activate: false)!;

        bots.CloseChat(bot.Id, guiChat.Id);
        bots.CloseChat(bot.Id, termChat.Id);

        // Wrong-surface active requests must fail NotAllowed WITHOUT reopening the closed chat.
        var attachGuiAsTerm = await Assert.ThrowsAsync<RemoteException>(() =>
            host.AttachAsync(guiChat.Id, 80, 24, nativeSnapshot: false, claimSize: false, new NullSessionSink()));
        Assert.Equal(RemoteMethods.NotAllowed, attachGuiAsTerm.Code);
        AssertClosed(bots, bot.Id, guiChat.Id);

        var attachTermAsGui = await Assert.ThrowsAsync<RemoteException>(() =>
            host.AttachConversationAsync(termChat.Id, _ => { }));
        Assert.Equal(RemoteMethods.NotAllowed, attachTermAsGui.Code);
        AssertClosed(bots, bot.Id, termChat.Id);

        var promptTermAsGui = await Assert.ThrowsAsync<RemoteException>(() =>
            host.PromptAsync(new AcpPromptMessage { ItemId = termChat.Id, Text = "hello" }));
        Assert.Equal(RemoteMethods.NotAllowed, promptTermAsGui.Code);
        AssertClosed(bots, bot.Id, termChat.Id);

        // Invalid attachment path on a closed GUI chat must fail WITHOUT reopening the closed chat.
        var outsideFile = Path.Combine(Path.GetTempPath(), $"octopus-outside-{Guid.NewGuid():N}.txt");
        var badAttach = await Assert.ThrowsAsync<RemoteException>(() =>
            host.PromptAsync(new AcpPromptMessage { ItemId = guiChat.Id, Text = "hello", Attachments = [outsideFile] }));
        Assert.Equal(RemoteMethods.NotAllowed, badAttach.Code);
        AssertClosed(bots, bot.Id, guiChat.Id);

        // Validated active operations DO reopen and attach/deliver cleanly.
        using (var termAttachment = await host.AttachAsync(termChat.Id, 80, 24, nativeSnapshot: false, claimSize: false, new NullSessionSink()))
        {
            AssertOpen(bots, bot.Id, termChat.Id);
            Assert.NotNull(sessions.Find(termChat.Id));
        }

        using (var guiAttachment = await host.AttachConversationAsync(guiChat.Id, _ => { }))
        {
            AssertOpen(bots, bot.Id, guiChat.Id);
            Assert.NotNull(tabs.Find(guiChat.Id));
            Assert.True(Frames.Until(() => acpFactory.Created.Count == 1, milliseconds: 5000));
        }

        // Close GUI chat again, then verify validated PromptAsync reopens and delivers.
        await host.CloseBotChatAsync(bot.Id, guiChat.Id);
        AssertClosed(bots, bot.Id, guiChat.Id);

        // Ensure ACP connects before sending prompt by attaching or letting PromptAsync connect.
        using (var _ = await host.AttachConversationAsync(guiChat.Id, _ => { }))
        {
            Assert.True(Frames.Until(() => acpFactory.Created.Count >= 2, milliseconds: 5000));
            var vm = Assert.IsType<AgentGuiTabViewModel>(Assert.IsType<AgentGuiTabView>(tabs.Find(guiChat.Id)).DataContext);
            Assert.True(Frames.Until(() => vm.State == AgentGuiState.Ready, milliseconds: 5000));
        }

        await host.PromptAsync(new AcpPromptMessage { ItemId = guiChat.Id, Text = "remote hello" });
        Assert.True(Frames.Until(() => prompts.Contains("remote hello"), milliseconds: 5000));

        await tabs.ReleaseAllAsync();
    }

    [AvaloniaFact, FreshApp]
    public async Task BotDock_ReopenedChat_IsNotKilledByDeferredReleaseOfClosedTab()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Terminal);

        var bots = AppHost.Get<IBotService>();
        var tabs = AppHost.Get<ITabContentRegistry>();
        var sessions = AppHost.Get<TerminalSessionRegistry>();
        var factory = AppHost.Get<FakeTerminalConnectionFactory>();
        var confirmation = new CloseConfirmation(tabs, new FakeDialogService { Answer = true });

        var bot = bots.CreateBot(new NewBotRequest("Gamma", "claude", "#2f9e63", "blank", null));
        var chatId = bot.HomeChatId!;
        var deferredReleases = new List<Action>();

        using var dock = new BotDockController(bot, bots, tabs, confirmation, new Border(), postBackground: deferredReleases.Add);
        var window = new Window { Width = 800, Height = 600, Content = dock.Layout };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var firstPane = dock.Layout.Workspace.FindPane(chatId);
            Assert.NotNull(firstPane);
            var firstContent = tabs.Find(chatId);
            Assert.NotNull(firstContent);
            var firstSession = sessions.Find(chatId);
            Assert.NotNull(firstSession);
            var firstConn = Assert.Single(factory.Connections);

            // Close the pane in the dock (TerminalTabView goes through async ConfirmCloseAsync -> OnPaneClosed -> deferred release).
            _ = dock.Layout.Close(firstPane!);
            await WaitUntilAsync(() => deferredReleases.Count == 1);

            // Reopen the chat BEFORE the deferred release of the closed pane executes.
            bots.OpenChat(bot.Id, chatId);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var secondContent = tabs.Find(chatId);
            Assert.NotNull(secondContent);
            Assert.NotSame(firstContent, secondContent);
            var secondSession = sessions.Find(chatId);
            Assert.NotNull(secondSession);
            Assert.NotSame(firstSession, secondSession);
            Assert.Equal(2, factory.Connections.Count);

            // Now run the deferred release from the first close: it must dispose ONLY the old connection, never the reopened one.
            foreach (var run in deferredReleases.ToList())
            {
                run();
            }
            await tabs.WaitForReleaseAsync(chatId);
            Dispatcher.UIThread.RunJobs();

            Assert.True(firstConn.IsEnded);
            Assert.False(factory.Connections[1].IsEnded);
            Assert.Same(secondContent, tabs.Find(chatId));
            Assert.Same(secondSession, sessions.Find(chatId));
            var reopenedPane = dock.Layout.Workspace.FindPane(chatId);
            Assert.NotNull(reopenedPane);
            Assert.Same(secondContent, reopenedPane!.Content);
        }
        finally
        {
            window.Content = null;
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await tabs.ReleaseAllAsync();
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task HostAndSidebar_CloseAndDeleteBot_RetireCapturedOwners_EvenWithSlowDisposalOrThrowingObserver()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Terminal);

        var gatedFactory = new GatedTerminalConnectionFactory();
        var sessions = new TerminalSessionRegistry();
        var tabs = new TabContentRegistry(
            AppHost.Get<IItemLaunchService>(),
            gatedFactory,
            settings,
            AppHost.Get<IGitService>(),
            AppHost.Get<IFileTreeService>(),
            AppHost.Get<IDialogService>(),
            AppHost.Services,
            sessions);

        var botStore = new InMemoryBotStore();
        var tempHomeRoot = Path.Combine(Path.GetTempPath(), $"octopus-bot-lc-{Guid.NewGuid():N}");
        var home = new BotHomeManager(new BotRootOptions(tempHomeRoot));
        var bots = new BotService(
            botStore,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            settings,
            AppHost.Get<PathComparer>(),
            home,
            AppHost.Get<IItemActivityService>(),
            new BotConnectorRuntime(new MemorySecretStore()));

        using var host = new HostWorkspace(
            AppHost.Get<IProjectService>(),
            AppHost.Get<IItemLaunchService>(),
            gatedFactory,
            sessions,
            tabs,
            AppHost.Get<IItemActivityService>(),
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            settings,
            AppHost.Get<IShellResolver>(),
            AppHost.Get<IFileTreeService>(),
            AppHost.Get<IGitService>(),
            AppHost.Get<PathComparer>(),
            bots: bots);

        try
        {
            // 1. HostWorkspace.DeleteBotAsync must release headless terminal sessions for an unshown bot.
            var bot1 = bots.CreateBot(new NewBotRequest("HeadlessBot", "claude", "#2f9e63", "blank", null));
            var chat1 = bot1.HomeChatId!;
            using (var _ = await host.AttachAsync(chat1, 80, 24, nativeSnapshot: false, claimSize: false, new NullSessionSink()))
            {
                Assert.NotNull(sessions.Find(chat1));
            }
            var conn1 = Assert.Single(gatedFactory.Connections);
            await host.DeleteBotAsync(bot1.Id);
            Assert.True(conn1.IsEnded);
            Assert.Null(sessions.Find(chat1));
            Assert.DoesNotContain(bots.Bots, b => b.Id == bot1.Id);

            // 2. HostWorkspace.CloseBotChatAsync with gated disposal: reopening during teardown creates a distinct live replacement.
            var bot2 = bots.CreateBot(new NewBotRequest("SlowCloseBot", "claude", "#3b82d6", "blank", null));
            var chat2 = bot2.HomeChatId!;
            var disposeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            gatedFactory.NextDisposeGate = disposeGate.Task;
            using (var _ = await host.AttachAsync(chat2, 80, 24, nativeSnapshot: false, claimSize: false, new NullSessionSink()))
            {
            }
            var slowConn = gatedFactory.Connections[^1];
            var slowSession = sessions.Find(chat2)!;

            var closeTask = host.CloseBotChatAsync(bot2.Id, chat2);
            Assert.True(Frames.Until(() => slowConn.DisposeStarted, milliseconds: 5000));
            Assert.False(closeTask.IsCompleted);

            // Reopen while old connection is still blocked in DisposeAsync.
            using (var _ = await host.AttachAsync(chat2, 80, 24, nativeSnapshot: false, claimSize: false, new NullSessionSink()))
            {
            }
            var replacementSession = sessions.Find(chat2);
            var replacementConn = gatedFactory.Connections[^1];
            Assert.NotNull(replacementSession);
            Assert.NotSame(slowSession, replacementSession);

            // Let old teardown complete; replacement must survive intact.
            disposeGate.TrySetResult();
            await closeTask;
            Assert.True(slowConn.IsEnded);
            Assert.False(replacementConn.IsEnded);
            Assert.Same(replacementSession, sessions.Find(chat2));

            // 3. Throwing observer during HostWorkspace.CloseBotChatAsync still disposes the captured owner.
            EventHandler<BotChangedEventArgs> throwingObserver = (_, e) =>
            {
                if (e.Kind == BotChangeKind.Chats && e.Chat?.Id == chat2)
                {
                    throw new InvalidOperationException("observer boom");
                }
            };
            bots.Changed += throwingObserver;
            try
            {
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.CloseBotChatAsync(bot2.Id, chat2));
                Assert.Equal("observer boom", ex.Message);
            }
            finally
            {
                bots.Changed -= throwingObserver;
            }
            Assert.True(replacementConn.IsEnded);
            Assert.Null(sessions.Find(chat2));
        }
        finally
        {
            await tabs.ReleaseAllAsync();
            try { Directory.Delete(tempHomeRoot, recursive: true); } catch { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Sidebars_CloseChatAndDeleteBot_RetireHeadlessOwners_EvenWhenObserverThrows()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Terminal);

        var bots = AppHost.Get<IBotService>();
        var tabs = AppHost.Get<ITabContentRegistry>();
        var sessions = AppHost.Get<TerminalSessionRegistry>();
        var factory = AppHost.Get<FakeTerminalConnectionFactory>();
        var dialogs = AppHost.Get<FakeDialogService>();
        var leftPanel = AppHost.Get<BotPanelViewModel>();
        var rightPanel = AppHost.Get<BotRightPanelViewModel>();
        using var host = CreateHostWorkspace(bots, sessions, tabs);

        try
        {
            var bot = bots.CreateBot(new NewBotRequest("SidebarBot", "claude", "#2f9e63", "blank", null));
            var extraChat = bots.CreateChat(bot.Id, "claude", "Extra Term", activate: false)!;

            // Start headless sessions (no dock controller shown) via HostWorkspace.
            using (var _ = await host.AttachAsync(extraChat.Id, 80, 24, nativeSnapshot: false, claimSize: false, new NullSessionSink())) { }
            using (var _ = await host.AttachAsync(bot.HomeChatId!, 80, 24, nativeSnapshot: false, claimSize: false, new NullSessionSink())) { }
            Assert.Equal(2, factory.Connections.Count);

            leftPanel.Rebuild();
            rightPanel.Refresh();

            // Close extraChat from right sidebar while an observer throws: captured owner must still be retired.
            EventHandler<BotChangedEventArgs> throwOnce = (_, e) =>
            {
                if (e.Kind == BotChangeKind.Chats && e.Chat?.Id == extraChat.Id)
                {
                    throw new InvalidOperationException("right sidebar observer error");
                }
            };
            bots.Changed += throwOnce;
            try
            {
                var rightRow = rightPanel.FilteredChats.Single(c => c.ChatId == extraChat.Id);
                var ex = Assert.Throws<InvalidOperationException>(() => rightRow.CloseChatCommand.Execute(null));
                Assert.Equal("right sidebar observer error", ex.Message);
            }
            finally
            {
                bots.Changed -= throwOnce;
            }
            await tabs.WaitForReleaseAsync(extraChat.Id);
            Assert.True(factory.Connections[0].IsEnded);
            Assert.Null(sessions.Find(extraChat.Id));

            // Delete entire bot from left sidebar: remaining home chat session must be retired.
            dialogs.Answer = true;
            leftPanel.Rebuild();
            await leftPanel.BotNodes.Single(n => n.BotId == bot.Id).DeleteCommand.ExecuteAsync(null);
            await tabs.WaitForReleaseAsync(bot.HomeChatId!);
            Assert.True(factory.Connections[1].IsEnded);
            Assert.Null(sessions.Find(bot.HomeChatId!));
        }
        finally
        {
            await tabs.ReleaseAllAsync();
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task BotDock_ConfirmClose_AbortsWhenTerminalRestartsInPlaceDuringConfirmation()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Terminal);

        var bots = AppHost.Get<IBotService>();
        var tabs = AppHost.Get<ITabContentRegistry>();
        var sessions = AppHost.Get<TerminalSessionRegistry>();
        var factory = AppHost.Get<FakeTerminalConnectionFactory>();
        factory.Foreground = "vim"; // triggers CloseConfirmation dialog on terminal close
        var gatedDialogs = new GatedConfirmDialogService();
        var confirmation = new CloseConfirmation(tabs, gatedDialogs);

        var bot = bots.CreateBot(new NewBotRequest("RestartGuardBot", "claude", "#5b5bd6", "blank", null));
        var chatId = bot.HomeChatId!;

        using var dock = new BotDockController(bot, bots, tabs, confirmation, new Border());
        var window = new Window { Width = 800, Height = 600, Content = dock.Layout };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var pane = dock.Layout.Workspace.FindPane(chatId)!;
            var session = sessions.Find(chatId)!;
            var genBefore = session.Generation;

            var confirmGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            gatedDialogs.NextConfirm = confirmGate.Task;
            _ = dock.Layout.Close(pane);
            await WaitUntilAsync(() => gatedDialogs.Asked == 1);

            // Restart the terminal session in place while confirmation is pending.
            await session.RestartAsync();
            Assert.True(session.Generation > genBefore);

            // Stale confirmation resolves true, but must abort because the session generation advanced.
            confirmGate.TrySetResult(true);
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();

            AssertOpen(bots, bot.Id, chatId);
            Assert.NotNull(dock.Layout.Workspace.FindPane(chatId));
            Assert.Same(session, sessions.Find(chatId));
        }
        finally
        {
            window.Content = null;
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await tabs.ReleaseAllAsync();
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task WorkspaceCloseItem_UsesActualBotOwner_SurvivesDetach_AndAbortsIfReplaced()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        var projects = AppHost.Get<IProjectService>();
        var bots = AppHost.Get<IBotService>();
        var tabs = AppHost.Get<ITabContentRegistry>();
        var acpFactory = AppHost.Get<FakeAcpSessionFactory>();
        var gatedDialogs = new GatedConfirmDialogService();
        var confirmation = new CloseConfirmation(tabs, gatedDialogs);
        var workspace = new WorkspaceViewModel(
            projects,
            tabs,
            AppHost.Get<IItemOpener>(),
            confirmation,
            AppHost.Get<EmptyStateViewModel>(),
            AppHost.Get<IItemActivityService>(),
            bots);

        var tempProjectDir = Directory.CreateTempSubdirectory("octopus-ws-confirm-").FullName;
        try
        {
            // Keep ACP prompts running so HasRunningChildAsync() returns true and triggers the close confirmation dialog.
            var promptGates = new List<TaskCompletionSource<AcpPromptResult>>();
            acpFactory.ConfigureNext = s =>
            {
                s.PromptHandler = (_, _, _, ct) =>
                {
                    var tcs = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                    ct.Register(() => tcs.TrySetCanceled(ct));
                    promptGates.Add(tcs);
                    return tcs.Task;
                };
            };

            // Case 1: Detach during confirmation (review item: PendingConfirmation must capture VM before Detach nulls DataContext).
            var project = projects.AddProject(tempProjectDir, "ConfirmProj");
            var projAgent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "opencode", Title = "OpenCode", Surface = AgentSurface.Gui };
            projects.AddItem(project, projAgent, activate: true);
            var projView = Assert.IsType<AgentGuiTabView>(tabs.GetOrCreate(project, projAgent));
            var projVm = Assert.IsType<AgentGuiTabViewModel>(projView.DataContext);
            projVm.EnsureStarted();
            await WaitUntilAsync(() => projVm.State == AgentGuiState.Ready);
            _ = projVm.SendExternalPromptAsync("keep running", []);
            await WaitUntilAsync(() => projVm.State == AgentGuiState.Working);

            var confirm1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            gatedDialogs.NextConfirm = confirm1.Task;
            var closeProjTask = workspace.CloseItemAsync(projAgent.Id);
            await WaitUntilAsync(() => gatedDialogs.Asked == 1);

            // Detach while the confirmation dialog is open (sets projView.DataContext = null).
            tabs.Detach(projAgent.Id);
            Assert.Null(projView.DataContext);

            confirm1.TrySetResult(true);
            await closeProjTask;
            Dispatcher.UIThread.RunJobs();
            Assert.Null(projects.FindItem(projAgent.Id));
            Assert.Null(tabs.Find(projAgent.Id));

            // Case 2: Selection switches from Bot A to Bot B during confirmation; closing Bot A's chat still closes Bot A's chat.
            var botA = bots.CreateBot(new NewBotRequest("BotA", "opencode", "#2f9e63", "blank", null));
            var botB = bots.CreateBot(new NewBotRequest("BotB", "opencode", "#3b82d6", "blank", null));
            bots.SelectBot(botA.Id);
            var chatA = botA.HomeChatId!;
            var backingA = bots.GetBackingProject(bots.Bots.Single(b => b.Id == botA.Id));
            var itemA = backingA.Items.Single(i => i.Id == chatA);
            var viewA = Assert.IsType<AgentGuiTabView>(tabs.GetOrCreate(backingA, itemA));
            var vmA = Assert.IsType<AgentGuiTabViewModel>(viewA.DataContext);
            vmA.EnsureStarted();
            await WaitUntilAsync(() => vmA.State == AgentGuiState.Ready);
            _ = vmA.SendExternalPromptAsync("keep running A", []);
            await WaitUntilAsync(() => vmA.State == AgentGuiState.Working);

            var confirm2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            gatedDialogs.NextConfirm = confirm2.Task;
            var closeATask = workspace.CloseItemAsync(chatA);
            await WaitUntilAsync(() => gatedDialogs.Asked == 2);

            // User switches active bot to Bot B while Bot A's close dialog is still up.
            bots.SelectBot(botB.Id);
            confirm2.TrySetResult(true);
            await closeATask;
            Dispatcher.UIThread.RunJobs();
            AssertClosed(bots, botA.Id, chatA);

            // Case 3: Stale confirmation aborts if the chat was closed and reopened into a new generation while awaiting confirmation.
            bots.OpenChat(botA.Id, chatA);
            backingA = bots.GetBackingProject(bots.Bots.Single(b => b.Id == botA.Id));
            itemA = backingA.Items.Single(i => i.Id == chatA);
            var viewA2 = Assert.IsType<AgentGuiTabView>(tabs.GetOrCreate(backingA, itemA));
            var vmA2 = Assert.IsType<AgentGuiTabViewModel>(viewA2.DataContext);
            vmA2.EnsureStarted();
            await WaitUntilAsync(() => vmA2.State == AgentGuiState.Ready);
            _ = vmA2.SendExternalPromptAsync("keep running A2", []);
            await WaitUntilAsync(() => vmA2.State == AgentGuiState.Working);

            var confirm3 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            gatedDialogs.NextConfirm = confirm3.Task;
            var staleCloseTask = workspace.CloseItemAsync(chatA);
            await WaitUntilAsync(() => gatedDialogs.Asked == 3);

            // Close and reopen chatA before the stale confirmation resolves.
            bots.CloseChat(botA.Id, chatA);
            await tabs.ReleaseAsync(chatA);
            bots.OpenChat(botA.Id, chatA);
            backingA = bots.GetBackingProject(bots.Bots.Single(b => b.Id == botA.Id));
            var replacementItem = backingA.Items.Single(i => i.Id == chatA);
            var replacementView = tabs.GetOrCreate(backingA, replacementItem);
            Assert.NotSame(viewA2, replacementView);

            confirm3.TrySetResult(true);
            await staleCloseTask;
            Dispatcher.UIThread.RunJobs();

            // The reopened replacement must NOT be closed by the stale confirmation.
            AssertOpen(bots, botA.Id, chatA);
            Assert.Same(replacementView, tabs.Find(chatA));
        }
        finally
        {
            await workspace.CloseAllAsync();
            try { Directory.Delete(tempProjectDir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task TabContentRegistry_BackgroundRelease_IsDispatcherAndThreadSafe()
    {
        var projects = AppHost.Get<IProjectService>();
        var tabs = AppHost.Get<ITabContentRegistry>();
        var sessions = AppHost.Get<TerminalSessionRegistry>();
        using var host = CreateHostWorkspace(AppHost.Get<IBotService>(), sessions, tabs);

        var tempDir = Directory.CreateTempSubdirectory("octopus-tab-bg-").FullName;
        try
        {
            var project = projects.AddProject(tempDir, "BgProj");
            var filePath = Path.Combine(tempDir, "readme.txt");
            File.WriteAllText(filePath, "hello");

            var items = new List<ProjectItem>();
            for (var i = 0; i < 6; i++)
            {
                var item = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = $"term-{i}" };
                projects.AddItem(project, item, activate: false);
                _ = tabs.GetOrCreate(project, item);
                items.Add(item);
            }

            // Call ReleaseAsync and Find concurrently from thread-pool threads (as HostWorkspace.RemoveItemAsync does)
            // while pumping the Avalonia UI dispatcher so marshaled UI cleanup completes cleanly.
            var bgWork = Task.WhenAll(items.Select(item => Task.Run(async () =>
            {
                _ = tabs.Find(item.Id);
                await tabs.ReleaseAsync(item.Id).ConfigureAwait(false);
                await tabs.ReleaseAsync(item.Id).ConfigureAwait(false);
            })));

            Assert.True(Frames.Until(() => bgWork.IsCompleted, milliseconds: 5000), "Background releases did not complete.");
            await bgWork;

            foreach (var item in items)
            {
                Assert.Null(tabs.Find(item.Id));
            }
            await tabs.ReleaseAllAsync();
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task BotScheduleMcpServer_RejectsClosedChats_AndUsesThreadSafeSnapshotUnderConcurrentMutations()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-sched-snap-").FullName;
        try
        {
            var paths = new SimpleAppPaths(tempDir);
            using var jsonStore = new JsonBotStore(paths);
            var home = new BotHomeManager(new BotRootOptions(Path.Combine(tempDir, "home")));
            var bots = new BotService(
                jsonStore,
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<ISettingsStore>(),
                AppHost.Get<PathComparer>(),
                home,
                AppHost.Get<IItemActivityService>(),
                new BotConnectorRuntime(new MemorySecretStore()));

            using var scheduler = new BotScheduler(bots, () => null);
            using var mcp = new BotScheduleMcpServer(bots, scheduler);
            Assert.True(mcp.Start());

            var bot = bots.CreateBot(new NewBotRequest("SchedBot", "claude", "#2f9e63", "blank", null));
            var openChatId = bot.HomeChatId!;
            var extraChat = bots.CreateChat(bot.Id, "claude", "Extra", activate: false)!;

            // Open chat gets config; closed chat does not and tool calls are rejected.
            Assert.NotNull(mcp.BuildAcpServerConfig(openChatId));
            Assert.NotNull(mcp.BuildAcpServerConfig(extraChat.Id));

            bots.CloseChat(bot.Id, extraChat.Id);
            Assert.Null(mcp.BuildAcpServerConfig(extraChat.Id));
            var closedCall = await mcp.CallOnUiAsync(extraChat.Id, "schedule_list", null);
            Assert.True(closedCall["isError"]?.GetValue<bool>());

            // Concurrent thread-pool ACP config lookups while JsonBotStore.Current.Bots/Chats mutate in place.
            using var stop = new CancellationTokenSource();
            var readerErrors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
            var reader = Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        _ = mcp.BuildAcpServerConfig(openChatId);
                        _ = mcp.BuildAcpServerConfig(extraChat.Id);
                    }
                    catch (Exception ex)
                    {
                        readerErrors.Enqueue(ex);
                        break;
                    }
                }
            });

            for (var i = 0; i < 60; i++)
            {
                var transient = bots.CreateBot(new NewBotRequest($"Tmp-{i}", "claude", "#5b5bd6", "blank", null));
                var c = bots.CreateChat(transient.Id, "claude", $"Chat-{i}", activate: false)!;
                bots.CloseChat(transient.Id, c.Id);
                bots.DeleteChat(transient.Id, c.Id);
                bots.DeleteBot(transient.Id);
            }

            stop.Cancel();
            await reader;
            Assert.Empty(readerErrors);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // ---- Helpers ----

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for headless UI condition.");
            }
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15);
        }
    }

    private static HostWorkspace CreateHostWorkspace(
        IBotService bots,
        TerminalSessionRegistry? sessions = null,
        ITabContentRegistry? tabs = null) =>
        new(
            AppHost.Get<IProjectService>(),
            AppHost.Get<IItemLaunchService>(),
            AppHost.Get<ITerminalConnectionFactory>(),
            sessions ?? AppHost.Get<TerminalSessionRegistry>(),
            tabs ?? AppHost.Get<ITabContentRegistry>(),
            AppHost.Get<IItemActivityService>(),
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            AppHost.Get<IShellResolver>(),
            AppHost.Get<IFileTreeService>(),
            AppHost.Get<IGitService>(),
            AppHost.Get<PathComparer>(),
            bots: bots);

    private static void AssertClosed(IBotService bots, string botId, string chatId)
    {
        var bot = bots.Bots.Single(b => b.Id == botId);
        var chat = bot.Chats.Single(c => c.Id == chatId);
        Assert.False(chat.IsOpen);
        Assert.Equal(BotChatStatus.Closed, chat.Status);
        Assert.DoesNotContain(bots.GetBackingProject(bot).Items, i => i.Id == chatId);
    }

    private static void AssertOpen(IBotService bots, string botId, string chatId)
    {
        var bot = bots.Bots.Single(b => b.Id == botId);
        var chat = bot.Chats.Single(c => c.Id == chatId);
        Assert.True(chat.IsOpen);
        Assert.NotEqual(BotChatStatus.Closed, chat.Status);
        Assert.Contains(bots.GetBackingProject(bot).Items, i => i.Id == chatId);
    }

    private sealed class NullSessionSink : ISessionSink
    {
        public void Output(ulong position, ReadOnlySpan<byte> bytes) { }
        public void Resized(ulong position, int columns, int rows) { }
        public void Reset(ulong position) { }
        public void Exited(int? exitCode) { }
    }

    private sealed class SimpleAppPaths(string root) : IAppPaths
    {
        public string DataDirectory => Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");
    }

    private sealed class GatedTerminalConnection(Task? disposeGate) : ITerminalConnection
    {
        private readonly TaskCompletionSource<TerminalExit> _exit = new();
        public bool DisposeStarted { get; private set; }
        public bool IsEnded { get; private set; }
        public int ProcessId => 9001;
        public Task<TerminalExit> Exited => _exit.Task;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.WhenAny(Task.Delay(Timeout.Infinite, cancellationToken), _exit.Task).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            yield break;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);

        public async ValueTask DisposeAsync()
        {
            DisposeStarted = true;
            if (disposeGate is not null)
            {
                await disposeGate.ConfigureAwait(false);
            }
            IsEnded = true;
            _exit.TrySetResult(new TerminalExit(0, null));
        }
    }

    private sealed class GatedTerminalConnectionFactory : ITerminalConnectionFactory
    {
        public List<GatedTerminalConnection> Connections { get; } = [];
        public Task? NextDisposeGate { get; set; }

        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows)
        {
            var gate = NextDisposeGate;
            NextDisposeGate = null;
            var conn = new GatedTerminalConnection(gate);
            Connections.Add(conn);
            return conn;
        }
    }

    private sealed class GatedConfirmDialogService : IDialogService
    {
        private readonly FakeDialogService _inner = new();
        public Task<bool>? NextConfirm { get; set; }
        public int Asked { get; private set; }

        public Task<bool> ConfirmAsync(string title, string description, string confirmText, bool isDanger = false)
        {
            Asked++;
            var next = NextConfirm;
            NextConfirm = null;
            return next ?? Task.FromResult(true);
        }

        public Task<CloseWindowPromptResult> AskCloseWindowActionAsync() => _inner.AskCloseWindowActionAsync();
        public Task<NewProjectChoice?> AskNewProjectAsync(NewProjectChoice? initial = null) => _inner.AskNewProjectAsync(initial);
        public Task<ProjectAppearanceChoice?> AskProjectAppearanceAsync(Project project) => _inner.AskProjectAppearanceAsync(project);
        public Task<ProjectAppearanceChoice?> AskDeviceAppearanceAsync(string deviceKey, string deviceName, string subtitle, DeviceAppearance? current, string defaultColor, string? defaultIcon) =>
            _inner.AskDeviceAppearanceAsync(deviceKey, deviceName, subtitle, current, defaultColor, defaultIcon);
        public Task<AgentDefinition?> AskAgentDefinitionAsync(Octopus.App.Settings.Agents.AgentEditorModel model) => _inner.AskAgentDefinitionAsync(model);
        public Task<TunnelSpec?> AskTunnelAsync(TunnelSpec? initial, string host) => _inner.AskTunnelAsync(initial, host);
        public Task<Octopus.Ssh.SshHostDraft?> AskNewSshHostAsync() => _inner.AskNewSshHostAsync();
        public Task<Octopus.Ssh.SshHostDraft?> AskEditSshHostAsync(Octopus.Ssh.SshHost host) => _inner.AskEditSshHostAsync(host);
        public Task<string?> AskNameAsync(string title, string label, string? initial, string confirmText) => _inner.AskNameAsync(title, label, initial, confirmText);
        public Task<bool> RunAccountLoginAsync(string title, string description, LaunchSpec spec, bool autoCloseOnSuccess = true) => _inner.RunAccountLoginAsync(title, description, spec, autoCloseOnSuccess);
        public Task<Octopus.App.Services.Workspaces.CreateWorkspaceRequest?> AskCreateWorkspaceAsync(Project project, string repositoryRoot, IReadOnlyList<GitBranch> branches, IReadOnlyList<GitWorktree> worktrees, Octopus.App.Services.Workspaces.IGitHubTaskProvider taskProvider, Func<string, string> computePath, string homeDirectory, string? defaultAgentName, Octopus.App.Services.Workspaces.CreateWorkspaceRequest? initial = null, string? initialError = null) =>
            _inner.AskCreateWorkspaceAsync(project, repositoryRoot, branches, worktrees, taskProvider, computePath, homeDirectory, defaultAgentName, initial, initialError);
        public Task<Octopus.App.Services.Workspaces.WorkspaceCleanupRunSummary?> ShowInspectWorkspacesAsync(Octopus.App.Services.Workspaces.IWorkspaceCleanupService cleanup, IProjectService projects, IFileOpener? fileOpener = null) =>
            _inner.ShowInspectWorkspacesAsync(cleanup, projects, fileOpener);
        public Task<NewBotRequest?> AskNewBotAsync(string? initialTemplateId = null) => _inner.AskNewBotAsync(initialTemplateId);
        public Task ShowConnectorCatalogAsync(BotDefinition bot, IBotService bots) => _inner.ShowConnectorCatalogAsync(bot, bots);
        public Task<BotAvatarChoice?> AskBotAvatarAsync(BotDefinition bot) => _inner.AskBotAvatarAsync(bot);
        public Task ShowBotShareAsync(BotDefinition bot, IBotService bots) => _inner.ShowBotShareAsync(bot, bots);
        public Task<bool> ConfirmBotImportAsync(BotSharePayload payload) => _inner.ConfirmBotImportAsync(payload);
    }
}
