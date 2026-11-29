using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Octopus.Core.Terminals;
using Octopus.Terminal.Avalonia;
using TKCode.Terminal.Core;
using Xunit;

namespace Octopus.Terminal.Tests;

[Collection(TerminalSessionCollection.Name)]
public class SessionDisposalTests
{
    private sealed class DummyConnection : ITerminalConnection, ITerminalConnectionFactory
    {
        private readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();
        private readonly TaskCompletionSource<TerminalExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ProcessId => 1;
        public Task<TerminalExit> Exited => _exit.Task;

        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) => this;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var chunk in _output.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);

        public ValueTask DisposeAsync()
        {
            _output.Writer.TryComplete();
            _exit.TrySetResult(new TerminalExit(0, null));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DummyTap : ITerminalTap
    {
        public void OnOutput(ulong position, ReadOnlySpan<byte> bytes) { }
        public void OnResize(ulong position, TerminalSize size) { }
        public void OnReset(ulong position) { }
    }

    private sealed class DummySubscriber
    {
        public void OnFrame(FrameSnapshot _) { }
        public void OnTitle(string _) { }
        public void OnBell() { }
        public void OnExit(TerminalExit _) { }
        public void OnSizeOwner() { }
    }

    [Fact]
    public async Task DisposeAsync_clears_taps_size_owner_and_event_subscribers()
    {
        var wire = new DummyConnection();
        var session = new TerminalSession(
            new LaunchSpec("sh", [], null, new Dictionary<string, string>()),
            wire,
            new TerminalSize(80, 24, 8, 16),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            scrollbackLines: 1000,
            isVisible: static () => false);
        session.Start();

        var refs = AttachTrackedState(session);
        Assert.True(HasSizeOwner(session));

        await session.DisposeAsync();
        Assert.False(HasSizeOwner(session));

        for (var i = 0; i < 6 && refs.Any(static r => r.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Assert.All(refs, static r => Assert.False(r.IsAlive));
        GC.KeepAlive(session);
    }

    private sealed class DisposableCounter : IDisposable
    {
        private int _disposeCount;
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public void Dispose() => Interlocked.Increment(ref _disposeCount);
    }

    private sealed class StagedExitConnection : ITerminalConnection, ITerminalConnectionFactory
    {
        private readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();
        private readonly TaskCompletionSource _processExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<TerminalExit> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ProcessId => 101;
        public Task ProcessExited => _processExited.Task;
        public Task<TerminalExit> Exited => _exited.Task;

        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) => this;
        public void SignalProcessExited() => _processExited.TrySetResult();

        public void FinishOutputAndExit(int exitCode)
        {
            _output.Writer.TryComplete();
            _exited.TrySetResult(new TerminalExit(exitCode, null));
        }

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var chunk in _output.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);

        public ValueTask DisposeAsync()
        {
            _processExited.TrySetResult();
            _output.Writer.TryComplete();
            _exited.TrySetResult(new TerminalExit(0, null));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SequenceConnectionFactory(Func<LaunchSpec, ITerminalConnection> create) : ITerminalConnectionFactory
    {
        public int StartCount { get; private set; }
        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows)
        {
            StartCount++;
            return create(spec);
        }
    }

    [Fact]
    public async Task TerminalSession_releases_launch_lease_on_process_exit_before_output_drain()
    {
        var conn = new StagedExitConnection();
        var lease = new DisposableCounter();
        var session = new TerminalSession(
            _ => new TerminalLaunch(new LaunchSpec("sh", [], null, new Dictionary<string, string>()), lease),
            conn,
            new TerminalSize(80, 24, 8, 16),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            scrollbackLines: 1000,
            isVisible: static () => false);

        session.Start();
        Assert.Equal(0, lease.DisposeCount);

        conn.SignalProcessExited();
        for (var i = 0; i < 40 && lease.DisposeCount == 0; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.Equal(1, lease.DisposeCount);
        Assert.False(conn.Exited.IsCompleted);

        conn.FinishOutputAndExit(0);
        await session.DisposeAsync();
        Assert.Equal(1, lease.DisposeCount);
    }

    [Fact]
    public async Task TerminalSession_rotates_lease_on_restart_releases_on_start_failure_and_preserves_on_registry_reattach()
    {
        var leases = new List<DisposableCounter>();
        var failNext = false;
        var factory = new SequenceConnectionFactory(_ =>
        {
            if (failNext) throw new InvalidOperationException("synthetic pty failure");
            return new StagedExitConnection();
        });

        var registry = new TerminalSessionRegistry();
        var launchCalls = 0;
        TerminalLaunch MakeLaunch(string leaseId)
        {
            launchCalls++;
            var lease = new DisposableCounter();
            leases.Add(lease);
            return new TerminalLaunch(new LaunchSpec("sh", [leaseId], null, new Dictionary<string, string>()), lease);
        }

        var s1 = registry.GetOrStart("item-1", MakeLaunch, factory, new TerminalSize(80, 24, 8, 16),
            TerminalPalettes.Dark, ColorScheme.Dark, 1000, out var created1);
        Assert.True(created1);
        Assert.Equal(1, launchCalls);
        Assert.Equal(0, leases[0].DisposeCount);

        // Reattaching to the existing session must not invoke the launch factory or dispose the running lease.
        var s2 = registry.GetOrStart("item-1", MakeLaunch, factory, new TerminalSize(80, 24, 8, 16),
            TerminalPalettes.Dark, ColorScheme.Dark, 1000, out var created2);
        Assert.False(created2);
        Assert.Same(s1, s2);
        Assert.Equal(1, launchCalls);
        Assert.Equal(0, leases[0].DisposeCount);

        // Restarting revokes the first lease and mints a second active lease.
        await s1.RestartAsync();
        Assert.Equal(2, launchCalls);
        Assert.Equal(1, leases[0].DisposeCount);
        Assert.Equal(0, leases[1].DisposeCount);

        // Failed restart revokes the newly minted lease immediately.
        failNext = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => s1.RestartAsync());
        Assert.Equal(3, launchCalls);
        Assert.Equal(1, leases[1].DisposeCount);
        Assert.Equal(1, leases[2].DisposeCount);

        await registry.CloseAsync("item-1");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool HasSizeOwner(TerminalSession session) => session.SizeOwner is not null;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] AttachTrackedState(TerminalSession session)
    {
        var tap = new DummyTap();
        _ = session.Tap(tap, TerminalSnapshotFormat.Native, out _);

        var owner = new object();
        session.ClaimSize(owner, new TerminalSize(80, 24, 8, 16));

        var subscriber = new DummySubscriber();
        session.FrameReady += subscriber.OnFrame;
        session.TitleChanged += subscriber.OnTitle;
        session.Bell += subscriber.OnBell;
        session.Exited += subscriber.OnExit;
        session.SizeOwnerChanged += subscriber.OnSizeOwner;

        return [new WeakReference(tap), new WeakReference(owner), new WeakReference(subscriber)];
    }
}
