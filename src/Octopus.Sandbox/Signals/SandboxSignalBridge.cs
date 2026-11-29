using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Octopus.Sandbox.Signals;

/// <summary>
/// Lightweight host-side HTTP-to-SignalHub bridge so coding agents running inside local containers
/// (<c>Docker</c> / <c>Podman</c>) can report status hooks (<c>working</c> / <c>waiting</c> / <c>done</c>) back to
/// Octopus via <c>http://host.docker.internal:&lt;port&gt;/signal</c> authenticated with the per-run constant-time token.
/// </summary>
public sealed class SandboxSignalBridge : IDisposable
{
    public const string TokenHeader = "X-Octopus-Signal-Token";
    public const int MaxBodyBytes = 1024 * 1024;

    private readonly Func<byte[], CancellationToken, Task>? _customForwarder;
    private readonly object _gate = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private string _hubAddress = "";
    private byte[] _tokenBytes = [];
    private bool _disposed;

    public SandboxSignalBridge()
    {
    }

    internal SandboxSignalBridge(Func<byte[], CancellationToken, Task> customForwarder)
    {
        _customForwarder = customForwarder;
    }

    public bool IsRunning => Port > 0 && !_disposed;

    public int Port { get; private set; }

    public string Token { get; private set; } = "";

    public string ContainerUrl => Port > 0 ? $"http://host.docker.internal:{Port}/signal" : "";

    /// <summary>Starts listening on an ephemeral host port and forwards authenticated POST envelopes to <paramref name="hubAddress"/>.</summary>
    public bool Start(string hubAddress, string token, IPAddress? bindAddress = null)
    {
        if (string.IsNullOrWhiteSpace(hubAddress) || string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }
            if (_listener is not null)
            {
                return true;
            }

            try
            {
                // On Linux Docker containers reach host.docker.internal via docker0 gateway; on macOS/Windows Docker Desktop
                // reaches loopback. Binding IPAddress.Any with a 256-bit constant-time verified token covers all three OSes.
                var addr = bindAddress ?? (OperatingSystem.IsLinux() ? IPAddress.Any : IPAddress.Loopback);
                var listener = new TcpListener(addr, 0);
                listener.Start(backlog: 32);
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                _hubAddress = hubAddress;
                Token = token;
                _tokenBytes = Encoding.UTF8.GetBytes(token);
                _listener = listener;
                _cts = new CancellationTokenSource();
                _ = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
                return true;
            }
            catch (SocketException)
            {
                return false;
            }
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await using var stream = client.GetStream();

                var parsed = await ReadHttpPostAsync(stream, timeout.Token).ConfigureAwait(false);
                if (parsed is null)
                {
                    await WriteResponseAsync(stream, 400, "Bad Request", timeout.Token).ConfigureAwait(false);
                    return;
                }

                if (!string.Equals(parsed.Method, "POST", StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(parsed.Path, "/signal", StringComparison.Ordinal))
                {
                    await WriteResponseAsync(stream, 404, "Not Found", timeout.Token).ConfigureAwait(false);
                    return;
                }

                if (!IsTokenValid(parsed.Token))
                {
                    await WriteResponseAsync(stream, 401, "Unauthorized", timeout.Token).ConfigureAwait(false);
                    return;
                }

                await ForwardToSignalHubAsync(parsed.Body, timeout.Token).ConfigureAwait(false);
                await WriteResponseAsync(stream, 204, "No Content", timeout.Token).ConfigureAwait(false);
            }
            catch
            {
                // Never crash background loop on malformed or abandoned container requests.
            }
        }
    }

    private bool IsTokenValid(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate) || _tokenBytes.Length == 0)
        {
            return false;
        }
        var candidateBytes = Encoding.UTF8.GetBytes(candidate.Trim());
        return candidateBytes.Length == _tokenBytes.Length
            && CryptographicOperations.FixedTimeEquals(candidateBytes, _tokenBytes);
    }

    private async Task ForwardToSignalHubAsync(byte[] payload, CancellationToken ct)
    {
        if (payload.Length == 0)
        {
            return;
        }

        // Ensure trailing newline expected by SignalHub's line-delimited envelope reader.
        byte[] framed;
        if (payload[^1] == (byte)'\n')
        {
            framed = payload;
        }
        else
        {
            framed = new byte[payload.Length + 1];
            Buffer.BlockCopy(payload, 0, framed, 0, payload.Length);
            framed[^1] = (byte)'\n';
        }

        if (_customForwarder is not null)
        {
            await _customForwarder(framed, ct).ConfigureAwait(false);
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            const string pipePrefix = @"\\.\pipe\";
            var pipeName = _hubAddress.StartsWith(pipePrefix, StringComparison.OrdinalIgnoreCase)
                ? _hubAddress[pipePrefix.Length..]
                : _hubAddress;
            await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(2000, ct).ConfigureAwait(false);
            await pipe.WriteAsync(framed, ct).ConfigureAwait(false);
            await pipe.FlushAsync(ct).ConfigureAwait(false);
        }
        else
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(_hubAddress), ct).ConfigureAwait(false);
            await using var netStream = new NetworkStream(socket, ownsSocket: false);
            await netStream.WriteAsync(framed, ct).ConfigureAwait(false);
            await netStream.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    private sealed record ParsedHttpRequest(string Method, string Path, string? Token, byte[] Body);

    private static async Task<ParsedHttpRequest?> ReadHttpPostAsync(Stream stream, CancellationToken ct)
    {
        var headerBytes = new List<byte>(512);
        var one = new byte[1];
        while (headerBytes.Count < 16_384)
        {
            var n = await stream.ReadAsync(one.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (n == 0) return null;
            headerBytes.Add(one[0]);
            var c = headerBytes.Count;
            if (c >= 4
                && headerBytes[c - 4] == (byte)'\r'
                && headerBytes[c - 3] == (byte)'\n'
                && headerBytes[c - 2] == (byte)'\r'
                && headerBytes[c - 1] == (byte)'\n')
            {
                break;
            }
        }

        var headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;

        var requestParts = lines[0].Split(' ', 3);
        if (requestParts.Length < 2) return null;

        var method = requestParts[0];
        var path = requestParts[1];
        string? token = null;
        var contentLength = 0;

        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            var name = lines[i][..colon].Trim();
            var val = lines[i][(colon + 1)..].Trim();
            if (name.Equals(TokenHeader, StringComparison.OrdinalIgnoreCase))
            {
                token = val;
            }
            else if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(val, out var parsedLen))
            {
                contentLength = parsedLen;
            }
        }

        if (contentLength is < 0 or > MaxBodyBytes)
        {
            return null;
        }

        var body = new byte[contentLength];
        var read = 0;
        while (read < contentLength)
        {
            var n = await stream.ReadAsync(body.AsMemory(read, contentLength - read), ct).ConfigureAwait(false);
            if (n == 0) return null;
            read += n;
        }

        return new ParsedHttpRequest(method, path, token, body);
    }

    private static async Task WriteResponseAsync(Stream stream, int code, string reason, CancellationToken ct)
    {
        var resp = Encoding.ASCII.GetBytes($"HTTP/1.1 {code} {reason}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(resp, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
            _listener?.Stop();
            _listener = null;
            Port = 0;
        }
    }
}
