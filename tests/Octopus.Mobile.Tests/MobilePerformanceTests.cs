using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Mobile.Common;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Terminals;
using Octopus.Remote.Protocol;
using Octopus.Remote.Tests;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Headless Skia performance benchmark suite measuring real frame latency (ms), GC allocations (KB),
/// and visual-tree node counts across the critical mobile user journeys:
/// startup, root tab switching, page navigation, session entry (small/long GUI &amp; Terminal),
/// session switching (<c>ReplaceSession</c>), theme switching, and streaming Markdown bursts.
/// </summary>
public sealed class MobilePerformanceTests(ITestOutputHelper output)
{
    private readonly record struct Sample(double ElapsedMs, double AllocKb, int VisualNodes);

    private static Sample Measure(Control root, Action action)
    {
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        action();
        RenderFrame();
        sw.Stop();
        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        var nodes = root.GetVisualDescendants().Count();
        return new Sample(sw.Elapsed.TotalMilliseconds, (allocAfter - allocBefore) / 1024.0, nodes);
    }

    private static void RenderFrame()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private void LogRow(string name, Sample sample) =>
        output.WriteLine($"| {name,-42} | {sample.ElapsedMs,8:F2} ms | {sample.AllocKb,9:F1} KB | {sample.VisualNodes,6} nodes |");

    private void LogSeries(string name, IReadOnlyList<Sample> samples)
    {
        var ordered = samples.Select(s => s.ElapsedMs).OrderBy(v => v).ToArray();
        var median = ordered[ordered.Length / 2];
        var max = ordered[^1];
        var avgAlloc = samples.Average(s => s.AllocKb);
        var lastNodes = samples[^1].VisualNodes;
        output.WriteLine($"| {name,-42} | p50={median,5:F2} max={max,5:F2} ms | {avgAlloc,9:F1} KB | {lastNodes,6} nodes |");
    }

