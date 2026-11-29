using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Octopus.Sandbox.Security;

/// <summary>
/// Cross-platform host-side HTTP / HTTPS CONNECT egress proxy for <c>SandboxNetworkPolicy.EgressOnly</c>.
/// Blocks all private, loopback, link-local, and cloud-metadata IP ranges (including DNS rebinding checks before dialing)
/// and enforces isolated per-profile domain allowlists (e.g. <c>*.npmjs.org</c>, <c>github.com</c>, <c>api.anthropic.com</c>)
/// authenticated via constant-time <c>Proxy-Authorization</c> credentials so the host listener cannot be abused as an open proxy.
/// </summary>
public sealed class SandboxEgressProxy : IDisposable
{
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, IReadOnlyList<string>> _profilePolicies = new(StringComparer.Ordinal);
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private IReadOnlyList<string> _defaultAllowedDomains = [];
    private string _authToken = "";
    private byte[] _authTokenBytes = [];
    private bool _requireAuth;
    private bool _disposed;

    public bool IsRunning => Port > 0 && !_disposed;

    public int Port { get; private set; }

    public string ContainerProxyUrl => Port > 0 ? $"http://host.docker.internal:{Port}" : "";

    /// <summary>
    /// Registers an isolated domain allowlist for <paramref name="profileId"/> and returns the authenticated container proxy URL
    /// (<c>http://&lt;profileId&gt;:&lt;token&gt;@host.docker.internal:&lt;port&gt;</c>).
    /// </summary>
    public string RegisterProfilePolicy(string profileId, IEnumerable<string>? allowedDomains)
    {
        var key = string.IsNullOrWhiteSpace(profileId) ? "default" : profileId.Trim();
        _profilePolicies[key] = NormalizeDomains(allowedDomains);
        Volatile.Write(ref _requireAuth, true);
        return GetProfileProxyUrl(key);
    }

    public string GetProfileProxyUrl(string profileId)
    {
        if (Port <= 0)
        {
            return "";
        }
        var key = string.IsNullOrWhiteSpace(profileId) ? "default" : profileId.Trim();
        var token = Volatile.Read(ref _authToken);
        return string.IsNullOrEmpty(token)
            ? $"http://host.docker.internal:{Port}"
            : $"http://{Uri.EscapeDataString(key)}:{token}@host.docker.internal:{Port}";
    }

    /// <summary>Updates the default domain allowlist (used when no profile-specific policy is registered).</summary>
    public void UpdateAllowedDomains(IEnumerable<string>? domains) =>
        Volatile.Write(ref _defaultAllowedDomains, NormalizeDomains(domains));

