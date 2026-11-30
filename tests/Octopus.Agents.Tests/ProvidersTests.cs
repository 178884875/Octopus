using System.Text.Json;
using Octopus.Agents.Providers;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.Agents.Tests;

public sealed class ProvidersTests : IDisposable
{
    private readonly string _tempDir;
    private readonly TestAppPaths _paths;
    private readonly InMemorySecretStore _secrets;
    private readonly JsonProviderStore _store;
    private readonly ModelProviderService _service;
    private readonly ProviderMaterializer _materializer;
    private readonly IAgentCatalog _catalog;

    public ProvidersTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "octopus-providers-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _paths = new TestAppPaths(_tempDir);
        _secrets = new InMemorySecretStore();
        _store = new JsonProviderStore(_paths);
        _service = new ModelProviderService(_store, _secrets);
        _materializer = new ProviderMaterializer(_paths);
        _catalog = new AgentCatalog(_paths);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task Save_stores_secret_only_in_secret_store_never_in_providers_json()
    {
        const string realSecret = "sk-ant-super-secret-value-998877";
        var saved = await _service.SaveAsync(new ModelProviderRecord
        {
            Name = "Corp Gateway",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://gw.corp.internal/anthropic",
            Models =
            [
                new ManagedModelSpec { Id = "claude-sonnet-4-5", DisplayName = "Sonnet 4.5", Tier = ModelSlotTier.Balanced },
            ],
        }, realSecret);

        Assert.True(await _service.HasSecretAsync(saved.Id));
        Assert.Equal(realSecret, await _service.ReadSecretAsync(saved.Id));

        var jsonOnDisk = await File.ReadAllTextAsync(Path.Combine(_tempDir, "providers.json"));
        Assert.Contains("Corp Gateway", jsonOnDisk);
        Assert.DoesNotContain(realSecret, jsonOnDisk);

        await _service.RemoveAsync(saved.Id);
        Assert.False(await _service.HasSecretAsync(saved.Id));
        Assert.Null(_service.Find(saved.Id));
    }

    [Fact]
    public async Task Compatible_providers_filter_by_agent_protocol_and_remote_tunnel_flag()
    {
        var anthropic = await _service.SaveAsync(new ModelProviderRecord
        {
            Name = "Anthropic GW",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://gw.example/anthropic",
            AllowRemoteTunnel = true,
        }, "k1");

        var openai = await _service.SaveAsync(new ModelProviderRecord
        {
            Name = "OpenAI GW",
            Protocol = ProviderProtocol.OpenAIResponses,
            BaseUrl = "https://gw.example/v1",
            AllowRemoteTunnel = false,
        }, "k2");

        var geminiOfficial = await _service.SaveAsync(new ModelProviderRecord
        {
            Name = "Gemini Official",
            Protocol = ProviderProtocol.GeminiOfficialKey,
            BaseUrl = "",
            AllowRemoteTunnel = true,
        }, "k3");

        var claude = _catalog.Find("claude")!;
        var codex = _catalog.Find("codex")!;
        var agy = _catalog.Find("agy")!;
        var opencode = _catalog.Find("opencode")!;

        Assert.Single(_service.ListCompatibleProviders(claude), p => p.Id == anthropic.Id);
        Assert.Single(_service.ListCompatibleProviders(codex), p => p.Id == openai.Id);
        Assert.Empty(_service.ListCompatibleProviders(codex, requireRemoteTunnel: true));
        Assert.Single(_service.ListCompatibleProviders(agy), p => p.Id == geminiOfficial.Id);
        Assert.Equal(3, _service.ListCompatibleProviders(opencode).Count);
        Assert.Equal(2, _service.ListCompatibleProviders(opencode, requireRemoteTunnel: true).Count);
    }