    [AvaloniaFact]
    public void Benchmark_navigation_tabs_pages_sessions_and_theme()
    {
        MobilePreferences.Current.ResetToDefaults();
        try
        {
            output.WriteLine("=== Mobile UI Performance Benchmark (Skia Headless) ===");

            // 1. Cold startup
            var startAlloc = GC.GetAllocatedBytesForCurrentThread();
            var startSw = Stopwatch.StartNew();
            using var phone = new Phone();
            RenderFrame();
            startSw.Stop();
            var startAllocKb = (GC.GetAllocatedBytesForCurrentThread() - startAlloc) / 1024.0;
            LogRow("1. Startup (MobileShell + HostsPage)", new Sample(startSw.Elapsed.TotalMilliseconds, startAllocKb, phone.Shell.GetVisualDescendants().Count()));

            var hostsPage = phone.Top<HostsPage>();
            var hostsVm = (HostsViewModel)hostsPage.DataContext!;

            // 2. Root tab switching (warm 5 rounds each)
            var tabNames = new[] { "Activity", "Bots", "Computers", "Me" };
            var tabSeries = Enumerable.Range(0, 4).Select(_ => new List<Sample>()).ToArray();
            for (var round = 0; round < 5; round++)
            {
                for (var tab = 0; tab < 4; tab++)
                {
                    var targetTab = (tab + 1) % 4;
                    var sample = Measure(phone.Shell, () => hostsVm.SelectedTab = targetTab);
                    if (round > 0) tabSeries[targetTab].Add(sample);
                }
            }
            for (var tab = 0; tab < 4; tab++)
            {
                LogSeries($"2. Tab switch -> {tabNames[tab]}", tabSeries[tab]);
            }

            // 3. Sub-page pushes (Settings, Diagnostics, Host)
            hostsVm.SelectedTab = HostsViewModel.TabAccount;
            RenderFrame();

            var settingsPush = new List<Sample>();
            var settingsPop = new List<Sample>();
            for (var i = 0; i < 4; i++)
            {
                var push = Measure(phone.Shell, () => hostsVm.OpenSettingsCommand.Execute(null));
                var pop = Measure(phone.Shell, () => phone.Shell.Back());
                Phone.Settle(350);
                if (i > 0)
                {
                    settingsPush.Add(push);
                    settingsPop.Add(pop);
                }
            }
            LogSeries("3a. Push SettingsPage", settingsPush);
            LogSeries("3b. Pop SettingsPage -> HostsPage", settingsPop);

            var diagPush = new List<Sample>();
            for (var i = 0; i < 4; i++)
            {
                var push = Measure(phone.Shell, () => hostsVm.OpenDiagnosticsCommand.Execute(null));
                phone.Shell.Back();
                Phone.Settle(350);
                if (i > 0) diagPush.Add(push);
            }
            LogSeries("3c. Push DiagnosticsPage", diagPush);

            var station = phone.Workspace.Hosts.Single(h => h.Id == "station");
            var hostPush = new List<Sample>();
            for (var i = 0; i < 4; i++)
            {
                var push = Measure(phone.Shell, () => phone.Shell.ShowHost(station));
                phone.Shell.Back();
                Phone.Settle(350);
                if (i > 0) hostPush.Add(push);
            }
            LogSeries("3d. Push HostPage", hostPush);

            // 4. Session entry & ReplaceSession switching (GUI <-> Terminal)
            phone.Shell.ShowHost(station);
            Phone.Settle(350);
            var guiSession = station.Projects[0].Sessions.Single(s => s.IsGui);
            var termSession = station.Projects[0].Sessions.First(s => !s.IsGui);

            var guiFirstFrame = Measure(phone.Shell, () => phone.Shell.ShowSession(guiSession));
            LogRow("4a. Enter GUI Conversation (1st frame)", guiFirstFrame);
            Assert.True(Phone.Until(() => phone.Top<ConversationPage>().DataContext is ConversationViewModel { IsLoaded: true }));
            var guiLoadedNodes = phone.Shell.GetVisualDescendants().Count();
            output.WriteLine($"    -> GUI Demo loaded visual nodes: {guiLoadedNodes}");

            var replaceToTerm = new List<Sample>();
            var replaceToGui = new List<Sample>();
            for (var i = 0; i < 4; i++)
            {
                var s1 = Measure(phone.Shell, () => phone.Shell.ReplaceSession(termSession));
                Assert.True(Phone.Until(() => phone.Shell.Top is TerminalPage));
                var s2 = Measure(phone.Shell, () => phone.Shell.ReplaceSession(guiSession));
                Assert.True(Phone.Until(() => phone.Shell.Top is ConversationPage p && ((ConversationViewModel)p.DataContext!).IsLoaded));
                if (i > 0)
                {
                    replaceToTerm.Add(s1);
                    replaceToGui.Add(s2);
                }
            }
            LogSeries("4b. ReplaceSession (GUI -> Terminal)", replaceToTerm);
            LogSeries("4c. ReplaceSession (Terminal -> GUI)", replaceToGui);

            // Pop back to root
            phone.Shell.ShowFirst();
            Phone.Settle(350);

            // 5. Theme switching (Dark -> Light -> System)
            var themeDark = new List<Sample>();
            var themeLight = new List<Sample>();
            for (var i = 0; i < 4; i++)
            {
                var d = Measure(phone.Shell, () => MobilePreferences.Current.ThemeMode = MobileThemeMode.Dark);
                var l = Measure(phone.Shell, () => MobilePreferences.Current.ThemeMode = MobileThemeMode.Light);
                if (i > 0)
                {
                    themeDark.Add(d);
                    themeLight.Add(l);
                }
            }
            LogSeries("5a. Theme switch -> Dark", themeDark);
            LogSeries("5b. Theme switch -> Light", themeLight);

            // 6. Streaming Markdown burst (60 deltas)
            var mdView = new MobileMarkdownView { IsStreaming = true };
            var mdHost = new Window { Width = 360, Height = 640, Content = mdView };
            mdHost.Show();
            RenderFrame();
            var mdSample = Measure(mdHost, () =>
            {
                for (var i = 1; i <= 60; i++)
                {
                    mdView.Markdown = $"## Analysis\n\nChecking **module {i}**.\n\n```csharp\nvar x = {i};\n```\n\nToken stream {i}";
                }
                mdView.IsStreaming = false;
            });
            LogRow("6. Markdown 60-token burst + flush", mdSample);
            output.WriteLine($"    -> Markdown rebuilds during 60-token burst: {mdView.RebuildCount} (reused prefix blocks: {mdView.LastReusedBlockCount})");
            mdHost.Close();

            Assert.True(mdView.RebuildCount <= 3, $"Expected throttled Markdown rebuilds, got {mdView.RebuildCount}");
        }
        finally
        {
            MobilePreferences.Current.ResetToDefaults();
        }
    }

