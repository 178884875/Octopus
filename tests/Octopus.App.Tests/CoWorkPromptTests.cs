using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Activity;
using Octopus.App.Composition;
using Octopus.App.CoWorkPrompt;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.StarPrompt;
using Octopus.App.Updates;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Remote.Relay;
using Octopus.Storage;
using Octopus.Updates;
using Xunit;

namespace Octopus.App.Tests;

public class CoWorkPromptTests
{
    private sealed class FakeClock(DateTimeOffset startUtc)
    {
        public DateTimeOffset Now { get; set; } = startUtc;
    }

    private sealed class RecordingFileOpener : IFileOpener
    {
        public List<string> OpenedUrls { get; } = [];
        public void Open(string path) { }
        public void Reveal(string path) { }
        public bool OpenUrl(string url) { OpenedUrls.Add(url); return true; }
    }

    private sealed class FakeCoWorkState : ICoWorkIntegrationState
    {
        public event EventHandler? Changed;
        public CoWorkIntegrationStatus? Status { get; private set; }
        public bool IsSignedIn { get; private set; }
        public string? AccountId { get; private set; }
        public bool IsBound => Status is { Bound: true };
        public string? BindUrl { get; set; } = "https://octoterm.si/account?view=settings";
        public int RefreshCallCount { get; private set; }

        public string? GetBindPageUrl() => Status?.BindUrl ?? BindUrl;

        public Task<CoWorkIntegrationStatus?> RefreshStatusAsync(bool autoSyncProviders = false, CancellationToken cancellationToken = default)
        {
            RefreshCallCount++;
            return Task.FromResult(Status);
        }

        public void Set(bool signedIn, string? accountId, CoWorkIntegrationStatus? status)
        {
            IsSignedIn = signedIn;
            AccountId = accountId;
            Status = status;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private static CoWorkIntegrationStatus UnboundStatus(bool enabled = true, string? bindUrl = "https://octoterm.si/api/integrations/cowork/bind") =>
        new(
            Enabled: enabled,
            Bound: false,
            Status: null,
            CoWorkUserId: null,
            CoWorkEmail: null,
            CoWorkDisplayName: null,
            SelectedTeamId: null,
            SelectedTeamName: null,
            TeamRole: null,
            Wallet: null,
            GatewayBaseUrl: "https://nextco.work",
            BindUrl: bindUrl,
            BoundAt: null,
            Error: null);

    private static CoWorkIntegrationStatus BoundStatus() =>
        new(
            Enabled: true,
            Bound: true,
            Status: "active",
            CoWorkUserId: "cw-1",
            CoWorkEmail: "user@example.com",
            CoWorkDisplayName: "User",
            SelectedTeamId: "team-1",
            SelectedTeamName: "Personal",
            TeamRole: "Owner",
            Wallet: new CoWorkWalletInfo("USD", 12.50m, 10m, 2.50m, 0m, 1m),
            GatewayBaseUrl: "https://nextco.work",
            BindUrl: null,
            BoundAt: DateTimeOffset.UtcNow,
            Error: null);

    private static (CoWorkPromptViewModel Vm, FakeCoWorkState CoWork, FakeClock Clock, FakeUpdateService Updates, RecordingFileOpener Opener) BuildHost(
        DateTimeOffset? startUtc = null,
        Action<CoWorkPromptSettings>? seedSettings = null,
        TimeSpan? showDelay = null,
        TimeSpan? openedNoticeDuration = null,
        bool autoStart = false)
    {
        var clock = new FakeClock(startUtc ?? new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero));
        var cowork = new FakeCoWorkState();
        var fakeUpdates = new FakeUpdateService();
        var opener = new RecordingFileOpener();
        var options = new CoWorkPromptOptions
        {
            AutoStart = autoStart,
            ShowDelay = showDelay ?? TimeSpan.Zero,
            OpenedNoticeDuration = openedNoticeDuration ?? TimeSpan.FromMinutes(1),
            UtcNow = () => clock.Now,
        };

        var original = AppHost.ConfigureOverrides;
        AppHost.ConfigureOverrides = services =>
        {
            original?.Invoke(services);
            services.Replace(ServiceDescriptor.Singleton<ICoWorkIntegrationState>(cowork));
            services.Replace(ServiceDescriptor.Singleton<IUpdateService>(fakeUpdates));
            services.Replace(ServiceDescriptor.Singleton<IFileOpener>(opener));
            services.Replace(ServiceDescriptor.Singleton(options));
        };
        AppHost.Reset();
        AppHost.Get<Octopus.App.Appearance.ThemeService>().Track();
        AppHost.ConfigureOverrides = original;

        if (seedSettings is not null)
        {
            AppHost.Get<ISettingsStore>().Update(s => seedSettings(s.CoWorkPrompt));
        }

        return (AppHost.Get<CoWorkPromptViewModel>(), cowork, clock, fakeUpdates, opener);
    }