    [Fact]
    public void Materialize_claude_sets_env_tier_slots_isolated_config_dir_and_unsets_conflicting_key()
    {
        var claude = _catalog.Find("claude")!;
        var provider = new ModelProviderRecord
        {
            Id = "corp-gw",
            Name = "Corp GW",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://gw.corp.example/anthropic",
            AuthEnvPreference = "ANTHROPIC_AUTH_TOKEN",
            IsolateConfigDir = true,
            Models =
            [
                new ManagedModelSpec { Id = "corp-opus", Tier = ModelSlotTier.Flagship, Enabled = true },
                new ManagedModelSpec { Id = "corp-sonnet", Tier = ModelSlotTier.Balanced, Enabled = true },
                new ManagedModelSpec { Id = "corp-haiku", Tier = ModelSlotTier.Fast, Enabled = true },
            ],
        };

        var result = _materializer.Materialize(claude, provider, "secret-token-123");

        Assert.Equal("https://gw.corp.example/anthropic", result.Environment["ANTHROPIC_BASE_URL"]);
        Assert.Equal("secret-token-123", result.Environment["ANTHROPIC_AUTH_TOKEN"]);
        Assert.False(result.Environment.ContainsKey("ANTHROPIC_API_KEY"));
        Assert.Contains("ANTHROPIC_API_KEY", result.UnsetEnvironment);
        Assert.Equal("corp-opus", result.Environment["ANTHROPIC_DEFAULT_OPUS_MODEL"]);
        Assert.Equal("corp-sonnet", result.Environment["ANTHROPIC_DEFAULT_SONNET_MODEL"]);
        Assert.Equal("corp-haiku", result.Environment["ANTHROPIC_DEFAULT_HAIKU_MODEL"]);
        Assert.True(result.Environment.TryGetValue("CLAUDE_CONFIG_DIR", out var isolatedDir));
        Assert.True(Directory.Exists(isolatedDir));
        Assert.StartsWith(_tempDir, isolatedDir);
        Assert.Equal("0", result.Environment[ProviderMaterializer.ClaudeAutoModeServerEnvName]);
    }

    [Fact]
    public void Materialize_claude_auto_mode_server_defaults_disabled_and_can_be_enabled_per_provider()
    {
        var claude = _catalog.Find("claude")!;
        var provider = new ModelProviderRecord
        {
            Id = "custom-anthropic",
            Name = "Custom Anthropic",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://gateway.example",
            EnableAutoModeServer = true,
        };

        var enabledResult = _materializer.Materialize(claude, provider, "sk-test");
        Assert.False(enabledResult.Environment.ContainsKey(ProviderMaterializer.ClaudeAutoModeServerEnvName));
        Assert.DoesNotContain(ProviderMaterializer.ClaudeAutoModeServerEnvName, ProviderMaterializer.BuildPreviewText(provider));

        provider.EnableAutoModeServer = false;
        var disabledResult = _materializer.Materialize(claude, provider, "sk-test");
        Assert.Equal("0", disabledResult.Environment[ProviderMaterializer.ClaudeAutoModeServerEnvName]);
        Assert.Contains($"{ProviderMaterializer.ClaudeAutoModeServerEnvName}=\"0\"", ProviderMaterializer.BuildPreviewText(provider));

        var tunnelDefault = _materializer.MaterializeTunnel(claude, new RemoteTunnelProviderSpec
        {
            GrantToken = "grant_12345678",
            DisplayName = "Remote GW",
            Protocol = ProviderProtocol.Anthropic,
        }, "http://127.0.0.1:49602/t/grant_12345678");
        Assert.Equal("0", tunnelDefault.Environment[ProviderMaterializer.ClaudeAutoModeServerEnvName]);

        var tunnelEnabled = _materializer.MaterializeTunnel(claude, new RemoteTunnelProviderSpec
        {
            GrantToken = "grant_87654321",
            DisplayName = "Remote GW",
            Protocol = ProviderProtocol.Anthropic,
            EnableAutoModeServer = true,
        }, "http://127.0.0.1:49602/t/grant_87654321");
        Assert.False(tunnelEnabled.Environment.ContainsKey(ProviderMaterializer.ClaudeAutoModeServerEnvName));
    }