    [AvaloniaFact]
    public async Task Benchmark_long_conversation_windowed_vs_full_expansion()
    {
        await using var relay = new FakeRelay();
        await using var studio = await Computer.StartAsync(relay);
        var project = studio.Workspace.AddProject("Octopus", "/home/ada/code/Octopus");
        var gui = studio.Workspace.AddItem(project, "长对话性能压测", "claude", surface: ItemSurfaces.Gui);
        var fakeConv = studio.Workspace.ConversationOf(gui.Id);

        for (var i = 1; i <= 60; i++)
        {
            fakeConv.Prompt(new AcpPromptMessage
            {
                ItemId = gui.Id,
                Text = $"第 {i} 轮排查：请检查 `MobileShell.cs` 与 `ConversationPage.axaml` 的渲染性能。\n```csharp\nvar turn = {i};\n```",
            });
        }

        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        phone.Pair(studio);

        var host = phone.Remote.Workspace.Hosts.Single(h => h.Id == studio.Identity.Id);
        Assert.True(Phone.Until(() => host.Projects.Count == 1 && host.Projects[0].Sessions.Count == 1));
        var session = host.Projects[0].Sessions[0];

        // Phase 1: Immediate push (skeleton frame, before snapshot mounts)
        var pushSample = Measure(phone.Shell, () => phone.Shell.ShowSession(session));
        LogRow("Long Conv (60+ entries) Push 1st frame", pushSample);

        // Phase 2: Windowed initial mount (latest 18 entries)
        var loadAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        var loadSw = Stopwatch.StartNew();
        Assert.True(Phone.Until(() => phone.Shell.Top is ConversationPage p && ((ConversationViewModel)p.DataContext!).IsLoaded && ((ConversationViewModel)p.DataContext!).Entries.Count >= 60));
        RenderFrame();
        loadSw.Stop();
        var loadAllocKb = (GC.GetAllocatedBytesForCurrentThread() - loadAllocBefore) / 1024.0;
        var vm = phone.Model<ConversationViewModel>();
        var windowedNodes = phone.Shell.GetVisualDescendants().Count();
        LogRow($"Long Conv Windowed ({vm.DisplayedEntries.Count}/{vm.Entries.Count} mounted)", new Sample(loadSw.Elapsed.TotalMilliseconds, loadAllocKb, windowedNodes));

        // Phase 3: Expand all remaining entries on demand (compare full visual-tree cost)
        var expandSample = Measure(phone.Shell, () =>
        {
            while (vm.HasHiddenEarlier) vm.LoadEarlierVisibleCommand.Execute(null);
        });
        LogRow($"Long Conv Full Expand ({vm.DisplayedEntries.Count}/{vm.Entries.Count} mounted)", expandSample);

        Assert.True(expandSample.VisualNodes > windowedNodes, "Windowed initial mount should create significantly fewer visual nodes than full mount.");
    }

