using System.Net.Http.Headers;
using System.Text.Json;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Client;
using Octopus.Remote.Relay;

namespace Octopus.Mobile.Remote;

/// <summary>
/// Mobile-side CoWork integration for Octopus Cloud: fetches CoWork's model catalog via the signed-in account's
/// delegated JWT and resolves live <see cref="ResolvedTunnelUpstream"/> targets for <see cref="RemoteLlmProxyHandler"/>
/// directly over HTTPS (no loopback HttpListener required on iOS/Android).
/// </summary>
internal sealed class MobileCoWorkService : ILlmTunnelProviderResolver, IDisposable
{
    public const string AnthropicProviderId = "cowork-anthropic";
    public const string OpenAIResponsesProviderId = "cowork-openai-responses";
    public const string OpenAIChatProviderId = "cowork-openai-chat";

    private static readonly TimeSpan TokenRefreshLeadTime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ModelsCacheTtl = TimeSpan.FromMinutes(5);

    private readonly RelaySession _session;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private readonly SemaphoreSlim _modelsGate = new(1, 1);
    private CoWorkDelegatedToken? _cachedToken;
    private List<MobileCloudModelOption>? _cachedModels;
    private DateTimeOffset _modelsFetchedAt;
    private bool _disposed;

    public MobileCoWorkService(RelaySession session)
    {
        _session = session;
        _http = new HttpClient(RelayHttp.CreateHandler()) { Timeout = TimeSpan.FromSeconds(12) };
        _session.Changed += OnSessionChanged;
    }

    public async Task<MobileCloudProviderOption?> GetProviderForAgentAsync(string agentId, CancellationToken cancellationToken = default)
    {
        var token = await GetDelegatedTokenAsync(forceRefresh: false, cancellationToken).ConfigureAwait(false);
        if (token is null)
        {
            return null;
        }

        var (providerId, displayName, protocol, authPref, isAnthropic, isOpenAiResponses) = MapAgentToCoWorkProvider(agentId);
        var allModels = await GetAllModelsAsync(token, cancellationToken).ConfigureAwait(false);
        var filtered = FilterModels(allModels, isAnthropic, isOpenAiResponses);

        return new MobileCloudProviderOption(
            providerId,
            displayName,
            protocol,
            authPref,
            filtered);
    }

    public async Task<ResolvedTunnelUpstream?> ResolveUpstreamAsync(string providerId, CancellationToken cancellationToken = default)
    {
        if (!IsCoWorkProviderId(providerId))
        {
            return null;
        }

        var token = await GetDelegatedTokenAsync(forceRefresh: false, cancellationToken).ConfigureAwait(false);
        if (token is null || !Uri.TryCreate(token.GatewayBaseUrl, UriKind.Absolute, out var gatewayUri))
        {
            return null;
        }

        var root = gatewayUri.AbsoluteUri.TrimEnd('/');
        if (string.Equals(providerId, AnthropicProviderId, StringComparison.OrdinalIgnoreCase))
        {
            return new ResolvedTunnelUpstream(
                Protocol: "anthropic",
                BaseUrl: root,
                ApiKey: token.AccessToken,
                AuthEnvPreference: "ANTHROPIC_AUTH_TOKEN",
                CustomHeaders: null,
                AllowRemoteTunnel: true);
        }

        var protocol = string.Equals(providerId, OpenAIResponsesProviderId, StringComparison.OrdinalIgnoreCase)
            ? "openaiResponses"
            : "openaiChat";
        var openAiBase = root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? root : root + "/v1";
        return new ResolvedTunnelUpstream(
            Protocol: protocol,
            BaseUrl: openAiBase,
            ApiKey: token.AccessToken,
            AuthEnvPreference: null,
            CustomHeaders: null,
            AllowRemoteTunnel: true);
    }

    public void Invalidate()
    {
        _cachedToken = null;
        _cachedModels = null;
        _modelsFetchedAt = default;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _session.Changed -= OnSessionChanged;
        _http.Dispose();
        _tokenGate.Dispose();
        _modelsGate.Dispose();
    }

    private void OnSessionChanged() => Invalidate();

    internal static bool IsCoWorkProviderId(string? providerId) =>
        string.Equals(providerId, AnthropicProviderId, StringComparison.OrdinalIgnoreCase)
        || string.Equals(providerId, OpenAIResponsesProviderId, StringComparison.OrdinalIgnoreCase)
        || string.Equals(providerId, OpenAIChatProviderId, StringComparison.OrdinalIgnoreCase);