    [Fact]
    public void Materialize_codex_generates_isolated_codex_home_config_toml_and_catalog()
    {
        var codex = _catalog.Find("codex")!;
        var provider = new ModelProviderRecord
        {
            Id = "codex-gw",
            Name = "Codex Proxy",
            Protocol = ProviderProtocol.OpenAIResponses,
            BaseUrl = "https://proxy.example/v1",
            Models =
            [
                new ManagedModelSpec
                {
                    Id = "gpt-5.4",
                    DisplayName = "GPT 5.4",
                    Enabled = true,
                    SupportedEfforts = ["low", "high"],
                },
            ],
        };

        var result = _materializer.Materialize(codex, provider, "sk-codex-key", selectedModelId: "gpt-5.4");

        Assert.True(result.Environment.TryGetValue("CODEX_HOME", out var codexHome));
        Assert.StartsWith(_tempDir, codexHome);
        Assert.Equal("sk-codex-key", result.Environment[ProviderMaterializer.ProviderKeyEnvName]);

        var configPath = Path.Combine(codexHome, "config.toml");
        var tomlBytes = File.ReadAllBytes(configPath);
        Assert.False(tomlBytes is [0xEF, 0xBB, 0xBF, ..], "config.toml must be written without a UTF-8 BOM.");
        var toml = File.ReadAllText(configPath);
        Assert.Contains("model_provider = \"octopus\"", toml);
        Assert.Contains("base_url = \"https://proxy.example/v1\"", toml);
        Assert.Contains($"env_key = \"{ProviderMaterializer.ProviderKeyEnvName}\"", toml);
        Assert.Contains("wire_api = \"responses\"", toml);

        var catalogPath = Path.Combine(codexHome, "catalog.json");
        var catalogBytes = File.ReadAllBytes(catalogPath);
        Assert.False(catalogBytes is [0xEF, 0xBB, 0xBF, ..], "catalog.json must be written without a UTF-8 BOM for Codex CLI serde_json.");
        var catalogJson = File.ReadAllText(catalogPath);
        using var doc = JsonDocument.Parse(catalogJson);
        Assert.Equal("gpt-5.4", doc.RootElement.GetProperty("models")[0].GetProperty("slug").GetString());
    }

    [Fact]
    public void Materialize_opencode_and_merge_preserves_signal_plugins()
    {
        var opencode = _catalog.Find("opencode")!;
        var provider = new ModelProviderRecord
        {
            Id = "oc-gw",
            Name = "OpenCode GW",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://oc.example/v1",
            Models =
            [
                new ManagedModelSpec { Id = "deepseek-r1", DisplayName = "DeepSeek R1", Enabled = true },
            ],
        };

        var result = _materializer.Materialize(opencode, provider, "sk-oc-secret");
        Assert.Equal("octopus/", result.ModelPrefix);
        Assert.True(result.Environment.TryGetValue("OPENCODE_CONFIG_CONTENT", out var providerJson));

        var signalJson = """{"plugin":["/tmp/octopus-signal-plugin.js"]}""";
        var merged = ProviderMaterializer.MergeOpenCodeConfigJson(providerJson!, signalJson);

        using var doc = JsonDocument.Parse(merged);
        Assert.Equal("/tmp/octopus-signal-plugin.js", doc.RootElement.GetProperty("plugin")[0].GetString());
        Assert.Equal("https://oc.example/v1", doc.RootElement.GetProperty("provider").GetProperty("octopus").GetProperty("options").GetProperty("baseURL").GetString());
    }

    [Fact]
    public void Materialize_tunnel_points_to_loopback_with_placeholder_token_and_zero_real_keys()
    {
        var claude = _catalog.Find("claude")!;
        var spec = new RemoteTunnelProviderSpec
        {
            GrantToken = "grant-abcdef1234567890",
            DisplayName = "My Mac Corp GW",
            Protocol = ProviderProtocol.Anthropic,
            Models = [new ManagedModelSpec { Id = "claude-sonnet-4-5", Tier = ModelSlotTier.Balanced, Enabled = true }],
        };

        var result = _materializer.MaterializeTunnel(claude, spec, "http://127.0.0.1:54321/t/grant-abcdef1234567890");
        Assert.Equal("http://127.0.0.1:54321/t/grant-abcdef1234567890", result.Environment["ANTHROPIC_BASE_URL"]);
        Assert.StartsWith("oct-tunnel-", result.Environment["ANTHROPIC_AUTH_TOKEN"]);
    }

