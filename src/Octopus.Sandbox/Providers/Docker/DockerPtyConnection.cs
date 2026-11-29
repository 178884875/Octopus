using System.Runtime.CompilerServices;
using Octopus.Core.Terminals;
using Octopus.Terminal;

namespace Octopus.Sandbox.Providers.Docker;

/// <summary>
/// <see cref="ITerminalConnection"/> backed by a Docker Engine hijacked exec PTY stream.
/// </summary>
internal sealed class DockerPtyConnection : ITerminalConnection
{
    private readonly DockerEngineClient _client;
    private readonly bool _ownsClient;
    private readonly string _execId;
    private readonly DockerHijackedStream _hijacked;
    private readonly TaskCompletionSource<TerminalExit> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    public DockerPtyConnection(
        DockerEngineClient client,
        bool ownsClient,
        string execId,
        DockerHijackedStream hijacked,
        int processId = 0)
    {
        _client = client;
        _ownsClient = ownsClient;
        _execId = execId;
        _hijacked = hijacked;
        ProcessId = processId;
    }

    public int ProcessId { get; }

    public Task<TerminalExit> Exited => _exited.Task;

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var buffer = new byte[8192];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int read;
                try
                {
                    read = await _hijacked.Stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (IOException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                if (read <= 0)
                {
                    break;
                }

                var chunk = new byte[read];
                Buffer.BlockCopy(buffer, 0, chunk, 0, read);
                yield return chunk;
            }
        }
        finally
        {
            await CompleteExitAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || input.IsEmpty)
        {
            return;
        }
        try
        {
            await _hijacked.Stream.WriteAsync(input, cancellationToken).ConfigureAwait(false);
            await _hijacked.Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }
        try
        {
            await _client.ResizeExecAsync(_execId, columns, rows, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Ignore resize errors when the exec process has already exited.
        }
    }

    public ValueTask SignalAsync(TerminalSignal signal)
    {
        // In a PTY exec session, Ctrl+C (0x03) interrupts the foreground job; Kill/Hangup closes the stream.
        return signal switch
        {
            TerminalSignal.Interrupt => WriteAsync(new byte[] { 0x03 }),
            TerminalSignal.Terminate => WriteAsync(new byte[] { 0x03 }),
            _ => DisposeAsync(),
        };
    }

    public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _hijacked.DisposeAsync().ConfigureAwait(false);
        _exited.TrySetResult(new TerminalExit(0, null));
        if (_ownsClient)
        {
            _client.Dispose();
        }
    }

    private async Task CompleteExitAsync()
    {
        int? exitCode = null;
        try
        {
            var inspected = await _client.InspectExecAsync(_execId, CancellationToken.None).ConfigureAwait(false);
            if (inspected is { Running: false })
            {
                exitCode = inspected.ExitCode;
            }
        }
        catch
        {
        }
        _exited.TrySetResult(new TerminalExit(exitCode ?? 0, null));
    }
}