    [AvaloniaFact]
    public void Profile_phase_breakdown_for_pages_and_tabs()
    {
        MobilePreferences.Current.ResetToDefaults();
        using var phone = new Phone();
        var hostsPage = phone.Top<HostsPage>();
        var hostsVm = (HostsViewModel)hostsPage.DataContext!;
        var station = phone.Workspace.Hosts.Single(h => h.Id == "station");
        var guiSession = station.Projects[0].Sessions.Single(s => s.IsGui);
        var termSession = station.Projects[0].Sessions.First(s => !s.IsGui);

        void Step(string label, Action act)
        {
            var alloc0 = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            act();
            sw.Stop();
            var kb = (GC.GetAllocatedBytesForCurrentThread() - alloc0) / 1024.0;
            output.WriteLine($"  {label,-38} | {sw.Elapsed.TotalMilliseconds,8:F2} ms | {kb,9:F1} KB");
        }

        // Warm up JIT once
        hostsVm.OpenSettingsCommand.Execute(null);
        RenderFrame();
        phone.Shell.Back();
        Phone.Settle(350);

        output.WriteLine("--- SettingsPage breakdown (warm) ---");
        Octopus.Mobile.Settings.SettingsViewModel? svm = null;
        Octopus.Mobile.Settings.SettingsPage? sp = null;
        Step("1. new SettingsViewModel", () => svm = new Octopus.Mobile.Settings.SettingsViewModel(phone.Workspace, phone.Account, phone.Shell));
        Step("2. new SettingsPage (XAML)", () => sp = new Octopus.Mobile.Settings.SettingsPage(svm!));
        using (var allocTracker = new AllocationSamplingListener())
        {
            Step("3. Stack.Push(SettingsPage)", () => phone.Shell.Stack!.Push(sp!));
            Step("4. RunJobs (Layout/ApplyTemplate)", () => Dispatcher.UIThread.RunJobs());
            output.WriteLine("  Top sampled allocations during Push+Layout:");
            foreach (var (typeName, kb, count) in allocTracker.TopTypes(12))
            {
                output.WriteLine($"    {kb,8:F1} KB ({count,3}x)  {typeName}");
            }
        }
        Step("5. ForceRenderTimerTick (Skia)", () => AvaloniaHeadlessPlatform.ForceRenderTimerTick());
        Step("6. RunJobs post-render", () => Dispatcher.UIThread.RunJobs());
        phone.Shell.Back();
        Phone.Settle(350);

        output.WriteLine("--- ConversationPage breakdown (warm) ---");
        // Warm up once
        phone.Shell.ShowSession(guiSession);
        RenderFrame();
        phone.Shell.Back();
        Phone.Settle(350);
        ConversationViewModel? cvm = null;
        ConversationPage? cp = null;
        Step("1. new ConversationViewModel", () => cvm = new ConversationViewModel(guiSession, phone.Workspace, phone.Shell));
        Step("2. new ConversationPage (XAML)", () => cp = new ConversationPage(cvm!));
        Step("3. Stack.Push(ConversationPage)", () => phone.Shell.Stack!.Push(cp!));
        Step("4. RunJobs (Layout/ApplyTemplate)", () => Dispatcher.UIThread.RunJobs());
        Step("5. ForceRenderTimerTick (Skia)", () => AvaloniaHeadlessPlatform.ForceRenderTimerTick());
        Step("6. RunJobs post-render", () => Dispatcher.UIThread.RunJobs());
        phone.Shell.Back();
        Phone.Settle(350);

        output.WriteLine("--- TerminalPage breakdown (warm) ---");
        phone.Shell.ShowSession(termSession);
        RenderFrame();
        phone.Shell.Back();
        Phone.Settle(350);
        TerminalViewModel? tvm = null;
        TerminalPage? tp = null;
        Step("1. new TerminalViewModel", () => tvm = new TerminalViewModel(termSession, phone.Workspace, phone.Shell));
        Step("2. new TerminalPage (XAML)", () => tp = new TerminalPage(tvm!));
        Step("3. Stack.Push(TerminalPage)", () => phone.Shell.Stack!.Push(tp!));
        Step("4. RunJobs (Layout/ApplyTemplate)", () => Dispatcher.UIThread.RunJobs());
        Step("5. ForceRenderTimerTick (Skia)", () => AvaloniaHeadlessPlatform.ForceRenderTimerTick());
        Step("6. RunJobs post-render", () => Dispatcher.UIThread.RunJobs());
        phone.Shell.Back();
        Phone.Settle(350);

        output.WriteLine("--- HostPage breakdown (warm) ---");
        phone.Shell.ShowHost(station);
        RenderFrame();
        phone.Shell.Back();
        Phone.Settle(350);
        HostViewModel? hvm = null;
        HostPage? hp = null;
        Step("1. new HostViewModel", () => hvm = new HostViewModel(station, phone.Workspace, phone.Shell));
        Step("2. new HostPage (XAML)", () => hp = new HostPage(hvm!));
        Step("3. Stack.Push(HostPage)", () => phone.Shell.Stack!.Push(hp!));
        Step("4. RunJobs (Layout/ApplyTemplate)", () => Dispatcher.UIThread.RunJobs());
        Step("5. ForceRenderTimerTick (Skia)", () => AvaloniaHeadlessPlatform.ForceRenderTimerTick());
        Step("6. RunJobs post-render", () => Dispatcher.UIThread.RunJobs());
        phone.Shell.Back();
        Phone.Settle(350);

        output.WriteLine("--- Tab switch -> Bots breakdown (warm) ---");
        hostsVm.SelectedTab = HostsViewModel.TabActivity;
        RenderFrame();
        Step("1. SelectedTab = TabBots", () => hostsVm.SelectedTab = HostsViewModel.TabBots);
        Step("2. RunJobs (Layout/ApplyTemplate)", () => Dispatcher.UIThread.RunJobs());
        Step("3. ForceRenderTimerTick (Skia)", () => AvaloniaHeadlessPlatform.ForceRenderTimerTick());
        Step("4. RunJobs post-render", () => Dispatcher.UIThread.RunJobs());
    }

    private sealed class AllocationSamplingListener : EventListener
    {
        private readonly ConcurrentDictionary<string, (long Bytes, int Count)> _byType = new(StringComparer.Ordinal);

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "Microsoft-Windows-DotNETRuntime")
            {
                // GCKeyword (0x1) at Verbose enables GCAllocationTick (~100 KB sampling).
                EnableEvents(eventSource, EventLevel.Verbose, (EventKeywords)0x1);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventName != "GCAllocationTick_V4" && eventData.EventName != "GCAllocationTick_V3") return;
            if (eventData.Payload is null || eventData.Payload.Count < 6) return;
            var amount = Convert.ToInt64(eventData.Payload[3]);
            var typeName = eventData.Payload[5]?.ToString() ?? "(unknown)";
            _byType.AddOrUpdate(typeName, (amount, 1), (_, prev) => (prev.Bytes + amount, prev.Count + 1));
        }

        public IReadOnlyList<(string TypeName, double Kb, int Count)> TopTypes(int limit) =>
            [.. _byType.OrderByDescending(kv => kv.Value.Bytes).Take(limit).Select(kv => (kv.Key, kv.Value.Bytes / 1024.0, kv.Value.Count))];
    }
}