    [Fact]
    public async Task Backend_resolver_enforces_4_tier_precedence_and_falls_back_when_disabled()
    {
        var pProfile = await _service.SaveAsync(new ModelProviderRecord
        {
            Name = "Profile GW",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://profile.example",
        }, "k-profile");
        var pProject = await _service.SaveAsync(new ModelProviderRecord
        {
            Name = "Project GW",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://project.example",
        }, "k-project");
        var pLaunch = await _service.SaveAsync(new ModelProviderRecord
        {
            Name = "Launch GW",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://launch.example",
        }, "k-launch");

        var resolver = new AgentBackendResolver(_service, _materializer);
        var claude = _catalog.Find("claude")!;
        var profile = new AgentProfile { DefaultBackend = AgentBackendRefs.Provider(pProfile.Id) };
        var project = new Project { AgentBackends = { ["claude"] = AgentBackendRefs.Provider(pProject.Id) } };
        var launch = new AgentLaunchOptions { BackendRef = AgentBackendRefs.Provider(pLaunch.Id) };

        // Tier 1: Launch wins over Project & Profile
        var r1 = await resolver.ResolveAsync(claude, profile, project, launch);
        Assert.Equal(pLaunch.Id, r1.Provider!.Id);

        // Tier 2: Project wins over Profile
        var r2 = await resolver.ResolveAsync(claude, profile, project, launch: null);
        Assert.Equal(pProject.Id, r2.Provider!.Id);

        // Tier 3: Profile wins when Project has no override
        var r3 = await resolver.ResolveAsync(claude, profile, project: null, launch: null);
        Assert.Equal(pProfile.Id, r3.Provider!.Id);

        // Fallback when provider is disabled
        _service.SetEnabled(pProfile.Id, false);
        var r4 = await resolver.ResolveAsync(claude, profile, project: null, launch: null);
        Assert.False(r4.IsProvider);
    }

    [Fact]
    public void ParseModels_filters_non_chat_models_for_openai_and_gemini_protocols()
    {
        const string geminiJson = """
            {
              "models": [
                {
                  "name": "models/gemini-2.5-pro",
                  "displayName": "Gemini 2.5 Pro",
                  "supportedGenerationMethods": ["generateContent", "countTokens"]
                },
                {
                  "name": "models/text-embedding-004",
                  "displayName": "Text Embedding 004",
                  "supportedGenerationMethods": ["embedContent"]
                },
                {
                  "name": "models/imagen-3.0-generate-002",
                  "displayName": "Imagen 3",
                  "supportedGenerationMethods": ["predict"]
                },
                {
                  "name": "models/gemini-2.5-flash-image",
                  "displayName": "Gemini 2.5 Flash Image",
                  "supportedGenerationMethods": ["generateContent"]
                }
              ]
            }
            """;

        var gemini = ModelProviderService.ParseModels(ProviderProtocol.Gemini, geminiJson);
        Assert.Equal(["gemini-2.5-pro"], gemini.Select(m => m.Id));

        const string openAiJson = """
            {
              "data": [
                { "id": "gpt-5.5", "display_name": "GPT-5.5" },
                { "id": "gpt-image-2.5-flare", "display_name": "GPT Image 2.5 Flare" },
                { "id": "doubao-seedance-2-0-260128", "display_name": "Seedance 2.0" },
                { "id": "seed-tts-2.0", "display_name": "Doubao 语音合成 2.0" }
              ]
            }
            """;

        var openAi = ModelProviderService.ParseModels(ProviderProtocol.OpenAIChat, openAiJson);
        Assert.Equal(["gpt-5.5"], openAi.Select(m => m.Id));
    }