    private static ProjectItem AddProjectWithAgent()
    {
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject("/tmp/octopus-cowork-test", "Octopus");
        var agent = new ProjectItem
        {
            Id = "agent-cw-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Claude Code",
        };
        projects.AddItem(project, agent);
        return agent;
    }

    [AvaloniaFact]
    public void DoesNotShowWhenSignedOutDisabledOrAlreadyBound()
    {
        var (vm, cowork, _, _, _) = BuildHost();
        vm.Start();

        // Signed out.
        Assert.False(vm.CanShowNow());
        Assert.False(vm.TryTriggerNow());

        // Signed in, but CoWork status not loaded yet.
        cowork.Set(signedIn: true, accountId: "acct-1", status: null);
        Assert.False(vm.CanShowNow());

        // Signed in, CoWork disabled on server.
        cowork.Set(signedIn: true, accountId: "acct-1", status: UnboundStatus(enabled: false));
        Assert.False(vm.CanShowNow());

        // Signed in, already bound.
        cowork.Set(signedIn: true, accountId: "acct-1", status: BoundStatus());
        Assert.False(vm.CanShowNow());

        // Signed in, enabled and unbound -> automatically triggers when ShowDelay == 0.
        cowork.Set(signedIn: true, accountId: "acct-1", status: UnboundStatus(enabled: true));
        Assert.True(vm.IsOpen);
        Assert.True(vm.IsPromptVisible);

        // Becoming bound hides it immediately.
        cowork.Set(signedIn: true, accountId: "acct-1", status: BoundStatus());
        Assert.False(vm.IsOpen);
        Assert.False(vm.IsPromptVisible);
    }

    [AvaloniaFact]
    public void RespectsEnvironmentConflictsAndYieldsWithoutBurningCount()
    {
        var (vm, cowork, _, updates, _) = BuildHost(showDelay: TimeSpan.FromSeconds(10), autoStart: false);
        vm.Start();
        var agent = AddProjectWithAgent();
        var activity = AppHost.Get<IItemActivityService>();

        cowork.Set(signedIn: true, accountId: "acct-1", status: UnboundStatus());

        activity.ReportStatus(agent.Id, ItemActivity.Error);
        Assert.False(vm.CanShowNow());

        activity.ReportStatus(agent.Id, ItemActivity.Waiting);
        Assert.False(vm.CanShowNow());

        activity.ReportStatus(agent.Id, ItemActivity.Idle);
        Assert.True(vm.CanShowNow());

        vm.SetSettingsOpen(true);
        Assert.False(vm.CanShowNow());
        vm.SetSettingsOpen(false);
        Assert.True(vm.CanShowNow());

        vm.SetWindowState(isActive: true, width: 640);
        Assert.False(vm.CanShowNow());
        vm.SetWindowState(isActive: false, width: 1200);
        Assert.False(vm.CanShowNow());
        vm.SetWindowState(isActive: true, width: 1200);

        Assert.True(vm.TryTriggerNow());
        Assert.True(vm.IsOpen);

        // Update card appears -> CoWork pill yields silently without incrementing PromptCount.
        updates.Set(s => s with { Status = UpdateStatus.Available, Offer = FakeUpdateService.Offer("1.3.1201") });
        Assert.True(AppHost.Get<UpdateCardViewModel>().IsOpen);
        Assert.False(vm.IsOpen);
        Assert.Equal(0, AppHost.Get<ISettingsStore>().Current.CoWorkPrompt.PromptCount);

        // Once update card closes, CoWork pill can still show.
        AppHost.Get<UpdateCardViewModel>().LaterCommand.Execute(null);
        Assert.True(vm.TryTriggerNow());
        Assert.True(vm.IsOpen);
    }