    internal static (string ProviderId, string DisplayName, string Protocol, string? AuthEnvPreference, bool IsAnthropic, bool IsOpenAiResponses) MapAgentToCoWorkProvider(string agentId)
    {
        var id = (agentId ?? "").Trim();
        if (id.Contains("claude", StringComparison.OrdinalIgnoreCase))
        {
            return (AnthropicProviderId, "CoWork (Anthropic)", "anthropic", "ANTHROPIC_AUTH_TOKEN", true, false);
        }
        if (id.Contains("codex", StringComparison.OrdinalIgnoreCase))
        {
            return (OpenAIResponsesProviderId, "CoWork (OpenAI Responses)", "openaiResponses", null, false, true);
        }
        return (OpenAIChatProviderId, "CoWork (OpenAI Chat)", "openaiChat", null, false, false);
    }

    private async Task<CoWorkDelegatedToken?> GetDelegatedTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        var current = _cachedToken;
        if (!forceRefresh && current is not null && current.ExpiresAt - DateTimeOffset.UtcNow > TokenRefreshLeadTime)
        {
            return current;
        }

        await _tokenGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            current = _cachedToken;
            if (!forceRefresh && current is not null && current.ExpiresAt - DateTimeOffset.UtcNow > TokenRefreshLeadTime)
            {
                return current;
            }

            var endpoint = await _session.GetAsync(fresh: forceRefresh, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (endpoint is null)
            {
                _cachedToken = null;
                return null;
            }

            var minted = await RelayCoWorkClient.MintDelegatedTokenAsync(endpoint.Url, endpoint.Token, scope: null, cancellationToken).ConfigureAwait(false);
            if (!minted.Succeeded || minted.Token is null)
            {
                _cachedToken = null;
                return null;
            }

            _cachedToken = minted.Token;
            return minted.Token;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private async Task<List<MobileCloudModelOption>> GetAllModelsAsync(CoWorkDelegatedToken token, CancellationToken cancellationToken)
    {
        var cached = _cachedModels;
        if (cached is not null && DateTimeOffset.UtcNow - _modelsFetchedAt < ModelsCacheTtl)
        {
            return cached;
        }

        await _modelsGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cached = _cachedModels;
            if (cached is not null && DateTimeOffset.UtcNow - _modelsFetchedAt < ModelsCacheTtl)
            {
                return cached;
            }

            var fetched = await FetchModelsAsync(token, cancellationToken).ConfigureAwait(false);
            if (fetched.Count > 0)
            {
                _cachedModels = fetched;
                _modelsFetchedAt = DateTimeOffset.UtcNow;
                return fetched;
            }

            return cached ?? [];
        }
        finally
        {
            _modelsGate.Release();
        }
    }

    private async Task<List<MobileCloudModelOption>> FetchModelsAsync(CoWorkDelegatedToken token, CancellationToken cancellationToken)
    {
        var list = new List<MobileCloudModelOption>();
        if (!Uri.TryCreate(token.GatewayBaseUrl, UriKind.Absolute, out var gatewayUri))
        {
            return list;
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(gatewayUri, "/v1/models"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return list;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(id)) continue;
                var displayName = item.TryGetProperty("display_name", out var dnEl) && dnEl.ValueKind == JsonValueKind.String ? dnEl.GetString() : null;
                if (!IsChatCapable(id)) continue;
                list.Add(new MobileCloudModelOption(
                    id,
                    string.IsNullOrWhiteSpace(displayName) ? id : displayName,
                    InferTier(id)));
            }
        }
        catch
        {
            // Fall back cleanly to default model list when gateway catalog is unreachable.
        }