    [Fact]
    public void Materialize_copilot_sets_byok_provider_type_url_key_and_model()
    {
        var copilot = _catalog.Find("copilot")!;
        var openAiProvider = new ModelProviderRecord
        {
            Id = "corp-oai",
            Name = "Corp OpenAI",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://gw.corp.example/v1",
            Models = [new ManagedModelSpec { Id = "gpt-5.4", Enabled = true }],
        };

        var oaiRes = _materializer.Materialize(copilot, openAiProvider, "sk-copilot-1", selectedModelId: "gpt-5.4");
        Assert.Equal("openai", oaiRes.Environment["COPILOT_PROVIDER_TYPE"]);
        Assert.Equal("https://gw.corp.example/v1", oaiRes.Environment["COPILOT_PROVIDER_BASE_URL"]);
        Assert.Equal("sk-copilot-1", oaiRes.Environment["COPILOT_PROVIDER_API_KEY"]);
        Assert.Equal("gpt-5.4", oaiRes.Environment["COPILOT_MODEL"]);
        Assert.Contains("COPILOT_GITHUB_TOKEN", oaiRes.UnsetEnvironment);

        var antProvider = new ModelProviderRecord
        {
            Id = "corp-ant",
            Name = "Corp Anthropic",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://gw.corp.example/anthropic",
            Models = [new ManagedModelSpec { Id = "claude-sonnet-4-5", Enabled = true }],
        };
        var antRes = _materializer.Materialize(copilot, antProvider, "sk-copilot-2");
        Assert.Equal("anthropic", antRes.Environment["COPILOT_PROVIDER_TYPE"]);
        Assert.Equal("https://gw.corp.example/anthropic", antRes.Environment["COPILOT_PROVIDER_BASE_URL"]);
        Assert.Equal("sk-copilot-2", antRes.Environment["COPILOT_PROVIDER_API_KEY"]);
    }

    [Fact]
    public void Materialize_openhands_prefixes_llm_model_and_passes_override_with_envs_flag()
    {
        var openhands = _catalog.Find("openhands")!;
        var provider = new ModelProviderRecord
        {
            Id = "oh-gw",
            Name = "OpenHands GW",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://ant.example",
            Models = [new ManagedModelSpec { Id = "claude-sonnet-4-5", Enabled = true }],
        };

        var mat = _materializer.Materialize(openhands, provider, "sk-oh", selectedModelId: "claude-sonnet-4-5");
        Assert.Equal("https://ant.example", mat.Environment["LLM_BASE_URL"]);
        Assert.Equal("sk-oh", mat.Environment["LLM_API_KEY"]);
        Assert.Equal("anthropic/claude-sonnet-4-5", mat.Environment["LLM_MODEL"]);
        Assert.Equal(["--override-with-envs"], mat.ExtraArgs);

        var compiler = new AgentCommandCompiler(new TestShellBuilder());
        var cmd = compiler.Compile(new AgentCompileRequest(
            openhands,
            new AgentProfile(),
            null,
            PermissionModes.Default,
            "/usr/local/bin/openhands",
            AccountEnvironment: mat.Environment,
            UnsetEnvironment: mat.UnsetEnvironment,
            ModelPrefix: mat.ModelPrefix,
            BackendArgs: mat.ExtraArgs));
        Assert.Contains("--override-with-envs", cmd.Arguments);
    }

