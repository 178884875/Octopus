using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Octopus.App.Collab.Sessions;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.App.Terminals;
using Octopus.Core.Terminals;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.Avalonia;
using TKCode.Arc.Localization;
using TKCode.Terminal.Avalonia;
using TKCode.Terminal.Core;
using Xunit;

namespace Octopus.App.Tests;

public class TerminalCollabRecoveryUiTests
{
    private sealed class ScriptedConnection : ITerminalConnection, ITerminalConnectionFactory
    {
        private readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();
        private readonly TaskCompletionSource<TerminalExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Func<string, CancellationToken, ValueTask>? _onWrite;
        private readonly Func<ValueTask>? _onDispose;

        public ScriptedConnection(
            Func<string, CancellationToken, ValueTask>? onWrite = null,
            Func<ValueTask>? onDispose = null)
        {
            _onWrite = onWrite;
            _onDispose = onDispose;
        }

        public List<string> Writes { get; } = [];
        public int ProcessId => 1;
        public Task<TerminalExit> Exited => _exit.Task;

        public void EmitOutput(string text) => _output.Writer.TryWrite(Encoding.UTF8.GetBytes(text));

        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) => this;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var chunk in _output.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken ct = default)
        {
            var text = Encoding.UTF8.GetString(input.Span);
            lock (Writes) Writes.Add(text);
            if (_onWrite is not null)
            {
                await _onWrite(text, ct).ConfigureAwait(false);
            }
        }

        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);

        public async ValueTask DisposeAsync()
        {
            if (_onDispose is not null)
            {
                await _onDispose().ConfigureAwait(false);
            }
            _output.Writer.TryComplete();
            _exit.TrySetResult(new TerminalExit(0, null));
        }
    }

    private sealed class MultiConnectionFactory(Func<int, ScriptedConnection> create) : ITerminalConnectionFactory
    {
        private int _count;
        public List<ScriptedConnection> Connections { get; } = [];

        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows)
        {
            var conn = create(Interlocked.Increment(ref _count));
            lock (Connections) Connections.Add(conn);
            return conn;
        }
    }

    [Fact]
    public async Task Cancelled_bracketed_paste_fences_subsequent_collab_delivery_from_concatenating()
    {
        var registry = new TerminalSessionRegistry();
        using var cts = new CancellationTokenSource();
        var conn = new ScriptedConnection(onWrite: (text, _) =>
        {
            if (text.Contains("first-prompt", StringComparison.Ordinal))
            {
                cts.Cancel();
            }
            return ValueTask.CompletedTask;
        });

        var session = registry.GetOrStart(
            "item-1",
            new LaunchSpec("sh", [], null, new Dictionary<string, string>()),
            conn,
            new TerminalSize(80, 24, 8, 16),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            scrollbackLines: 100,
            out _);

        try
        {
            conn.EmitOutput("\x1b[?2004h");
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
            while (!session.CachedInputModes.BracketedPaste && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
            Assert.True(session.CachedInputModes.BracketedPaste);

            var bridge = new TerminalCollabSession("item-1", "claude", "Claude", "/tmp", registry, activity: null);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                bridge.DeliverCollabPromptAsync("first-prompt", "t1", "k1", cts.Token));

            var recovery = session.GetPendingInputRecovery();
            Assert.NotNull(recovery);

            var secondDelivered = await bridge.DeliverCollabPromptAsync("second-prompt", "t1", "k2", TestContext.Current.CancellationToken);
            Assert.False(secondDelivered);

            lock (conn.Writes)
            {
                Assert.DoesNotContain(conn.Writes, w => w.Contains("second-prompt", StringComparison.Ordinal));
                Assert.DoesNotContain(conn.Writes, w => w == "\r");
            }

            // Explicit confirmation unfences subsequent collaboration deliveries.
            Assert.True(session.MarkInputClean(recovery.RecoveryId));
            Assert.True(await bridge.DeliverCollabPromptAsync("third-prompt", "t1", "k3", TestContext.Current.CancellationToken));

            lock (conn.Writes)
            {
                Assert.Contains("\x1b[200~third-prompt\x1b[201~", conn.Writes);
                Assert.Contains("\r", conn.Writes);
            }
        }
        finally
        {
            await registry.CloseAllAsync();
        }
    }

    [AvaloniaFact]
    public async Task Recovery_bar_respects_prompt_layout_is_localized_and_keyboard_accessible()
    {
        var previousLang = ArcLanguage.Current;
        var project = AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-recovery-").FullName);
        var item = AppHost.Get<IItemOpener>().OpenTerminal()!;
        var registry = new TerminalSessionRegistry();
        using var cts = new CancellationTokenSource();
        var conn = new ScriptedConnection(onWrite: (text, _) =>
        {
            if (text.Contains("pending-paste", StringComparison.Ordinal))
            {
                cts.Cancel();
            }
            return ValueTask.CompletedTask;
        });

        var model = new TerminalTabViewModel(
            project,
            item,
            AppHost.Get<IItemLaunchService>(),
            conn,
            AppHost.Get<ISettingsStore>(),
            sessions: registry);
        var view = new TerminalTabView { DataContext = model };
        var window = new Window { Width = 760, Height = 360, Content = view };

        try
        {
            ArcLanguage.Set(LanguageTags.EnUS);
            window.Show();
            Assert.True(Frames.Until(() => registry.Find(item.Id) is { IsRunning: true }));

            var terminalControl = view.GetVisualDescendants().OfType<TerminalControl>().Single();
            var terminalView = terminalControl.GetVisualDescendants().OfType<TerminalView>().Single();
            var recoveryBar = terminalControl.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PendingInputRecoveryBar");
            var cleanButton = terminalControl.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "MarkInputCleanButton");
            var restartButton = terminalControl.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RestartTerminalRecoveryButton");

            Assert.False(recoveryBar.IsVisible);
            var heightBefore = terminalView.Bounds.Height;
            Assert.True(heightBefore > 0);

            conn.EmitOutput("\x1b[?2004h");
            var session = registry.Find(item.Id)!;
            Assert.True(Frames.Until(() => session.CachedInputModes.BracketedPaste));

            var bridge = new TerminalCollabSession(item.Id, "claude", "Claude", project.Path, registry, activity: null);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                bridge.DeliverCollabPromptAsync("pending-paste", "t1", "k1", cts.Token));

            Assert.True(Frames.Until(() => recoveryBar.IsVisible && recoveryBar.Bounds.Height > 0));

            // Dedicated bottom layout row: recovery bar sits below TerminalView and never occludes the bottom prompt.
            Assert.True(recoveryBar.Bounds.Top >= terminalView.Bounds.Bottom - 0.5);
            Assert.True(terminalView.Bounds.Height < heightBefore);

            var expectedShortcut = OperatingSystem.IsMacOS() ? "⌘R" : "Ctrl+Shift+R";
            var focusMods = OperatingSystem.IsMacOS()
                ? RawInputModifiers.Meta
                : RawInputModifiers.Control | RawInputModifiers.Shift;

            // Localized, discoverable, and keyboard-accessible actions.
            Assert.True(cleanButton.Focusable);
            Assert.True(restartButton.Focusable);
            var recoveryText = recoveryBar.GetVisualDescendants().OfType<TextBlock>().Single(t => t.FindAncestorOfType<Button>() is null);
            Assert.Contains(expectedShortcut, recoveryText.Text);
            Assert.Contains(expectedShortcut, AutomationProperties.GetName(recoveryBar));
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.TerminalCollabMarkInputClean), cleanButton.Content);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.TerminalCollabMarkInputClean), AutomationProperties.GetName(cleanButton));
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.Restart), restartButton.Content);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.Restart), AutomationProperties.GetName(restartButton));

            // Dynamic language switching updates localized labels and shortcut guidance live.
            ArcLanguage.Set(LanguageTags.ZhCN);
            Frames.Pump();
            Assert.Contains("聚焦", recoveryText.Text);
            Assert.Contains(expectedShortcut, recoveryText.Text);
            Assert.Contains(expectedShortcut, AutomationProperties.GetName(recoveryBar));
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.TerminalCollabMarkInputClean), cleanButton.Content);
            Assert.Equal("输入已清空", cleanButton.Content);
            Assert.Equal("重新启动", restartButton.Content);

            // Plain Tab with TerminalView focused still goes to the PTY and keeps terminal focus.
            terminalControl.FocusTerminal();
            Frames.Pump();
            Assert.True(terminalView.IsFocused);
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            window.KeyRelease(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            Assert.True(Frames.Until(() => { lock (conn.Writes) return conn.Writes.Contains("\t"); }));
            Assert.True(terminalView.IsFocused);

            // Recovery-focus gesture moves focus from TerminalView to the recovery bar without writing to the PTY.
            int writesBeforeGesture;
            lock (conn.Writes) writesBeforeGesture = conn.Writes.Count;
            window.KeyPress(Key.R, focusMods, PhysicalKey.R, null);
            window.KeyRelease(Key.R, focusMods, PhysicalKey.R, null);
            Frames.Pump();
            Assert.True(cleanButton.IsFocused);
            lock (conn.Writes) Assert.Equal(writesBeforeGesture, conn.Writes.Count);

            // Escape on the recovery bar returns focus to TerminalView without dismissing recovery or writing to the PTY.
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Frames.Pump();
            Assert.True(terminalView.IsFocused);
            Assert.True(recoveryBar.IsVisible);
            lock (conn.Writes) Assert.Equal(writesBeforeGesture, conn.Writes.Count);

            // Re-enter via keyboard gesture and activate with Enter (no programmatic button focus).
            window.KeyPress(Key.R, focusMods, PhysicalKey.R, null);
            window.KeyRelease(Key.R, focusMods, PhysicalKey.R, null);
            Frames.Pump();
            Assert.True(cleanButton.IsFocused);
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);

            Assert.True(Frames.Until(() => !recoveryBar.IsVisible && session.GetPendingInputRecovery() is null));
            Assert.Equal(heightBefore, terminalView.Bounds.Height, precision: 1);
            Assert.True(terminalView.IsFocused);
        }
        finally
        {
            ArcLanguage.Set(previousLang);
            await view.CloseAsync();
            await registry.CloseAllAsync();
            model.Dispose();
            window.Close();
            AppHost.Get<IProjectService>().RemoveProject(project.Id);
        }
    }

    [AvaloniaFact]
    public async Task Recovery_bar_restart_action_restarts_nonblocking_and_clears_recovery()
    {
        var factory = new MultiConnectionFactory(_ => new ScriptedConnection());
        var terminal = new TerminalControl { FontSize = 13 };
        var registry = new TerminalSessionRegistry();
        var window = new Window { Width = 720, Height = 360, Content = terminal };
        window.Show();
        terminal.Start(new LaunchSpec("sh", [], null, new Dictionary<string, string>()), factory, registry, "restart-item");

        try
        {
            Assert.True(Frames.Until(() => terminal.IsRunning && registry.Find("restart-item") is not null));
            var session = registry.Find("restart-item")!;
            var initialGen = session.Generation;

            Assert.True(session.TryBeginCollabSubmission(initialGen, out var scope));
            scope!.MarkPasteLanded();
            scope.Dispose();

            var terminalView = terminal.GetVisualDescendants().OfType<TerminalView>().Single();
            var recoveryBar = terminal.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PendingInputRecoveryBar");
            var cleanButton = terminal.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "MarkInputCleanButton");
            var restartButton = terminal.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RestartTerminalRecoveryButton");
            Assert.True(Frames.Until(() => recoveryBar.IsVisible));

            var focusMods = OperatingSystem.IsMacOS()
                ? RawInputModifiers.Meta
                : RawInputModifiers.Control | RawInputModifiers.Shift;
            terminal.FocusTerminal();
            Frames.Pump();
            Assert.True(terminalView.IsFocused);

            window.KeyPress(Key.R, focusMods, PhysicalKey.R, null);
            window.KeyRelease(Key.R, focusMods, PhysicalKey.R, null);
            Frames.Pump();
            Assert.True(cleanButton.IsFocused);

            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            window.KeyRelease(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            Frames.Pump();
            Assert.True(restartButton.IsFocused);

            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);

            Assert.True(Frames.Until(() => !recoveryBar.IsVisible && session.Generation > initialGen && terminal.IsRunning));
            Assert.Null(terminal.PendingInputRecovery);
            Assert.True(terminalView.IsFocused);
        }
        finally
        {
            await terminal.CloseAsync();
            await registry.CloseAllAsync();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Recovery_focus_gesture_works_with_default_keymap_and_is_inactive_when_bar_is_hidden()
    {
        var conn = new ScriptedConnection();
        var terminal = new TerminalControl
        {
            FontSize = 13,
            Keymap = new DefaultTerminalKeymap(),
        };
        var registry = new TerminalSessionRegistry();
        var window = new Window { Width = 720, Height = 360, Content = terminal };
        window.Show();
        terminal.Start(new LaunchSpec("sh", [], null, new Dictionary<string, string>()), conn, registry, "default-keymap-item");

        try
        {
            Assert.True(Frames.Until(() => terminal.IsRunning && registry.Find("default-keymap-item") is not null));
            var session = registry.Find("default-keymap-item")!;
            var terminalView = terminal.GetVisualDescendants().OfType<TerminalView>().Single();
            var recoveryBar = terminal.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PendingInputRecoveryBar");
            var recoveryText = recoveryBar.GetVisualDescendants().OfType<TextBlock>().Single(t => t.FindAncestorOfType<Button>() is null);
            var cleanButton = terminal.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "MarkInputCleanButton");
            var restartButton = terminal.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RestartTerminalRecoveryButton");

            // Normal control: when recovery bar is hidden, Ctrl+Shift+R does not steal focus from TerminalView.
            Assert.False(recoveryBar.IsVisible);
            terminal.FocusTerminal();
            Frames.Pump();
            Assert.True(terminalView.IsFocused);

            window.KeyPress(Key.R, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.R, null);
            window.KeyRelease(Key.R, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.R, null);
            Frames.Pump();
            Assert.True(terminalView.IsFocused);
            Assert.False(cleanButton.IsFocused);

            // Enter pending recovery state.
            Assert.True(session.TryBeginCollabSubmission(session.Generation, out var scope));
            scope!.MarkPasteLanded();
            scope.Dispose();
            Assert.True(Frames.Until(() => recoveryBar.IsVisible));
            Assert.Contains("Ctrl+Shift+R", recoveryText.Text);

            // Plain Ctrl+R and plain Tab remain terminal input while the recovery bar is visible.
            window.KeyPress(Key.R, RawInputModifiers.Control, PhysicalKey.R, null);
            window.KeyRelease(Key.R, RawInputModifiers.Control, PhysicalKey.R, null);
            Assert.True(Frames.Until(() => { lock (conn.Writes) return conn.Writes.Contains("\u0012"); }));
            Assert.True(terminalView.IsFocused);

            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            window.KeyRelease(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            Assert.True(Frames.Until(() => { lock (conn.Writes) return conn.Writes.Contains("\t"); }));
            Assert.True(terminalView.IsFocused);

            // Ctrl+Shift+R focuses the primary recovery button without writing to the PTY.
            int writesBeforeGesture;
            lock (conn.Writes) writesBeforeGesture = conn.Writes.Count;
            window.KeyPress(Key.R, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.R, null);
            window.KeyRelease(Key.R, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.R, null);
            Frames.Pump();
            Assert.True(cleanButton.IsFocused);
            lock (conn.Writes) Assert.Equal(writesBeforeGesture, conn.Writes.Count);

            // Tab / Shift+Tab traverse between recovery actions; Enter confirms clean and returns focus.
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            window.KeyRelease(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            Frames.Pump();
            Assert.True(restartButton.IsFocused);

            window.KeyPress(Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab, null);
            window.KeyRelease(Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab, null);
            Frames.Pump();
            Assert.True(cleanButton.IsFocused);

            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Assert.True(Frames.Until(() => !recoveryBar.IsVisible && session.GetPendingInputRecovery() is null));
            Assert.True(terminalView.IsFocused);
        }
        finally
        {
            await terminal.CloseAsync();
            await registry.CloseAllAsync();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task TerminalControl_RestartAsync_tolerates_close_or_replacement_mid_restart()
    {
        var disposeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDisposeFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowConn = new ScriptedConnection(onDispose: async () =>
        {
            disposeEntered.TrySetResult();
            await allowDisposeFinish.Task.ConfigureAwait(false);
        });

        var terminal = new TerminalControl { FontSize = 13 };
        var window = new Window { Width = 640, Height = 360, Content = terminal };
        window.Show();
        terminal.Start(new LaunchSpec("sh", [], null, new Dictionary<string, string>()), slowConn);
        try
        {
            Assert.True(Frames.Until(() => terminal.IsRunning));

            // Case 1: CloseAsync nulls _session while RestartAsync is awaiting StopLinkAsync.
            var restartTask = terminal.RestartAsync();
            await disposeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

            var closeTask = terminal.CloseAsync();
            allowDisposeFinish.TrySetResult();

            await restartTask;
            await closeTask;
            Frames.Pump();
            Assert.False(terminal.IsRunning);
            var messageBlocks = terminal.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => !string.IsNullOrEmpty(t.Text) && t.Text.Contains("Object reference", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.Empty(messageBlocks);

            // Case 2: Start replaces _session with a fresh running session while old RestartAsync is in flight.
            var disposeEntered2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowDisposeFinish2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var oldConn = new ScriptedConnection(onDispose: async () =>
            {
                disposeEntered2.TrySetResult();
                await allowDisposeFinish2.Task.ConfigureAwait(false);
            });
            var replacementConn = new ScriptedConnection();

            terminal.Start(new LaunchSpec("sh", [], null, new Dictionary<string, string>()), oldConn);
            Assert.True(Frames.Until(() => terminal.IsRunning));

            var staleRestart = terminal.RestartAsync();
            await disposeEntered2.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

            terminal.Start(new LaunchSpec("sh", [], null, new Dictionary<string, string>()), replacementConn);
            Assert.True(Frames.Until(() => terminal.IsRunning));

            allowDisposeFinish2.TrySetResult();
            await staleRestart;
            Frames.Pump();

            Assert.True(terminal.IsRunning);
        }
        finally
        {
            allowDisposeFinish.TrySetResult();
            await terminal.CloseAsync();
            window.Close();
        }
    }
}