    [AvaloniaFact]
    public void MutuallyExcludesStarPrompt()
    {
        var now = new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
        var (vm, cowork, _, _, _) = BuildHost(now, showDelay: TimeSpan.FromSeconds(10));
        vm.Start();

        AppHost.Get<ISettingsStore>().Update(s =>
        {
            s.StarPrompt.FirstSeenUtc = now.AddDays(-5);
            s.StarPrompt.ActiveDaysCount = 4;
            s.StarPrompt.LastActiveDate = "2026-11-29";
            s.StarPrompt.CompletedAgentTurns = 10;
        });
        AddProjectWithAgent();
        var star = AppHost.Get<StarPromptViewModel>();
        star.Start();

        cowork.Set(signedIn: true, accountId: "acct-1", status: UnboundStatus());
        Assert.True(vm.TryTriggerNow());
        Assert.True(vm.IsOpen);

        // While CoWorkPrompt is open, StarPrompt must not show.
        Assert.False(star.CanShowNow());
        Assert.False(star.TryTriggerNow());

        // After CoWorkPrompt snoozes, StarPrompt becomes clear.
        vm.SnoozeCommand.Execute(null);
        Assert.False(vm.IsOpen);
        Assert.True(star.TryTriggerNow());
        Assert.True(star.IsOpen);

        // While StarPrompt is open, CoWorkPrompt cannot show even on another account.
        cowork.Set(signedIn: true, accountId: "acct-2", status: UnboundStatus());
        Assert.False(vm.CanShowNow());
    }

    [AvaloniaFact]
    public void TieredSnoozeCooldownsAndPermanentCapAfterThreeDismissals()
    {
        var start = new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
        var (vm, cowork, _, _, _) = BuildHost(start, showDelay: TimeSpan.FromSeconds(10));
        vm.Start();
        cowork.Set(signedIn: true, accountId: "acct-1", status: UnboundStatus());

        // 1st prompt: 7-day snooze.
        Assert.True(vm.TryTriggerNow());
        Assert.True(vm.CanSnooze);
        Assert.Contains("7", vm.SnoozeLabel);
        vm.ToggleCloseMenuCommand.Execute(null);
        Assert.True(vm.IsCloseMenuOpen);

        vm.SnoozeCommand.Execute(null);
        Assert.False(vm.IsOpen);
        var s1 = AppHost.Get<ISettingsStore>().Current.CoWorkPrompt;
        Assert.Equal("acct-1", s1.AccountId);
        Assert.Equal(1, s1.PromptCount);
        Assert.False(s1.DismissedForever);
        Assert.Equal(start.AddDays(7), s1.SnoozeUntilUtc);

        // Fresh launch during 7-day cooldown: blocked.
        var duringFirst = start.AddDays(5);
        var (vm2, cowork2, clock2, _, _) = BuildHost(duringFirst, s =>
        {
            s.AccountId = s1.AccountId;
            s.PromptCount = s1.PromptCount;
            s.SnoozeUntilUtc = s1.SnoozeUntilUtc;
        }, showDelay: TimeSpan.FromSeconds(10));
        vm2.Start();
        cowork2.Set(signedIn: true, accountId: "acct-1", status: UnboundStatus());
        Assert.False(vm2.TryTriggerNow());

        // Advance past 7 days -> 2nd prompt shows; snooze -> 14-day cooldown.
        clock2.Now = start.AddDays(8);
        Assert.True(vm2.TryTriggerNow());
        Assert.True(vm2.CanSnooze);
        Assert.Contains("14", vm2.SnoozeLabel);
        vm2.SnoozeCommand.Execute(null);
        var s2 = AppHost.Get<ISettingsStore>().Current.CoWorkPrompt;
        Assert.Equal(2, s2.PromptCount);
        Assert.Equal(clock2.Now.AddDays(14), s2.SnoozeUntilUtc);

        // Advance past 14 days on fresh launch -> 3rd (final) prompt: CanSnooze is false, × permanently silences.
        var after14 = clock2.Now.AddDays(15);
        var (vm3, cowork3, _, _, _) = BuildHost(after14, s =>
        {
            s.AccountId = s2.AccountId;
            s.PromptCount = s2.PromptCount;
            s.SnoozeUntilUtc = s2.SnoozeUntilUtc;
        }, showDelay: TimeSpan.FromSeconds(10));
        vm3.Start();
        cowork3.Set(signedIn: true, accountId: "acct-1", status: UnboundStatus());
        Assert.True(vm3.TryTriggerNow());
        Assert.False(vm3.CanSnooze);

        vm3.ToggleCloseMenuCommand.Execute(null);
        Assert.False(vm3.IsOpen);
        var s3 = AppHost.Get<ISettingsStore>().Current.CoWorkPrompt;
        Assert.Equal(3, s3.PromptCount);
        Assert.True(s3.DismissedForever);
        Assert.False(vm3.CanShowNow());
    }