    [Fact]
    public void Materialize_env_agents_cover_forge_deepagents_autohand_glm_dirac_trae()
    {
        var oai = new ModelProviderRecord
        {
            Id = "env-oai",
            Name = "Env OpenAI",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://oai.example/v1",
            Models = [new ManagedModelSpec { Id = "model-x", Enabled = true }],
        };

        var forge = _materializer.Materialize(_catalog.Find("forge")!, oai, "sk-f");
        Assert.Equal("https://oai.example/v1", forge.Environment["OPENAI_URL"]);
        Assert.Equal("sk-f", forge.Environment["OPENAI_API_KEY"]);

        var deep = _materializer.Materialize(_catalog.Find("deepagents")!, oai, "sk-d");
        Assert.Equal("https://oai.example/v1", deep.Environment["OPENAI_BASE_URL"]);
        Assert.Equal("sk-d", deep.Environment["OPENAI_API_KEY"]);

        var autohand = _materializer.Materialize(_catalog.Find("autohand")!, oai, "sk-a");
        Assert.Equal("custom", autohand.Environment["AUTOHAND_PROVIDER"]);
        Assert.Equal("https://oai.example/v1", autohand.Environment["AUTOHAND_API_URL"]);
        Assert.Equal("sk-a", autohand.Environment["AUTOHAND_API_KEY"]);

        var glm = _materializer.Materialize(_catalog.Find("glm")!, oai, "sk-g");
        Assert.Equal("https://oai.example/v1", glm.Environment["ACP_GLM_BASE_URL"]);
        Assert.Equal("sk-g", glm.Environment["Z_AI_API_KEY"]);
        Assert.Equal("model-x", glm.Environment["ACP_GLM_MODEL"]);
        Assert.True(Directory.Exists(glm.Environment["ACP_GLM_SESSION_DIR"]));

        var dirac = _materializer.Materialize(_catalog.Find("dirac")!, oai, "sk-dr");
        Assert.Equal("openai", dirac.Environment["DIRAC_PROVIDER"]);
        Assert.Equal("https://oai.example/v1", dirac.Environment["DIRAC_BASE_URL"]);
        Assert.Equal("sk-dr", dirac.Environment["DIRAC_API_KEY"]);
        Assert.Equal("model-x", dirac.Environment["DIRAC_MODEL"]);
        Assert.True(Directory.Exists(dirac.Environment["DIRAC_DIR"]));

        var trae = _materializer.Materialize(_catalog.Find("trae")!, oai, "sk-t");
        Assert.Equal("https://oai.example/v1", trae.Environment["OPENAI_BASE_URL"]);
        Assert.Equal("sk-t", trae.Environment["OPENAI_API_KEY"]);
    }

