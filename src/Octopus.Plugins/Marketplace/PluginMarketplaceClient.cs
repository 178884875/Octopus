using System.Net;
using System.Text.Json.Serialization;

namespace Octopus.Plugins.Marketplace;

public sealed record MarketplacePluginSummary(
    string Id,
    string PublisherSlug,
    string PublisherName,
    bool PublisherVerified,
    string Name,
    string? LocalizedNameZh,
    string Description,
    string? LocalizedDescriptionZh,
    string Category,
    IReadOnlyList<string> Tags,
    string? Icon,
    string? Homepage,
    string? License,
    long Downloads,
    bool Featured,
    string? LatestVersion,
    DateTime UpdatedAt);

public sealed record MarketplacePluginVersion(
    string PluginId,
    string Version,
    int ApiVersion,
    string? OctopusRange,
    IReadOnlyList<string> Permissions,
    string RiskLevel,
    long PackageSize,
    string Sha256,
    string DownloadUrl,
    string ReviewStatus,
    string? Changelog,
    string? SubmissionNotes,
    DateTime SubmittedAt,
    DateTime? PublishedAt);

public sealed record MarketplaceCatalogEntry(MarketplacePluginSummary Plugin, MarketplacePluginVersion Latest);

public sealed record MarketplaceCatalogPage(int Total, int Page, int PageSize, IReadOnlyList<MarketplaceCatalogEntry> Items);

public sealed record MarketplacePluginDetail(
    MarketplacePluginSummary Plugin,
    string? ReadmeMd,
    IReadOnlyList<MarketplacePluginVersion> Versions);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(MarketplaceCatalogPage))]
[JsonSerializable(typeof(MarketplaceCatalogEntry))]
[JsonSerializable(typeof(MarketplacePluginSummary))]
[JsonSerializable(typeof(MarketplacePluginVersion))]
[JsonSerializable(typeof(MarketplacePluginDetail))]
internal sealed partial class MarketplaceClientJson : JsonSerializerContext;

/// <summary>HTTP client for the Octopus Server Plugin Marketplace (NativeAOT-safe source-generated JSON).</summary>
public sealed class PluginMarketplaceClient(HttpClient? httpClient = null)
{
    public const int MaxRedirects = MarketplaceEndpointPolicy.MaxRedirects;
    public const long MaxPackageBytes = MarketplaceEndpointPolicy.MaxPackageBytes;

    private readonly HttpClient _http = httpClient ?? new HttpClient(MarketplaceEndpointPolicy.CreateDefaultHandler()) { Timeout = TimeSpan.FromSeconds(20) };

    public async Task<MarketplaceCatalogPage> SearchAsync(
        string serverBaseUrl,
        string? query = null,
        string? category = null,
        string? sort = null,
        int? apiVersion = null,
        CancellationToken cancellationToken = default,
        bool trustConfiguredServer = false)
    {
        var baseUri = MarketplaceEndpointPolicy.ValidateServerUrl(serverBaseUrl, trustConfiguredServer);
        var baseUrl = baseUri.AbsoluteUri.TrimEnd('/');
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(query)) parts.Add($"q={Uri.EscapeDataString(query.Trim())}");
        if (!string.IsNullOrWhiteSpace(category) && category != "all") parts.Add($"category={Uri.EscapeDataString(category)}");
        if (!string.IsNullOrWhiteSpace(sort)) parts.Add($"sort={Uri.EscapeDataString(sort)}");
        if (apiVersion is { } api) parts.Add($"apiVersion={api}");
        var url = $"{baseUrl}/v1/plugins/catalog" + (parts.Count > 0 ? "?" + string.Join("&", parts) : "");

        using var resp = await MarketplaceEndpointPolicy.GetWithValidatedRedirectsAsync(
            _http,
            new Uri(url),
            baseUri,
            trustConfiguredServer,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await MarketplaceEndpointPolicy.ReadBoundedJsonAsync(
            resp,
            MarketplaceClientJson.Default.MarketplaceCatalogPage,
            MarketplaceEndpointPolicy.MaxMetadataBytes,
            cancellationToken).ConfigureAwait(false)
            ?? new MarketplaceCatalogPage(0, 1, 24, []);
    }

    /// <summary>Fetches a single published plugin's metadata and approved versions (<c>/api/plugins/{id}</c>).</summary>
    public async Task<MarketplacePluginDetail?> GetDetailAsync(
        string serverBaseUrl,
        string pluginId,
        CancellationToken cancellationToken = default,
        bool trustConfiguredServer = false)
    {
        var baseUri = MarketplaceEndpointPolicy.ValidateServerUrl(serverBaseUrl, trustConfiguredServer);
        var baseUrl = baseUri.AbsoluteUri.TrimEnd('/');
        var url = $"{baseUrl}/api/plugins/{Uri.EscapeDataString(pluginId.Trim())}";
        using var resp = await MarketplaceEndpointPolicy.GetWithValidatedRedirectsAsync(
            _http,
            new Uri(url),
            baseUri,
            trustConfiguredServer,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        return await MarketplaceEndpointPolicy.ReadBoundedJsonAsync(
            resp,
            MarketplaceClientJson.Default.MarketplacePluginDetail,
            MarketplaceEndpointPolicy.MaxMetadataBytes,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Downloads a <c>.octoplugin</c> package to a temporary file and verifies its SHA-256 checksum before returning the path.
    /// Caller owns deleting the returned file after staging.
    /// </summary>
    public async Task<string> DownloadVerifiedAsync(
        string serverBaseUrl,
        MarketplacePluginVersion version,
        CancellationToken cancellationToken = default,
        bool trustConfiguredServer = false)
    {
        if (!MarketplaceEndpointPolicy.IsValidSha256(version.Sha256))
        {
            throw new InvalidDataException("Package metadata is missing a valid SHA-256 checksum.");
        }

        var expectedSha = version.Sha256.Trim();
        var baseUri = MarketplaceEndpointPolicy.ValidateServerUrl(serverBaseUrl, trustConfiguredServer);
        var downloadUri = MarketplaceEndpointPolicy.ResolveDownloadUrl(
            baseUri,
            version.DownloadUrl,
            version.PluginId,
            version.Version,
            trustConfiguredServer);

        var tempFile = Path.Combine(Path.GetTempPath(), $"octopus-dl-{Guid.NewGuid():N}.octoplugin");
        try
        {
            using var resp = await MarketplaceEndpointPolicy.GetWithValidatedRedirectsAsync(
                _http,
                downloadUri,
                baseUri,
                trustConfiguredServer,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var actualSha = await MarketplaceEndpointPolicy.DownloadBoundedToFileWithSha256Async(
                resp,
                tempFile,
                MaxPackageBytes,
                cancellationToken).ConfigureAwait(false);

            if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Package checksum mismatch: expected {expectedSha}, got {actualSha}.");
            }

            return tempFile;
        }
        catch
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
            throw;
        }
    }
}