    [AvaloniaFact]
    public void SwitchingAccountResetsSilencedStateForNewAccount()
    {
        var now = new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
        var (vm, cowork, _, _, _) = BuildHost(now, s =>
        {
            s.AccountId = "acct-1";
            s.PromptCount = 3;
            s.DismissedForever = true;
        }, showDelay: TimeSpan.FromSeconds(10));
        vm.Start();

        // acct-1 is permanently silenced.
        cowork.Set(signedIn: true, accountId: "acct-1", status: UnboundStatus());
        Assert.False(vm.CanShowNow());

        // Switching to acct-2 starts fresh for acct-2.
        cowork.Set(signedIn: true, accountId: "acct-2", status: UnboundStatus());
        Assert.True(vm.CanShowNow());
        Assert.True(vm.TryTriggerNow());
        Assert.True(vm.IsOpen);
    }

    [AvaloniaFact]
    public void ClickingLinkOpensBindUrlAppliesPoliteCooldownAndRefreshesOnWindowReturn()
    {
        var now = new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
        var (vm, cowork, clock, _, opener) = BuildHost(now, showDelay: TimeSpan.FromSeconds(10));
        vm.Start();
        cowork.Set(signedIn: true, accountId: "acct-1", status: UnboundStatus(bindUrl: "https://octoterm.si/api/integrations/cowork/bind"));

        Assert.True(vm.TryTriggerNow());
        vm.LinkNowCommand.Execute(null);

        Assert.Equal(["https://octoterm.si/api/integrations/cowork/bind"], opener.OpenedUrls);
        Assert.True(vm.IsOpen);
        Assert.False(vm.IsPromptVisible);
        Assert.True(vm.IsOpenedNoticeVisible);

        var saved = AppHost.Get<ISettingsStore>().Current.CoWorkPrompt;
        Assert.False(saved.DismissedForever);
        Assert.Equal(now.AddDays(7), saved.SnoozeUntilUtc);

        // User switches away to browser and returns within 2 minutes -> refreshes CoWork status.
        vm.SetWindowState(isActive: false, width: 1200);
        clock.Now = now.AddMinutes(2);
        vm.SetWindowState(isActive: true, width: 1200);
        Assert.Equal(1, cowork.RefreshCallCount);
    }

    [AvaloniaFact]
    public void PillRendersAndSwitchesStatesInShellView()
    {
        var now = new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
        var (vm, cowork, _, _, _) = BuildHost(now, showDelay: TimeSpan.FromSeconds(10));
        vm.Start();
        cowork.Set(signedIn: true, accountId: "acct-1", status: UnboundStatus());

        var shell = new ShellView { DataContext = AppHost.Get<ShellViewModel>() };
        var window = new Window { Width = 1200, Height = 760, Content = shell };
        window.Show();
        try
        {
            var view = shell.GetVisualDescendants().OfType<CoWorkPromptView>().Single();
            Assert.False(view.ClipToBounds);
            Assert.False(view.IsVisible);

            Assert.True(vm.TryTriggerNow());
            Assert.True(view.IsVisible);
            Assert.True(view.FindControl<Border>("PromptPill")!.IsVisible);
            Assert.False(view.FindControl<Border>("CloseMenuCard")!.IsVisible);
            Assert.False(view.FindControl<Border>("OpenedNoticePill")!.IsVisible);

            vm.ToggleCloseMenuCommand.Execute(null);
            Assert.True(view.FindControl<Border>("CloseMenuCard")!.IsVisible);

            vm.LinkNowCommand.Execute(null);
            Assert.False(view.FindControl<Border>("PromptPill")!.IsVisible);
            Assert.True(view.FindControl<Border>("OpenedNoticePill")!.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }
}
