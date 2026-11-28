using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Bots;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Explorer.Files;
using Octopus.App.Explorer.Search;
using Octopus.App.Launcher;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests;

public sealed class SearchableSelectTests
{
    private sealed class StubProviderService(IReadOnlyList<ModelProviderRecord> providers) : IModelProviderService
    {
        public event EventHandler? Changed { add { } remove { } }
        public IReadOnlyList<ModelProviderRecord> ListProviders() => providers;
        public IReadOnlyList<ModelProviderRecord> ListCompatibleProviders(AgentDefinition definition, bool requireRemoteTunnel = false) =>
            providers.Where(p => p.Enabled && (!requireRemoteTunnel || p.AllowRemoteTunnel)).ToList();
        public ModelProviderRecord? Find(string providerId) =>
            providers.FirstOrDefault(p => string.Equals(p.Id, providerId, StringComparison.OrdinalIgnoreCase));
        public IReadOnlyList<PinnedLaunchPreset> ListPinnedPresets() => [];
        public Task<ModelProviderRecord> SaveAsync(ModelProviderRecord record, string? newApiKey = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(record);
        public Task RemoveAsync(string providerId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void SetEnabled(string providerId, bool enabled) { }
        public Task<bool> HasSecretAsync(string providerId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<string?> ReadSecretAsync(string providerId, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<ProviderTestResult> TestConnectionAsync(ModelProviderRecord record, string? overrideApiKey = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProviderTestResult(true, 10));
        public Task<IReadOnlyList<ManagedModelSpec>> FetchRemoteModelsAsync(ModelProviderRecord record, string? overrideApiKey = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ManagedModelSpec>>([]);
        public PinnedLaunchPreset PinPreset(PinnedLaunchPreset preset) => preset;
        public void UnpinPreset(string presetId) { }
    }

    [AvaloniaFact]
    public void SearchableSelect_FiltersByLabelValueProviderTagAndMultiTermQuery_AndCommitsFirstMatch()
    {
        var select = new SearchableSelect
        {
            EnableSearch = true,
            GroupByTag = true,
            ItemsSource = new SearchableSelectOption[]
            {
                new("", "Follow agent default"),
                new("openai/gpt-5.4-codex", "GPT-5.4 Codex", "OpenAI", "flagship"),
                new("anthropic/claude-sonnet-4-6", "Claude Sonnet 4.6", "Anthropic", "balanced"),
                new("deepseek/deepseek-v4-pro", "DeepSeek V4 Pro", "DeepSeek", "reasoning"),
            },
            SelectedValue = "",
        };

        // Filter by label substring
        select.SearchQuery = "sonnet";
        var selectable = select.FilteredRows.Where(r => r.IsSelectable).ToList();
        Assert.Single(selectable);
        Assert.Equal("anthropic/claude-sonnet-4-6", selectable[0].Value);

        // Filter by provider tag
        select.SearchQuery = "deepseek";
        selectable = select.FilteredRows.Where(r => r.IsSelectable).ToList();
        Assert.Single(selectable);
        Assert.Equal("deepseek/deepseek-v4-pro", selectable[0].Value);

        // Filter by raw value / multi-term across provider + subtitle
        select.SearchQuery = "openai flagship";
        selectable = select.FilteredRows.Where(r => r.IsSelectable).ToList();
        Assert.Single(selectable);
        Assert.Equal("openai/gpt-5.4-codex", selectable[0].Value);

        // Enter / CommitFirstMatch selects the match and closes the popup
        select.IsOpen = true;
        select.SearchQuery = "gpt-5.4";
        Assert.True(select.CommitFirstMatch());
        Assert.Equal("openai/gpt-5.4-codex", select.SelectedValue);
        Assert.Equal("GPT-5.4 Codex", select.SelectedLabel);
        Assert.False(select.IsOpen);
    }

    [AvaloniaFact]
    public void SearchableSelect_DefaultSortsByProviderTag_AndFiltersViaClickableTagChips()
    {
        var options = new SelectOption[]
        {
            new("", "Follow agent default"),
            new("openai/gpt-5", "GPT-5") { Group = "OpenAI" },
            new("deepseek/deepseek-r1", "DeepSeek R1") { Group = "DeepSeek" },
            new("anthropic/claude-opus-4-6", "Claude Opus 4.6") { Group = "Anthropic" },
            new("openai/gpt-5-mini", "GPT-5 Mini") { Group = "OpenAI" },
            new("anthropic/claude-sonnet-4-6", "Claude Sonnet 4.6") { Group = "Anthropic" },
        };

        var select = new SearchableSelect
        {
            GroupByTag = true,
            ItemsSource = options,
            SelectedValue = "",
        };

        // Empty default stays pinned at top, followed by providers sorted alphabetically: Anthropic -> DeepSeek -> OpenAI
        var orderedValues = select.FilteredRows
            .Where(r => r.IsSelectable)
            .Select(r => r.Value)
            .ToArray();
        Assert.Equal(
            [
                "",
                "anthropic/claude-opus-4-6",
                "anthropic/claude-sonnet-4-6",
                "deepseek/deepseek-r1",
                "openai/gpt-5",
                "openai/gpt-5-mini",
            ],
            orderedValues);

        // Group headers are emitted for each provider when unfiltered
        var headerLabels = select.FilteredRows
            .Where(r => r.IsGroupHeader)
            .Select(r => r.Label)
            .ToArray();
        Assert.Equal(["Anthropic", "DeepSeek", "OpenAI"], headerLabels);

        // Clickable provider tag filter chips: All + Anthropic + DeepSeek + OpenAI
        Assert.True(select.ShowTagChips);
        Assert.Equal(4, select.TagChips.Count);
        Assert.Null(select.TagChips[0].Tag);
        Assert.True(select.TagChips[0].IsSelected);

        var openAiChip = select.TagChips.Single(c => c.Tag == "OpenAI");
        Assert.Equal(2, openAiChip.Count);
        openAiChip.PickCommand.Execute(null);

        Assert.Equal("OpenAI", select.ActiveTagFilter);
        Assert.True(openAiChip.IsSelected);
        Assert.Equal(
            ["openai/gpt-5", "openai/gpt-5-mini"],
            select.FilteredRows.Where(r => r.IsSelectable).Select(r => r.Value).ToArray());

        // Clicking the active tag chip again toggles back to All
        openAiChip.PickCommand.Execute(null);
        Assert.Null(select.ActiveTagFilter);
        Assert.Equal(6, select.FilteredRows.Count(r => r.IsSelectable));
    }

    [AvaloniaFact]
    public void SearchableSelect_InfersProviderTagsForModels_AndLeavesNonModelChoicesUntagged()
    {
        Assert.Equal("OpenAI", SearchableSelect.InferProviderTag("openai/gpt-5", "GPT-5"));
        Assert.Equal("Anthropic", SearchableSelect.InferProviderTag("anthropic/claude-sonnet-4", "Claude Sonnet 4"));
        Assert.Equal("4sapi", SearchableSelect.InferProviderTag("gemini-4-argon", "Gemini 4 Argon · 4sapi"));
        Assert.Equal("DeepSeek", SearchableSelect.InferProviderTag("deepseek-v4-pro", "DeepSeek-V4-Pro · DeepSeek"));
        Assert.Equal("Ollama", SearchableSelect.InferProviderTag("ollama:qwen2.5-coder", "Qwen 2.5 Coder"));
        Assert.Equal("Google", SearchableSelect.InferProviderTag("gemini-3.8-flash-high", "Gemini 3.8 Flash (High)"));

        // Non-model settings choices (permission / effort) remain untagged so GroupByTag stays unobtrusive
        Assert.Null(SearchableSelect.InferProviderTag("", "Agent default"));
        Assert.Null(SearchableSelect.InferProviderTag("\u0001custom", "Custom…"));
        Assert.Null(SearchableSelect.InferProviderTag("default", "Default"));
        Assert.Null(SearchableSelect.InferProviderTag("acceptEdits", "Accept edits"));
        Assert.Null(SearchableSelect.InferProviderTag("high", "High"));
        Assert.Null(SearchableSelect.InferProviderTag("full", "Full access"));

        // Non-model ChoiceField options preserve original order with no tag chips
        var permissionSelect = new SearchableSelect
        {
            GroupByTag = true,
            ItemsSource = new SelectOption[]
            {
                new("", "Same as all"),
                new("default", "Default"),
                new("plan", "Plan"),
                new("full", "Full"),
            },
        };
        Assert.False(permissionSelect.ShowTagChips);
        Assert.Equal(
            ["", "default", "plan", "full"],
            permissionSelect.FilteredRows.Where(r => r.IsSelectable).Select(r => r.Value).ToArray());
    }

    [AvaloniaFact]
    public void SearchableSelect_ComputesAdaptivePopupWidth_WithoutNarrowTriggerClipping()
    {
        // Formula verification (#49): narrow trigger never clamps popup below minWidth (240); wide trigger expands up to maxWidth (520)
        Assert.Equal(240, SearchableSelect.ComputeAdaptivePopupMinWidth(triggerWidth: 120));
        Assert.Equal(240, SearchableSelect.ComputeAdaptivePopupMinWidth(triggerWidth: 156));
        Assert.Equal(360, SearchableSelect.ComputeAdaptivePopupMinWidth(triggerWidth: 360));
        Assert.Equal(520, SearchableSelect.ComputeAdaptivePopupMinWidth(triggerWidth: 680));

        // Rendered inside a narrow 120px trigger container: popup still expands to at least 240px
        var narrowSelect = new SearchableSelect
        {
            ItemsSource = new SearchableSelectOption[]
            {
                new("anthropic/claude-sonnet-4-5-20250929-extended-context", "anthropic/claude-sonnet-4-5-20250929-extended-context", "Anthropic"),
            },
            SelectedValue = "anthropic/claude-sonnet-4-5-20250929-extended-context",
        };
        var narrowHost = new Border { Width = 120, Child = narrowSelect };
        var narrowWindow = new Window { Width = 400, Height = 300, Content = narrowHost };
        narrowWindow.Show();
        try
        {
            narrowWindow.UpdateLayout();
            Assert.True(narrowSelect.Bounds.Width <= 120.5);
            Assert.True(narrowSelect.ComputedPopupMinWidth >= 240);
            Assert.True(narrowSelect.PopupMaxWidth >= 520);
        }
        finally
        {
            narrowWindow.Close();
        }

        // Rendered inside a wide 380px container: popup min-width adapts up to match trigger width
        var wideSelect = new SearchableSelect
        {
            ItemsSource = new SearchableSelectOption[] { new("a", "Alpha") },
            SelectedValue = "a",
        };
        var wideHost = new Border { Width = 380, Child = wideSelect };
        var wideWindow = new Window { Width = 500, Height = 300, Content = wideHost };
        wideWindow.Show();
        try
        {
            wideWindow.UpdateLayout();
            Assert.True(wideSelect.Bounds.Width >= 379);
            Assert.True(wideSelect.ComputedPopupMinWidth >= 379);
        }
        finally
        {
            wideWindow.Close();
        }
    }

    [AvaloniaFact, FreshApp]
    public void BotRightPanel_ModelOptionsIncludeProviderTags_DefaultSortByProvider_PreserveSelection_AndWidenCleanly()
    {
        var bots = AppHost.Get<IBotService>();
        var dialogs = AppHost.Get<IDialogService>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var opener = AppHost.Get<IFileOpener>();
        var files = AppHost.Get<FileTreeViewModel>();
        var search = AppHost.Get<FileSearchViewModel>();
        var scanner = AppHost.Get<IAgentScanner>();
        var settings = AppHost.Get<ISettingsStore>();

        var providers = new StubProviderService(
        [
            new ModelProviderRecord
            {
                Id = "prov-z",
                Name = "ZetaRelay",
                Protocol = ProviderProtocol.Anthropic,
                Enabled = true,
                Models = [new ManagedModelSpec { Id = "zeta-claude-4-6-ultra-long-model-identifier", DisplayName = "Zeta Claude 4.6 Ultra", Enabled = true }],
            },
            new ModelProviderRecord
            {
                Id = "prov-a",
                Name = "AcmeGateway",
                Protocol = ProviderProtocol.Anthropic,
                Enabled = true,
                Models = [new ManagedModelSpec { Id = "acme-sonnet-4-6", DisplayName = "Acme Sonnet 4.6", Enabled = true }],
            },
        ]);

        var bot = bots.CreateBot(new NewBotRequest("模型优化测试", "claude", "#5b5bd6", "blank", null));

        using var right = new BotRightPanelViewModel(
            bots, dialogs, catalog, opener, files, search,
            scanner: scanner, settings: settings, providers: providers);

        right.OpenSettingsCommand.Execute(null);
        Assert.True(right.HasModelOptions);
        Assert.Equal("", right.ModelOptions[0].Value);

        // Provider tags are populated and default-sorted alphabetically (AcmeGateway -> Anthropic -> ZetaRelay)
        var nonDefaultGroups = right.ModelOptions.Skip(1).Select(o => o.Group).ToList();
        Assert.All(nonDefaultGroups, g => Assert.False(string.IsNullOrWhiteSpace(g)));
        var acmeIdx = right.ModelOptions.ToList().FindIndex(o => Equals(o.Value, "acme-sonnet-4-6"));
        var anthropicIdx = right.ModelOptions.ToList().FindIndex(o => string.Equals(o.Group, "Anthropic", StringComparison.OrdinalIgnoreCase));
        var zetaIdx = right.ModelOptions.ToList().FindIndex(o => Equals(o.Value, "zeta-claude-4-6-ultra-long-model-identifier"));
        Assert.True(acmeIdx > 0 && anthropicIdx > acmeIdx && zetaIdx > anthropicIdx,
            $"Expected AcmeGateway ({acmeIdx}) < Anthropic ({anthropicIdx}) < ZetaRelay ({zetaIdx})");

        // Selecting a provider model persists cleanly to bot.Model
        right.SelectedModelId = "zeta-claude-4-6-ultra-long-model-identifier";
        Assert.Equal("zeta-claude-4-6-ultra-long-model-identifier", bots.Bots.Single(b => b.Id == bot.Id).Model);

        // Render BotRightPanelView at wide width (520px): BotModelSelect stretches beyond the old cramped 156px cap (#46)
        var view = new BotRightPanelView { DataContext = right };
        var window = new Window { Width = 520, Height = 720, Content = view };
        window.Show();
        try
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            var modelSelect = Assert.IsType<SearchableSelect>(view.FindControl<SearchableSelect>("BotModelSelect"));
            Assert.True(double.IsPositiveInfinity(modelSelect.MaxWidth));
            Assert.True(modelSelect.Bounds.Width > 200, $"Expected BotModelSelect to expand with wide panel, got {modelSelect.Bounds.Width}");
            Assert.True(modelSelect.ShowTagChips);
            Assert.Equal("Zeta Claude 4.6 Ultra", modelSelect.SelectedLabel);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void AgentLaunchViewModel_GroupsModelsByProviderTag_FiltersByTagChip_AndRendersPanel()
    {
        var catalog = AppHost.Get<IAgentCatalog>();
        using var vm = new AgentLaunchViewModel(
            catalog.Find("agy")!,
            new AgentProfile(),
            PermissionModes.Default,
            AppHost.Get<IAgentCommandCompiler>(),
            AppHost.Get<IModelDiscovery>(),
            executable: null,
            launch: _ => { });

        // agy ships Gemini (Google), Claude (Anthropic), and GPT-OSS (OpenAI) -> multiple provider tag chips appear (#48)
        Assert.True(vm.HasModelProviderTags);
        Assert.Contains(vm.ModelProviderTags, c => c.Tag == "Google");
        Assert.Contains(vm.ModelProviderTags, c => c.Tag == "Anthropic");
        Assert.Contains(vm.ModelProviderTags, c => c.Tag == "OpenAI");

        // Clicking Anthropic chip filters the model list strictly to Anthropic models (keeping AgentDefault at index 0)
        var anthropicChip = vm.ModelProviderTags.Single(c => c.Tag == "Anthropic");
        anthropicChip.PickCommand.Execute(null);
        Assert.Equal("Anthropic", vm.SelectedModelTag);
        Assert.Null(vm.Models[0].Id);
        Assert.All(vm.Models.Skip(1), m => Assert.StartsWith("claude-", m.Id, StringComparison.OrdinalIgnoreCase));

        // Clicking again clears the tag filter
        anthropicChip.PickCommand.Execute(null);
        Assert.Null(vm.SelectedModelTag);
        Assert.Contains(vm.Models, m => m.Id is not null && m.Id.StartsWith("gemini-"));

        // Searching by provider name works too
        vm.ModelQuery = "anthropic";
        Assert.All(vm.Models.Skip(1).Where(m => !m.IsCustom), m => Assert.StartsWith("claude-", m.Id, StringComparison.OrdinalIgnoreCase));
        vm.ModelQuery = "";

        // Panel renders cleanly in a headless window
        var panel = new AgentLaunchPanel { DataContext = vm };
        var window = new Window { Width = 340, Height = 560, Content = panel };
        window.Show();
        try
        {
            window.UpdateLayout();
            Assert.True(vm.HasModelProviderTags);
        }
        finally
        {
            window.Close();
        }
    }
}