    [Fact]
    public void Materialize_overlays_generate_isolated_configs_without_writing_secrets_to_disk()
    {
        const string secret = "sk-never-write-to-disk-9999";
        var provider = new ModelProviderRecord
        {
            Id = "multi-gw",
            Name = "Multi GW",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://gw.example/v1",
            Models =
            [
                new ManagedModelSpec { Id = "custom-coder", DisplayName = "Custom Coder", Enabled = true, ContextWindow = 128000 },
            ],
        };

        // 1. Kimi Code CLI
        var kimi = _materializer.Materialize(_catalog.Find("kimi")!, provider, secret, selectedModelId: "custom-coder");
        var kimiConfig = Path.Combine(kimi.Environment["KIMI_CODE_HOME"], "config.toml");
        var kimiText = File.ReadAllText(kimiConfig);
        Assert.Contains("[providers.octopus]", kimiText);
        Assert.Contains("api_key_env = \"OCTOPUS_PROVIDER_KEY\"", kimiText);
        Assert.DoesNotContain(secret, kimiText);
        Assert.Equal(secret, kimi.Environment[ProviderMaterializer.ProviderKeyEnvName]);

        // 2. Pi & omp (PI_CODING_AGENT_DIR/models.json + octopus/ model prefix)
        foreach (var id in new[] { "pi", "omp" })
        {
            var res = _materializer.Materialize(_catalog.Find(id)!, provider, secret);
            Assert.Equal("octopus/", res.ModelPrefix);
            var modelsFile = Path.Combine(res.Environment["PI_CODING_AGENT_DIR"], "models.json");
            var text = File.ReadAllText(modelsFile);
            Assert.DoesNotContain(secret, text);
            using var doc = JsonDocument.Parse(text);
            var oct = doc.RootElement.GetProperty("providers").GetProperty("octopus");
            Assert.Equal("openai-completions", oct.GetProperty("api").GetString());
            Assert.Equal("$OCTOPUS_PROVIDER_KEY", oct.GetProperty("apiKey").GetString());
            Assert.Equal("https://gw.example/v1", oct.GetProperty("baseUrl").GetString());
        }

        // 3. Mistral Vibe
        var vibe = _materializer.Materialize(_catalog.Find("vibe")!, provider, secret);
        var vibeText = File.ReadAllText(Path.Combine(vibe.Environment["VIBE_HOME"], "config.toml"));
        Assert.Contains("backend = \"GENERIC\"", vibeText);
        Assert.Contains("api_key_env_var = \"OCTOPUS_PROVIDER_KEY\"", vibeText);
        Assert.DoesNotContain(secret, vibeText);

        // 4. Crush
        var crush = _materializer.Materialize(_catalog.Find("crush")!, provider, secret);
        var crushFile = Path.Combine(crush.Environment["XDG_CONFIG_HOME"], "crush", "crush.json");
        var crushText = File.ReadAllText(crushFile);
        Assert.DoesNotContain(secret, crushText);
        using (var doc = JsonDocument.Parse(crushText))
        {
            var oct = doc.RootElement.GetProperty("providers").GetProperty("octopus");
            Assert.Equal("openai-compat", oct.GetProperty("type").GetString());
            Assert.Equal("$OCTOPUS_PROVIDER_KEY", oct.GetProperty("api_key").GetString());
        }

        // 5. Grok CLI
        var grok = _materializer.Materialize(_catalog.Find("grok")!, provider, secret);
        var grokText = File.ReadAllText(Path.Combine(grok.Environment["GROK_HOME"], "config.toml"));
        Assert.Contains("api_backend = \"chat_completions\"", grokText);
        Assert.Contains("env_key = \"OCTOPUS_PROVIDER_KEY\"", grokText);
        Assert.DoesNotContain(secret, grokText);

        // 6. Nanocoder (in-memory JSON env only, zero disk files)
        var nano = _materializer.Materialize(_catalog.Find("nanocoder")!, provider, secret);
        Assert.Null(nano.IsolatedConfigDir);
        using (var doc = JsonDocument.Parse(nano.Environment["NANOCODER_PROVIDERS"]))
        {
            var oct = doc.RootElement.GetProperty("octopus");
            Assert.Equal("https://gw.example/v1", oct.GetProperty("apiBase").GetString());
            Assert.Equal(secret, oct.GetProperty("apiKey").GetString());
        }

        // 7. Continue CLI (--config <yaml>)
        var cont = _materializer.Materialize(_catalog.Find("continue")!, provider, secret);
        Assert.NotNull(cont.ExtraArgs);
        Assert.Equal("--config", cont.ExtraArgs![0]);
        var contText = File.ReadAllText(cont.ExtraArgs[1]);
        Assert.Contains("${{ secrets.OCTOPUS_PROVIDER_KEY }}", contText);
        Assert.DoesNotContain(secret, contText);

        // 8. VT Code (--config <toml>)
        var vt = _materializer.Materialize(_catalog.Find("vtcode")!, provider, secret);
        Assert.NotNull(vt.ExtraArgs);
        Assert.Equal("--config", vt.ExtraArgs![0]);
        var vtText = File.ReadAllText(vt.ExtraArgs[1]);
        Assert.Contains("[[custom_providers]]", vtText);
        Assert.Contains("api_format = \"openai-chat\"", vtText);
        Assert.Contains("api_key_env = \"OCTOPUS_PROVIDER_KEY\"", vtText);
        Assert.DoesNotContain(secret, vtText);
    }

    private sealed class TestAppPaths(string dir) : IAppPaths
    {
        public string DataDirectory => dir;
        public string CacheDirectory => dir;
        public string LogDirectory => dir;
    }

    private sealed class InMemorySecretStore : ISecretStore
    {
        private readonly Dictionary<(string Service, string Key), string> _map = [];
        public bool IsAvailable => true;

        public Task<string?> GetAsync(string service, string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(_map.GetValueOrDefault((service, key)));

        public Task SetAsync(string service, string key, string secret, CancellationToken cancellationToken = default)
        {
            _map[(service, key)] = secret;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string service, string key, CancellationToken cancellationToken = default)
        {
            _map.Remove((service, key));
            return Task.CompletedTask;
        }
    }
}