        return list;
    }

    internal static List<MobileCloudModelOption> FilterModels(List<MobileCloudModelOption> all, bool isAnthropic, bool isOpenAiResponses)
    {
        if (all.Count == 0)
        {
            if (isAnthropic) return DefaultAnthropicFallbackModels();
            if (isOpenAiResponses) return DefaultOpenAiFallbackModels();
            return [.. DefaultAnthropicFallbackModels(), .. DefaultOpenAiFallbackModels()];
        }

        var filtered = all.Where(m =>
        {
            var id = m.Id;
            if (isAnthropic)
            {
                return id.Contains("claude", StringComparison.OrdinalIgnoreCase)
                    || IsDomesticMultiProtocolModel(id);
            }
            if (isOpenAiResponses)
            {
                return id.StartsWith("gpt", StringComparison.OrdinalIgnoreCase)
                    || id.StartsWith("o1", StringComparison.OrdinalIgnoreCase)
                    || id.StartsWith("o3", StringComparison.OrdinalIgnoreCase)
                    || id.StartsWith("o4", StringComparison.OrdinalIgnoreCase)
                    || id.Contains("codex", StringComparison.OrdinalIgnoreCase)
                    || IsDomesticMultiProtocolModel(id);
            }
            return true;
        }).ToList();

        return filtered.Count > 0 ? filtered : all.Take(20).ToList();
    }

    internal static bool IsDomesticMultiProtocolModel(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return false;
        var id = modelId.Trim();
        return id.Contains("deepseek", StringComparison.OrdinalIgnoreCase)
            || id.Contains("qwen", StringComparison.OrdinalIgnoreCase)
            || id.Contains("qwq", StringComparison.OrdinalIgnoreCase)
            || id.Contains("glm", StringComparison.OrdinalIgnoreCase)
            || id.Contains("zhipu", StringComparison.OrdinalIgnoreCase)
            || id.Contains("kimi", StringComparison.OrdinalIgnoreCase)
            || id.Contains("moonshot", StringComparison.OrdinalIgnoreCase)
            || id.Contains("minimax", StringComparison.OrdinalIgnoreCase)
            || id.Contains("abab", StringComparison.OrdinalIgnoreCase)
            || id.Contains("doubao", StringComparison.OrdinalIgnoreCase)
            || id.Contains("volcengine", StringComparison.OrdinalIgnoreCase)
            || id.Contains("seed-", StringComparison.OrdinalIgnoreCase)
            || id.StartsWith("seed", StringComparison.OrdinalIgnoreCase)
            || id.Contains("ernie", StringComparison.OrdinalIgnoreCase)
            || id.Contains("wenxin", StringComparison.OrdinalIgnoreCase)
            || id.Contains("hunyuan", StringComparison.OrdinalIgnoreCase)
            || id.Contains("baichuan", StringComparison.OrdinalIgnoreCase)
            || id.Contains("step-", StringComparison.OrdinalIgnoreCase)
            || id.Contains("stepfun", StringComparison.OrdinalIgnoreCase)
            || id.Contains("spark", StringComparison.OrdinalIgnoreCase)
            || id.Contains("internlm", StringComparison.OrdinalIgnoreCase)
            || id.Contains("sensechat", StringComparison.OrdinalIgnoreCase)
            || id.Contains("mimo", StringComparison.OrdinalIgnoreCase)
            || id.Contains("longcat", StringComparison.OrdinalIgnoreCase)
            || id.Contains("telechat", StringComparison.OrdinalIgnoreCase)
            || id.Contains("skywork", StringComparison.OrdinalIgnoreCase)
            || id.Contains("pangu", StringComparison.OrdinalIgnoreCase)
            || id.Contains("bailing", StringComparison.OrdinalIgnoreCase)
            || id.Contains("ling-", StringComparison.OrdinalIgnoreCase)
            || id.Contains("ring-", StringComparison.OrdinalIgnoreCase)
            || id.StartsWith("yi-", StringComparison.OrdinalIgnoreCase)
            || id.Contains("/yi-", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsChatCapable(string id)
    {
        return !id.Contains("embed", StringComparison.OrdinalIgnoreCase)
            && !id.Contains("rerank", StringComparison.OrdinalIgnoreCase)
            && !id.Contains("whisper", StringComparison.OrdinalIgnoreCase)
            && !id.Contains("tts", StringComparison.OrdinalIgnoreCase)
            && !id.Contains("dall-e", StringComparison.OrdinalIgnoreCase)
            && !id.Contains("moderation", StringComparison.OrdinalIgnoreCase)
            && !id.Contains("speech", StringComparison.OrdinalIgnoreCase)
            && !id.Contains("transcribe", StringComparison.OrdinalIgnoreCase)
            && !id.Contains("realtime", StringComparison.OrdinalIgnoreCase)
            && !id.Contains("sora", StringComparison.OrdinalIgnoreCase);
    }

    private static string InferTier(string modelId)
    {
        if (modelId.Contains("opus", StringComparison.OrdinalIgnoreCase) || modelId.Contains("pro", StringComparison.OrdinalIgnoreCase))
        {
            return "Flagship";
        }
        if (modelId.Contains("sonnet", StringComparison.OrdinalIgnoreCase))
        {
            return "Balanced";
        }
        if (modelId.Contains("haiku", StringComparison.OrdinalIgnoreCase) || modelId.Contains("mini", StringComparison.OrdinalIgnoreCase) || modelId.Contains("flash", StringComparison.OrdinalIgnoreCase))
        {
            return "Fast";
        }
        return "None";
    }

    private static List<MobileCloudModelOption> DefaultAnthropicFallbackModels() =>
    [
        new("claude-opus-4-6", "Claude Opus 4.6", "Flagship"),
        new("claude-sonnet-4-6", "Claude Sonnet 4.6", "Balanced"),
        new("claude-haiku-4-5", "Claude Haiku 4.5", "Fast"),
    ];

    private static List<MobileCloudModelOption> DefaultOpenAiFallbackModels() =>
    [
        new("gpt-5.4", "GPT-5.4", "Flagship"),
        new("gpt-5.4-mini", "GPT-5.4 Mini", "Fast"),
    ];
}
