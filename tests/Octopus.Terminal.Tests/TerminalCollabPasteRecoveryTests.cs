using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Octopus.Core.Terminals;
using Octopus.Terminal.Avalonia;
using TKCode.Terminal.Avalonia;
using TKCode.Terminal.Core;
using Xunit;

namespace Octopus.Terminal.Tests;

[Collection(TerminalSessionCollection.Name)]
public class TerminalCollabPasteRecoveryTests
{
    private sealed class ControlledConnection : ITerminalConnection, ITerminalConnectionFactory
    {
        private readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();
        private readonly TaskCompletionSource<TerminalExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? _onWrite;

        public ControlledConnection(Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? onWrite = null)
        {
            _onWrite = onWrite;
        }

        public List<string> Writes { get; } = [];
        public int ProcessId => 1;
        public Task<TerminalExit> Exited => _exit.Task;

        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) => this;

        public void EmitOutput(string text) => _output.Writer.TryWrite(Encoding.UTF8.GetBytes(text));

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var chunk in _output.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken ct = default)
        {
            if (_onWrite is not null)
            {
                await _onWrite(input, ct).ConfigureAwait(false);
            }
            lock (Writes) Writes.Add(Encoding.UTF8.GetString(input.Span));
        }

        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);

        public void CompleteExit(int exitCode = 0)
        {
            _output.Writer.TryComplete();
            _exit.TrySetResult(new TerminalExit(exitCode, null));
        }

        public ValueTask DisposeAsync()
        {
            CompleteExit(0);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class MultiLinkFactory(Func<int, ControlledConnection> create) : ITerminalConnectionFactory
    {
        private int _count;
        public List<ControlledConnection> Connections { get; } = [];

        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows)
        {
            var conn = create(Interlocked.Increment(ref _count));
            lock (Connections) Connections.Add(conn);
            return conn;
        }
    }

    private static TerminalSession CreateSession(ITerminalConnectionFactory factory) =>
        new(
            new LaunchSpec("sh", [], null, new Dictionary<string, string>()),
            factory,
            new TerminalSize(80, 24, 8, 16),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            scrollbackLines: 100,
            isVisible: static () => false);

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (!predicate() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10, ct);
        }
        Assert.True(predicate());
    }

    [Fact]
    public async Task Process_exit_clears_IsRunning_without_requiring_ui_dispatcher()
    {
        var conn = new ControlledConnection();
        await using var session = CreateSession(conn);
        session.Start();
        Assert.True(session.IsRunning);

        conn.CompleteExit(0);
        await WaitUntilAsync(() => session.LastExit is not null, TestContext.Current.CancellationToken);

        Assert.False(session.IsRunning);
    }

    [Fact]
    public async Task DisposeAsync_waits_for_in_flight_writer_exit_before_completing()
    {
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowWriteExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerExited = false;
        var sawCancelToken = false;

        var conn = new ControlledConnection(async (_, ct) =>
        {
            writeStarted.TrySetResult();
            await allowWriteExit.Task.ConfigureAwait(false);
            sawCancelToken = ct.IsCancellationRequested;
            writerExited = true;
        });

        var session = CreateSession(conn);
        session.Start();

        session.Send("hello");
        await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        Assert.True(session.TryEnqueueCollabWrite("queued", session.Generation, TestContext.Current.CancellationToken, out var queuedAck));

        var disposeTask = session.DisposeAsync().AsTask();
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(disposeTask.IsCompleted);

        allowWriteExit.TrySetResult();
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        Assert.True(writerExited);
        Assert.True(sawCancelToken);
        Assert.False(await queuedAck.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Bracketed_paste_cancelled_before_submit_fences_collab_until_marked_clean()
    {
        var conn = new ControlledConnection();
        await using var session = CreateSession(conn);
        var notifications = 0;
        session.PendingInputRecoveryChanged += () => Interlocked.Increment(ref notifications);
        session.Start();

        var generation = session.Generation;
        Assert.Null(session.GetPendingInputRecovery());

        Assert.True(session.TryBeginCollabSubmission(generation, out var scope));
        using (scope)
        {
            Assert.False(session.TryBeginCollabSubmission(generation, out _));
            Assert.True(session.TryEnqueueCollabWrite("\x1b[200~hello\x1b[201~", generation, TestContext.Current.CancellationToken, out var pasteAck));
            Assert.True(await pasteAck.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
            scope!.MarkPasteLanded();
            // Dispose without MarkCommitted simulates cancellation between paste and submit.
        }

        var recovery = session.GetPendingInputRecovery();
        Assert.NotNull(recovery);
        Assert.True(recovery.RecoveryId > 0);
        Assert.Equal(generation, recovery.Generation);
        Assert.Equal(1, Volatile.Read(ref notifications));

        // Automated collaboration stays fenced while recovery is unresolved.
        Assert.False(session.TryBeginCollabSubmission(generation, out _));
        Assert.False(session.TryEnqueueCollabWrite("next\r", generation, TestContext.Current.CancellationToken, out _));

        // Stale recovery ID is rejected.
        Assert.False(session.MarkInputClean(recovery.RecoveryId + 999));
        Assert.NotNull(session.GetPendingInputRecovery());

        // Matching recovery ID clears the fence and allows collaboration again.
        Assert.True(session.MarkInputClean(recovery.RecoveryId));
        Assert.Null(session.GetPendingInputRecovery());
        Assert.Equal(2, Volatile.Read(ref notifications));

        Assert.True(session.TryBeginCollabSubmission(generation, out var resumed));
        resumed!.MarkCommitted();
        resumed.Dispose();
        Assert.Null(session.GetPendingInputRecovery());
    }

    [Fact]
    public async Task Cancellation_before_paste_write_starts_does_not_enter_recovery()
    {
        var firstWriteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeNumber = 0;

        var conn = new ControlledConnection(async (_, _) =>
        {
            if (Interlocked.Increment(ref writeNumber) == 1)
            {
                firstWriteStarted.TrySetResult();
                await releaseFirstWrite.Task.ConfigureAwait(false);
            }
        });

        await using var session = CreateSession(conn);
        session.Start();

        // Occupy WriteLoopAsync with an earlier write so the collab paste waits in the channel.
        session.Send("earlier");
        await firstWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        var generation = session.Generation;
        using var cts = new CancellationTokenSource();
        Assert.True(session.TryBeginCollabSubmission(generation, out var scope));
        using (scope)
        {
            Assert.True(session.TryEnqueueCollabWrite("\x1b[200~never-sent\x1b[201~", generation, cts.Token, out var pasteAck));
            cts.Cancel();
            Assert.False(await pasteAck.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
        }

        releaseFirstWrite.TrySetResult();
        await WaitUntilAsync(() => { lock (conn.Writes) return conn.Writes.Contains("earlier"); }, TestContext.Current.CancellationToken);

        Assert.Null(session.GetPendingInputRecovery());
        lock (conn.Writes)
        {
            Assert.DoesNotContain(conn.Writes, w => w.Contains("never-sent", StringComparison.Ordinal));
        }

        // Next collaboration submission proceeds cleanly without false fencing.
        Assert.True(session.TryBeginCollabSubmission(generation, out var nextScope));
        nextScope!.Dispose();
    }

    [Fact]
    public async Task Normal_tui_and_shell_input_never_blocks_collaboration()
    {
        var conn = new ControlledConnection();
        await using var session = CreateSession(conn);
        session.Start();

        // Enable focus reporting (1004), SGR mouse tracking (1000/1006), and bracketed paste (2004).
        conn.EmitOutput("\x1b[?1004h\x1b[?1000h\x1b[?1006h\x1b[?2004h");
        await WaitUntilAsync(() =>
        {
            var modes = session.CachedInputModes;
            return modes.FocusEvents && modes.MouseTracking != MouseTracking.None && modes.BracketedPaste;
        }, TestContext.Current.CancellationToken);

        using var router = new TerminalInputRouter(
            session,
            () => new MacTerminalKeymap(),
            () => Task.FromResult<string?>(null),
            () => Task.FromResult<string?>(null),
            _ => Task.CompletedTask,
            (_, _) => Task.FromResult(true),
            () => { });

        // Single-key TUI confirmations (y/n/space/digit without Enter), IME/combining text, focus, mouse, Esc, shell text.
        router.HandleText("y");
        router.HandleText("n");
        router.HandleText(" ");
        router.HandleText("1");
        router.HandleText("你好");
        router.HandleText("e\u0301");
        router.HandleFocus(true);
        router.HandleFocus(false);
        var geometry = new MouseGeometry(800, 480, 10, 20, 0, 0, 0, 0);
        router.HandlePointer(new TerminalPointerEventArgs(
            TerminalPointerKind.Press,
            new ViewportPoint(2, 3),
            new MouseInput(MouseAction.Press, MouseButton.Left, KeyMods.None, 20, 60),
            geometry,
            0));
        router.HandleKey(new TerminalKeyEventArgs(new KeyInput(TerminalKey.Escape, KeyAction.Press, KeyMods.None), global::Avalonia.Input.KeyModifiers.None));
        session.Send("ls -la");

        await WaitUntilAsync(() =>
        {
            lock (conn.Writes) return conn.Writes.Contains("ls -la");
        }, TestContext.Current.CancellationToken);

        lock (conn.Writes)
        {
            Assert.Contains("y", conn.Writes);
            Assert.Contains("你好", conn.Writes);
            Assert.Contains("e\u0301", conn.Writes);
            Assert.Contains("\x1b[I", conn.Writes);
            Assert.Contains("\x1b[O", conn.Writes);
            Assert.Contains("\x1b", conn.Writes);
            Assert.Contains(conn.Writes, w => w.StartsWith("\x1b[<", StringComparison.Ordinal));
        }

        // None of that normal TUI/IME/shell input may block collaboration dispatch.
        Assert.True(session.TryBeginCollabSubmission(session.Generation, out var scope));
        using (scope)
        {
            Assert.True(session.TryEnqueueCollabWrite("\x1b[200~cancelled\x1b[201~", session.Generation, TestContext.Current.CancellationToken, out var pasteAck));
            Assert.True(await pasteAck.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
            scope!.MarkPasteLanded();
        }
        Assert.NotNull(session.GetPendingInputRecovery());

        // Even while recovery is active, manual TUI/shell input still reaches the PTY so the user can clear the prompt.
        router.HandleKey(new TerminalKeyEventArgs(new KeyInput(TerminalKey.U, KeyAction.Press, KeyMods.Ctrl), global::Avalonia.Input.KeyModifiers.Control));
        router.HandleFocus(true);
        router.HandleText("clear");
        await WaitUntilAsync(() => { lock (conn.Writes) return conn.Writes.Contains("clear"); }, TestContext.Current.CancellationToken);
        lock (conn.Writes)
        {
            Assert.Contains("\u0015", conn.Writes);
            Assert.Contains("clear", conn.Writes);
        }
    }

    [Fact]
    public async Task Restart_and_exit_clear_pending_recovery_and_advance_generation()
    {
        var factory = new MultiLinkFactory(_ => new ControlledConnection());
        await using var session = CreateSession(factory);
        var notifications = 0;
        session.PendingInputRecoveryChanged += () => Interlocked.Increment(ref notifications);
        session.Start();

        var gen1 = session.Generation;
        Assert.True(session.TryBeginCollabSubmission(gen1, out var scope1));
        scope1!.MarkPasteLanded();
        scope1.Dispose();
        Assert.NotNull(session.GetPendingInputRecovery());

        await session.RestartAsync();
        var gen2 = session.Generation;
        Assert.True(gen2 > gen1);
        Assert.True(session.IsRunning);
        Assert.Null(session.GetPendingInputRecovery());
        Assert.Equal(2, Volatile.Read(ref notifications));

        // New generation accepts collaboration again, and natural exit clears recovery too.
        Assert.True(session.TryBeginCollabSubmission(gen2, out var scope2));
        scope2!.MarkPasteLanded();
        scope2.Dispose();
        Assert.NotNull(session.GetPendingInputRecovery());

        factory.Connections[^1].CompleteExit(0);
        await WaitUntilAsync(() => !session.IsRunning && session.GetPendingInputRecovery() is null, TestContext.Current.CancellationToken);
        Assert.Equal(4, Volatile.Read(ref notifications));
    }
}