    public bool Start(
        IEnumerable<string>? allowedDomains = null,
        IPAddress? bindAddress = null,
        bool requireAuthentication = false)
    {
        UpdateAllowedDomains(allowedDomains);
        lock (_gate)
        {
            if (_disposed) return false;
            if (_listener is not null) return true;
            try
            {
                var addr = bindAddress ?? (OperatingSystem.IsLinux() ? IPAddress.Any : IPAddress.Loopback);
                var listener = new TcpListener(addr, 0);
                listener.Start(backlog: 64);
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                _authToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
                _authTokenBytes = Encoding.UTF8.GetBytes(_authToken);
                _requireAuth = requireAuthentication;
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

    /// <summary>Returns true when <paramref name="address"/> belongs to loopback, RFC1918 LAN, link-local/metadata, or private IPv6 ranges.</summary>
    public static bool IsBlockedPrivateOrLocalIp(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork && bytes.Length == 4)
        {
            return bytes[0] switch
            {
                0 => true,                                           // 0.0.0.0/8
                10 => true,                                          // 10.0.0.0/8 (RFC 1918)
                100 => bytes[1] is >= 64 and <= 127,                 // 100.64.0.0/10 (CGNAT)
                127 => true,                                         // 127.0.0.0/8 (Loopback)
                169 => bytes[1] == 254,                              // 169.254.0.0/16 (Link-local & cloud metadata)
                172 => bytes[1] is >= 16 and <= 31,                  // 172.16.0.0/12 (RFC 1918)
                192 => bytes[1] == 168 || (bytes[1] == 0 && bytes[2] is 0 or 2), // 192.168.0.0/16
                >= 224 => true,                                      // Multicast & reserved
                _ => false,
            };
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6 && bytes.Length == 16)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
            {
                return true;
            }
            // Unique local addresses fc00::/7
            if ((bytes[0] & 0xFE) == 0xFC)
            {
                return true;
            }
            // Unspecified ::
            if (bytes.All(b => b == 0))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Matches a target host against an optional domain allowlist (supporting exact matches and <c>*.domain.com</c>).</summary>
    public static bool IsHostAllowedByDomains(string host, IReadOnlyList<string> allowedDomains)
    {
        if (allowedDomains.Count == 0)
        {
            return true;
        }

        var normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (normalized.Length == 0)
        {
            return false;
        }

        foreach (var rule in allowedDomains)
        {
            if (rule.StartsWith("*.", StringComparison.Ordinal))
            {
                var suffix = rule[1..]; // ".example.com"
                var bare = rule[2..];   // "example.com"
                if (normalized.Equals(bare, StringComparison.Ordinal)
                    || normalized.EndsWith(suffix, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            else if (normalized.Equals(rule, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string[] NormalizeDomains(IEnumerable<string>? domains) =>
        (domains ?? [])
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch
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
                await using var clientStream = client.GetStream();
                var rawHeaders = await ReadHeadersAsync(clientStream, ct).ConfigureAwait(false);
                if (rawHeaders is null) return;

                var headerText = Encoding.ASCII.GetString(rawHeaders);
                var firstLineEnd = headerText.IndexOf("\r\n", StringComparison.Ordinal);
                var requestLine = firstLineEnd > 0 ? headerText[..firstLineEnd] : headerText;
                var parts = requestLine.Split(' ', 3);
                if (parts.Length < 2)
                {
                    await WriteErrorAsync(clientStream, 400, "Bad Request", ct).ConfigureAwait(false);
                    return;
                }

                if (!TryAuthorizeAndResolveAllowlist(headerText, out var allowlist))
                {
                    await WriteProxyAuthRequiredAsync(clientStream, ct).ConfigureAwait(false);
                    return;
                }

                var method = parts[0];
                var target = parts[1];
                if (!TryParseTarget(method, target, out var host, out var port))
                {
                    await WriteErrorAsync(clientStream, 400, "Bad Request", ct).ConfigureAwait(false);
                    return;
                }

                if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                    || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
                    || host.Equals("host.docker.internal", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteErrorAsync(clientStream, 403, "Forbidden (Local Host Blocked)", ct).ConfigureAwait(false);
                    return;
                }

                if (!IsHostAllowedByDomains(host, allowlist))
                {
                    await WriteErrorAsync(clientStream, 403, "Forbidden (Domain Not In Allowlist)", ct).ConfigureAwait(false);
                    return;
                }

                var resolvedIp = await ResolvePublicIpAsync(host, ct).ConfigureAwait(false);
                if (resolvedIp is null)
                {
                    await WriteErrorAsync(clientStream, 403, "Forbidden (Private Network Blocked)", ct).ConfigureAwait(false);
                    return;
                }

                using var upstream = new TcpClient();
                await upstream.ConnectAsync(resolvedIp, port, ct).ConfigureAwait(false);
                await using var upstreamStream = upstream.GetStream();

                if (method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    var established = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
                    await clientStream.WriteAsync(established, ct).ConfigureAwait(false);
                    await clientStream.FlushAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    // Strip Proxy-Authorization header so the local sandbox proxy token is never forwarded upstream.
                    var sanitized = StripProxyAuthHeader(headerText);
                    await upstreamStream.WriteAsync(Encoding.ASCII.GetBytes(sanitized), ct).ConfigureAwait(false);
                    await upstreamStream.FlushAsync(ct).ConfigureAwait(false);
                }

                await Task.WhenAny(
                    clientStream.CopyToAsync(upstreamStream, ct),
                    upstreamStream.CopyToAsync(clientStream, ct)).ConfigureAwait(false);
            }
            catch
            {
                // Client disconnected or upstream failed.
            }
        }
    }

    private bool TryAuthorizeAndResolveAllowlist(string headerText, out IReadOnlyList<string> allowlist)
    {
        allowlist = Volatile.Read(ref _defaultAllowedDomains);
        var requireAuth = Volatile.Read(ref _requireAuth);

        var authHeader = ExtractHeaderValue(headerText, "Proxy-Authorization");
        if (string.IsNullOrWhiteSpace(authHeader))
        {
            return !requireAuth;
        }

        if (!authHeader.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(authHeader["Basic ".Length..].Trim()));
            var sep = decoded.IndexOf(':');
            if (sep < 0)
            {
                return false;
            }
            var profileId = Uri.UnescapeDataString(decoded[..sep]);
            var providedBytes = Encoding.UTF8.GetBytes(decoded[(sep + 1)..]);
            var expectedBytes = Volatile.Read(ref _authTokenBytes);
            if (expectedBytes.Length == 0
                || providedBytes.Length != expectedBytes.Length
                || !CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes))
            {
                return false;
            }

            if (_profilePolicies.TryGetValue(profileId, out var profileDomains))
            {
                allowlist = profileDomains;
            }
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string? ExtractHeaderValue(string headerText, string headerName)
    {
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var prefix = headerName + ":";
        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return lines[i][prefix.Length..].Trim();
            }
        }
        return null;
    }

    private static string StripProxyAuthHeader(string headerText)
    {
        var lines = headerText.Split("\r\n");
        var sb = new StringBuilder(headerText.Length);
        foreach (var line in lines)
        {
            if (line.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            sb.Append(line).Append("\r\n");
        }
        return sb.ToString();
    }

    private static async Task<IPAddress?> ResolvePublicIpAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var direct))
        {
            return IsBlockedPrivateOrLocalIp(direct) ? null : direct;
        }

        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            if (addresses.Length == 0)
            {
                return null;
            }
            // Reject if ANY resolved address is private/local to defeat DNS rebinding.
            foreach (var ip in addresses)
            {
                if (IsBlockedPrivateOrLocalIp(ip))
                {
                    return null;
                }
            }
            return addresses[0];
        }
        catch (SocketException)
        {
            return null;
        }
    }

    private static bool TryParseTarget(string method, string target, out string host, out int port)
    {
        host = "";
        port = 0;
        if (method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
        {
            var colon = target.LastIndexOf(':');
            if (colon <= 0 || !int.TryParse(target[(colon + 1)..], out port) || port is < 1 or > 65535)
            {
                return false;
            }
            host = target[..colon].Trim('[', ']');
            return host.Length > 0;
        }

        if (Uri.TryCreate(target, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            host = uri.Host;
            port = uri.Port > 0 ? uri.Port : (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? 443 : 80);
            return true;
        }
        return false;
    }

    private static async Task<byte[]?> ReadHeadersAsync(Stream stream, CancellationToken ct)
    {
        var buf = new List<byte>(512);
        var one = new byte[1];
        while (buf.Count < 32_768)
        {
            var n = await stream.ReadAsync(one.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (n == 0) return null;
            buf.Add(one[0]);
            var c = buf.Count;
            if (c >= 4 && buf[c - 4] == (byte)'\r' && buf[c - 3] == (byte)'\n' && buf[c - 2] == (byte)'\r' && buf[c - 1] == (byte)'\n')
            {
                return buf.ToArray();
            }
        }
        return null;
    }

    private static async Task WriteErrorAsync(Stream stream, int code, string reason, CancellationToken ct)
    {
        var text = $"HTTP/1.1 {code} {reason}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(text), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task WriteProxyAuthRequiredAsync(Stream stream, CancellationToken ct)
    {
        const string text = "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"OctopusSandbox\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(text), ct).ConfigureAwait(false);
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
