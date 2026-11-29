using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Octopus.Plugins.Runtime.Modules;

namespace Octopus.Plugins.Marketplace;

/// <summary>
/// Shared endpoint, redirect, DNS-rebinding, size-cap, and integrity policy for both
/// <see cref="PluginMarketplaceClient"/> and <see cref="Skills.PluginSkillInstaller"/>:
/// <list type="bullet">
/// <item>Public/untrusted endpoints require <c>https://</c> and block loopback, private, link-local, and reserved addresses.</item>
/// <item>Local/private networks and <c>http://</c> are permitted only for an explicitly configured trusted marketplace origin.</item>
/// <item>Package/bundle download URLs and redirects must remain on the validated marketplace origin.</item>
/// <item>Downloads require a valid 64-hex SHA-256 digest and enforce strict byte caps.</item>
/// </list>
/// </summary>
public static class MarketplaceEndpointPolicy
{
    public const int MaxRedirects = 5;
    public const long MaxPackageBytes = 16L * 1024 * 1024;
    public const long MaxMetadataBytes = 4L * 1024 * 1024;

    internal static readonly HttpRequestOptionsKey<bool> TrustConfiguredEndpointOption = new("octopus.marketplace.trustConfiguredEndpoint");

    public static bool IsValidSha256(string? sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256)) return false;
        var span = sha256.AsSpan().Trim();
        if (span.Length != 64) return false;
        foreach (var ch in span)
        {
            if (!char.IsAsciiHexDigit(ch)) return false;
        }
        return true;
    }

    public static bool IsLocalhost(Uri uri)
    {
        var host = TrimBrackets(uri.IdnHost);
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip);
    }

    public static bool IsInternalHost(Uri uri) => NetModule.IsInternalHost(uri);

    public static bool IsInternalAddress(IPAddress address) => NetModule.IsInternal(address);

    /// <summary>
    /// Addresses that are never legitimate self-hosted marketplace endpoints even when configured
    /// (unspecified <c>0.0.0.0</c>/<c>::</c>, link-local/cloud-metadata <c>169.254.0.0/16</c>/<c>fe80::/10</c>, and multicast).
    /// </summary>
    public static bool IsForbiddenEvenWhenTrusted(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) return true;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return address.IsIPv6LinkLocal || address.IsIPv6Multicast;
        }
        var b = address.GetAddressBytes();
        return b[0] == 0
            || (b[0] == 169 && b[1] == 254)
            || b[0] >= 224;
    }

    public static bool IsSameOrigin(Uri expected, Uri candidate) =>
        string.Equals(expected.Scheme, candidate.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(TrimBrackets(expected.IdnHost), TrimBrackets(candidate.IdnHost), StringComparison.OrdinalIgnoreCase)
        && expected.Port == candidate.Port;

    public static bool IsSameOriginUrl(string? candidateUrl, string? trustedUrl)
    {
        if (!TryParseHttpUri(candidateUrl, out var candidate) || candidate is null) return false;
        if (!TryParseHttpUri(trustedUrl, out var trusted) || trusted is null) return false;
        return IsSameOrigin(trusted, candidate);
    }

    public static bool TryValidateServerUrl(
        string? rawUrl,
        out Uri? uri,
        out string? error,
        bool trustConfiguredServer = false,
        string? trustedServerUrl = null)
    {
        uri = null;
        error = null;
        if (string.IsNullOrWhiteSpace(rawUrl)
            || rawUrl.Contains('\\', StringComparison.Ordinal)
            || !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var parsed)
            || string.IsNullOrWhiteSpace(parsed.Host))
        {
            error = "Invalid server URL.";
            return false;
        }
        if (parsed.UserInfo.Length > 0)
        {
            error = "Server URL must not include credentials.";
            return false;
        }
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            error = "Server URL must use https://.";
            return false;
        }

        var host = TrimBrackets(parsed.IdnHost);
        if (IPAddress.TryParse(host, out var literalIp) && IsForbiddenEvenWhenTrusted(literalIp))
        {
            error = "Server URL points to a disallowed network address.";
            return false;
        }

        var isTrusted = trustConfiguredServer
            || (!string.IsNullOrWhiteSpace(trustedServerUrl) && IsSameOriginUrl(parsed.AbsoluteUri, trustedServerUrl));

        if (isTrusted)
        {
            uri = parsed;
            return true;
        }

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "Marketplace URLs must use https:// unless explicitly configured in settings.";
            return false;
        }

        if (IsInternalHost(parsed))
        {
            error = "Local or private marketplace hosts are only allowed when explicitly configured in settings.";
            return false;
        }

        uri = parsed;
        return true;
    }

    public static Uri ValidateServerUrl(
        string? rawUrl,
        bool trustConfiguredServer = false,
        string? trustedServerUrl = null)
    {
        if (!TryValidateServerUrl(rawUrl, out var uri, out var error, trustConfiguredServer, trustedServerUrl) || uri is null)
        {
            throw new InvalidOperationException(error ?? "Invalid marketplace server URL.");
        }
        return uri;
    }

    /// <summary>
    /// Resolves and validates a package or bundle download URL against its validated marketplace origin.
    /// Relative and absolute URLs are accepted only when they remain on the exact marketplace origin.
    /// </summary>
    public static bool TryResolveSameOriginUrl(
        Uri serverBaseUri,
        string? rawUrl,
        string fallbackPath,
        out Uri? resolvedUri,
        out string? error,
        bool trustConfiguredServer = false)
    {
        resolvedUri = null;
        error = null;
        var trimmed = rawUrl?.Trim();

        if (string.IsNullOrEmpty(trimmed))
        {
            var fallback = $"{serverBaseUri.AbsoluteUri.TrimEnd('/')}/{fallbackPath.TrimStart('/')}";
            return TryValidateSameOriginCandidate(serverBaseUri, fallback, trustConfiguredServer, out resolvedUri, out error);
        }

        if (trimmed.Contains('\\', StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            error = "Invalid package download URL.";
            return false;
        }

        // Check root-relative paths before UriKind.Absolute: on Unix/macOS, leading '/' parses as an absolute file:// URI.
        if (trimmed.StartsWith('/'))
        {
            if (Uri.TryCreate(serverBaseUri, trimmed, out var rootRelative)
                && IsSameOrigin(serverBaseUri, rootRelative))
            {
                return TryValidateSameOriginCandidate(serverBaseUri, rootRelative.AbsoluteUri, trustConfiguredServer, out resolvedUri, out error);
            }

            error = "Invalid package download URL.";
            return false;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absolute))
        {
            return TryValidateSameOriginCandidate(serverBaseUri, absolute.AbsoluteUri, trustConfiguredServer, out resolvedUri, out error);
        }

        if (Uri.TryCreate(trimmed, UriKind.Relative, out _))
        {
            var baseDirectory = new Uri(serverBaseUri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/");
            if (Uri.TryCreate(baseDirectory, trimmed, out var relative)
                && IsSameOrigin(serverBaseUri, relative))
            {
                return TryValidateSameOriginCandidate(serverBaseUri, relative.AbsoluteUri, trustConfiguredServer, out resolvedUri, out error);
            }
        }

        error = "Invalid package download URL.";
        return false;
    }

    public static bool TryResolveDownloadUrl(
        Uri serverBaseUri,
        string? rawDownloadUrl,
        string pluginId,
        string version,
        out Uri? downloadUri,
        out string? error,
        bool trustConfiguredServer = false) =>
        TryResolveSameOriginUrl(
            serverBaseUri,
            rawDownloadUrl,
            $"plugins/download/{Uri.EscapeDataString(pluginId)}/{Uri.EscapeDataString(version)}.octoplugin",
            out downloadUri,
            out error,
            trustConfiguredServer);

    public static Uri ResolveDownloadUrl(
        Uri serverBaseUri,
        string? rawDownloadUrl,
        string pluginId,
        string version,
        bool trustConfiguredServer = false)
    {
        if (!TryResolveDownloadUrl(serverBaseUri, rawDownloadUrl, pluginId, version, out var downloadUri, out var error, trustConfiguredServer)
            || downloadUri is null)
        {
            throw new InvalidOperationException(error ?? "Invalid package download URL.");
        }
        return downloadUri;
    }

    /// <summary>
    /// Validates an external URL before opening it in the OS browser: requires public <c>https://</c>
    /// unless it matches the explicitly configured <paramref name="trustedServerUrl"/> origin.
    /// </summary>
    public static bool TryValidateExternalUrl(string? rawUrl, out Uri? uri, string? trustedServerUrl = null) =>
        TryValidateServerUrl(rawUrl, out uri, out _, trustConfiguredServer: false, trustedServerUrl: trustedServerUrl);

    internal static SocketsHttpHandler CreateDefaultHandler(
        IWebProxy? proxy = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolveHost = null)
    {
        var resolver = resolveHost ?? Dns.GetHostAddressesAsync;
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = true,
            Proxy = proxy,
            Credentials = null,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = (context, ct) => ConnectAsync(context, proxy, resolver, ct),
        };
    }

    internal static async Task<HttpResponseMessage> GetWithValidatedRedirectsAsync(
        HttpClient http,
        Uri initialUri,
        Uri sourceBaseUri,
        bool trustConfiguredServer,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken)
    {
        var currentUri = ValidateSameOriginTarget(sourceBaseUri, initialUri, trustConfiguredServer);

        for (var hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            request.Options.Set(TrustConfiguredEndpointOption, trustConfiguredServer);
            var response = await http.SendAsync(request, completionOption, cancellationToken).ConfigureAwait(false);
            Uri? location;
            try
            {
                ValidateResponseUri(response, sourceBaseUri, trustConfiguredServer);

                if (!IsRedirectStatus(response.StatusCode) || response.Headers.Location is not { } redirectLocation)
                {
                    return response;
                }
                location = redirectLocation;
            }
            catch
            {
                response.Dispose();
                throw;
            }

            response.Dispose();
            if (hop >= MaxRedirects)
            {
                throw new InvalidOperationException("Too many redirects.");
            }

            if (!TryResolveRedirectUri(currentUri, location, out var nextUri) || nextUri is null)
            {
                throw new InvalidOperationException("Invalid redirect URL.");
            }

            currentUri = ValidateSameOriginTarget(sourceBaseUri, nextUri, trustConfiguredServer);
        }
    }

    internal static async Task<byte[]> ReadBoundedBytesAsync(
        HttpResponseMessage response,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > maxBytes)
        {
            throw new InvalidDataException($"Response exceeds the maximum allowed size of {maxBytes} bytes.");
        }

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException($"Response exceeds the maximum allowed size of {maxBytes} bytes.");
            }
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    internal static async Task<T?> ReadBoundedJsonAsync<T>(
        HttpResponseMessage response,
        JsonTypeInfo<T> jsonTypeInfo,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        var bytes = await ReadBoundedBytesAsync(response, maxBytes, cancellationToken).ConfigureAwait(false);
        var span = bytes.AsSpan();
        if (span.StartsWith(Encoding.UTF8.Preamble))
        {
            span = span[Encoding.UTF8.Preamble.Length..];
        }
        return JsonSerializer.Deserialize(span, jsonTypeInfo);
    }

    internal static async Task<string> DownloadBoundedToFileWithSha256Async(
        HttpResponseMessage response,
        string destinationPath,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > maxBytes)
        {
            throw new InvalidDataException($"Package exceeds the maximum allowed size of {maxBytes / 1024 / 1024} MB.");
        }

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long total = 0;

        await using (var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, useAsync: true))
        {
            while (true)
            {
                var read = await input.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
                if (total > maxBytes)
                {
                    throw new InvalidDataException($"Package exceeds the maximum allowed size of {maxBytes / 1024 / 1024} MB.");
                }
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                hash.AppendData(buffer, 0, read);
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static async ValueTask<Stream> ConnectAsync(
        SocketsHttpConnectionContext context,
        IWebProxy? configuredProxy,
        Func<string, CancellationToken, Task<IPAddress[]>> resolveHost,
        CancellationToken cancellationToken)
    {
        var trustConfigured = context.InitialRequestMessage.Options.TryGetValue(TrustConfiguredEndpointOption, out var trusted)
            && trusted;
        var proxy = configuredProxy ?? HttpClient.DefaultProxy;
        var isProxy = NetModule.IsConfiguredProxyConnection(proxy, context.InitialRequestMessage, context.DnsEndPoint);

        var addresses = await resolveHost(context.DnsEndPoint.Host, cancellationToken).ConfigureAwait(false);
        IPAddress[] usable;
        if (isProxy)
        {
            usable = addresses;
        }
        else if (trustConfigured)
        {
            usable = addresses.Where(a => !IsForbiddenEvenWhenTrusted(a)).ToArray();
        }
        else
        {
            usable = addresses.Where(a => !IsInternalAddress(a)).ToArray();
        }

        if (usable.Length == 0)
        {
            throw new HttpRequestException($"{context.DnsEndPoint.Host} resolves only to disallowed internal addresses.");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(usable, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static bool TryValidateSameOriginCandidate(
        Uri serverBaseUri,
        string candidateUrl,
        bool trustConfiguredServer,
        out Uri? resolvedUri,
        out string? error)
    {
        resolvedUri = null;
        if (!TryValidateServerUrl(candidateUrl, out var parsed, out error, trustConfiguredServer) || parsed is null)
        {
            return false;
        }
        if (!IsSameOrigin(serverBaseUri, parsed))
        {
            error = "Download or redirect URL must stay on the marketplace origin.";
            return false;
        }
        resolvedUri = parsed;
        return true;
    }

    private static Uri ValidateSameOriginTarget(Uri sourceBaseUri, Uri candidate, bool trustConfiguredServer)
    {
        if (!TryValidateSameOriginCandidate(sourceBaseUri, candidate.AbsoluteUri, trustConfiguredServer, out var valid, out var error)
            || valid is null)
        {
            throw new InvalidOperationException(error ?? "Destination URL is not allowed.");
        }
        return valid;
    }

    private static void ValidateResponseUri(HttpResponseMessage response, Uri sourceBaseUri, bool trustConfiguredServer)
    {
        if (response.RequestMessage?.RequestUri is { } finalUri)
        {
            ValidateSameOriginTarget(sourceBaseUri, finalUri, trustConfiguredServer);
        }
    }

    private static bool IsRedirectStatus(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static bool TryResolveRedirectUri(Uri currentUri, Uri location, out Uri? nextUri)
    {
        nextUri = null;
        var raw = location.OriginalString;
        if (string.IsNullOrWhiteSpace(raw) || raw.Contains('\\', StringComparison.Ordinal)) return false;

        if (!location.IsAbsoluteUri)
        {
            return Uri.TryCreate(currentUri, location, out nextUri);
        }

        if (location.IsFile && raw.StartsWith('/') && !raw.StartsWith("//", StringComparison.Ordinal))
        {
            return Uri.TryCreate(currentUri, raw, out nextUri);
        }

        nextUri = location;
        return true;
    }

    private static bool TryParseHttpUri(string? rawUrl, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(rawUrl)
            || rawUrl.Contains('\\', StringComparison.Ordinal)
            || !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var parsed)
            || string.IsNullOrWhiteSpace(parsed.Host)
            || parsed.UserInfo.Length > 0)
        {
            return false;
        }
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        uri = parsed;
        return true;
    }

    private static string TrimBrackets(string host) =>
        host.Length >= 2 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;
}
