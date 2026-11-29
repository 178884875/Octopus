namespace Octopus.Sandbox.Providers.Docker;

/// <summary>
/// Non-TTY Docker Engine hijacked exec stream demultiplexing Docker's 8-byte framed stdout/stderr protocol
/// (<c>[streamType(1), 0, 0, 0, lengthBE(4), payload...]</c>) while writing raw stdin bytes directly.
/// </summary>
internal sealed class DockerStdioConnection(
    DockerEngineClient? client,
    bool ownsClient,
    string execId,
    DockerHijackedStream hijacked) : ISandboxStdioConnection
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly TaskCompletionSource<int?> _exitCode = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    public async Task WriteStdinAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || data.IsEmpty)
        {
            return;
        }
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            await hijacked.Stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            await hijacked.Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task ReadLoopAsync(
        Action<ReadOnlyMemory<byte>> onStdout,
        Action<ReadOnlyMemory<byte>> onStderr,
        CancellationToken cancellationToken = default)
    {
        var header = new byte[8];
        var payloadBuf = new byte[16 * 1024];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (!await ReadExactAsync(hijacked.Stream, header, cancellationToken).ConfigureAwait(false))
                {
                    break;
                }

                var streamType = header[0];
                var length = (header[4] << 24) | (header[5] << 16) | (header[6] << 8) | header[7];
                if (length < 0 || length > 64 * 1024 * 1024)
                {
                    break;
                }
                if (length == 0)
                {
                    continue;
                }

                var remaining = length;
                while (remaining > 0)
                {
                    var toRead = Math.Min(remaining, payloadBuf.Length);
                    var n = await hijacked.Stream.ReadAsync(payloadBuf.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                    if (n == 0)
                    {
                        remaining = 0;
                        break;
                    }
                    remaining -= n;
                    var slice = payloadBuf.AsMemory(0, n);
                    if (streamType == 1)
                    {
                        onStdout(slice);
                    }
                    else if (streamType == 2)
                    {
                        onStderr(slice);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            int? code = null;
            if (client is not null && !string.IsNullOrWhiteSpace(execId))
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    var info = await client.InspectExecAsync(execId, cts.Token).ConfigureAwait(false);
                    code = info?.ExitCode;
                }
                catch
                {
                }
            }
            _exitCode.TrySetResult(code);
        }
    }

    public Task<int?> WaitForExitAsync(CancellationToken cancellationToken = default) =>
        _exitCode.Task.WaitAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        await hijacked.DisposeAsync().ConfigureAwait(false);
        if (ownsClient)
        {
            client?.Dispose();
        }
        _writeLock.Dispose();
        _exitCode.TrySetResult(null);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n == 0)
            {
                return false;
            }
            offset += n;
        }
        return true;
    }
}
