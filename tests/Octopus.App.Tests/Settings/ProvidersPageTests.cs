using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Composition;
using Octopus.App.Settings.Providers;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Settings;

public class ProvidersPageTests
{
    private static (ProvidersSettingsViewModel Vm, ModelProviderService Service) CreateViewModel(params ModelProviderRecord[] seed)
    {
        var store = new InMemoryProviderStore();
        var secrets = new MemorySecretStore();
        var service = new ModelProviderService(store, secrets);
        foreach (var rec in seed)
        {
            service.SaveAsync(rec).GetAwaiter().GetResult();
        }

        var vm = new ProvidersSettingsViewModel(
            service,
            AppHost.Get<IAgentCatalog>(),
            new SettingsTestSupport.FakeScanner("claude", "codex", "opencode"));

        Dispatcher.UIThread.RunJobs();
        return (vm, service);
    }

    [AvaloniaFact]
    public async Task Clicking_configure_on_provider_card_opens_editor_and_renders_inline_panel()
    {
        var record = new ModelProviderRecord
        {
            Id = CoWorkProviderIds.Anthropic,
            Name = "CoWork (Anthropic)",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "http://127.0.0.1:59493",
            AuthEnvPreference = "ANTHROPIC_AUTH_TOKEN",
            Headers = new Dictionary<string, string> { ["X-Custom"] = "keep-me" },
            Enabled = true,
            IsolateConfigDir = true,
            AllowRemoteTunnel = true,
            Models =
            [
                new ManagedModelSpec { Id = "claude-opus-5-5", DisplayName = "Claude Opus 5.5", Enabled = true, Tier = ModelSlotTier.Flagship },
                new ManagedModelSpec { Id = "claude-sonnet-5-5", DisplayName = "Claude Sonnet 5.5", Enabled = true, Tier = ModelSlotTier.Balanced },
            ],
        };

        var (vm, service) = CreateViewModel(record);
        using var _ = vm;

        var view = new ProvidersPageView { DataContext = vm };
        var window = new Window { Width = 1100, Height = 760, Content = view };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.IsEditing);
            var card = Assert.Single(vm.Cards);

            // Verify the Configure button in the card visual tree is wired to ConfigureCommand and enabled.
            var configureButton = view.GetVisualDescendants()
                .OfType<Button>()
                .FirstOrDefault(b => ReferenceEquals(b.Command, card.ConfigureCommand));
            Assert.NotNull(configureButton);
            Assert.True(configureButton!.IsEnabled);

            await card.ConfigureCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.IsEditing);
            Assert.NotNull(vm.Editor);
            Assert.Equal("CoWork (Anthropic)", vm.Editor!.Name);
            Assert.Equal("http://127.0.0.1:59493", vm.Editor.BaseUrl);
            Assert.Equal(2, vm.Editor.Models.Count);
            Assert.Contains("ANTHROPIC_BASE_URL", vm.Editor.PreviewText);
            Assert.False(vm.Editor.EnableAutoModeServer);
            Assert.Contains("CLAUDE_CODE_AUTO_MODE_SERVER=\"0\"", vm.Editor.PreviewText);

            var rootPanel = Assert.IsType<Panel>(view.Content);
            var mainList = Assert.IsType<StackPanel>(rootPanel.Children[0]);
            var editorPanel = Assert.IsType<StackPanel>(rootPanel.Children[1]);
            Assert.False(mainList.IsVisible);
            Assert.True(editorPanel.IsVisible);

            // Editing & saving persists changes, including opting into Auto Mode server classifier, and preserves custom headers.
            vm.Editor.Name = "CoWork Anthropic Edited";
            vm.Editor.EnableAutoModeServer = true;
            Assert.DoesNotContain("CLAUDE_CODE_AUTO_MODE_SERVER", vm.Editor.PreviewText);
            await vm.Editor.SaveCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();

            Assert.False(vm.IsEditing);
            Assert.True(mainList.IsVisible);
            Assert.False(editorPanel.IsVisible);
            var saved = service.Find(CoWorkProviderIds.Anthropic);
            Assert.NotNull(saved);
            Assert.Equal("CoWork Anthropic Edited", saved!.Name);
            Assert.True(saved.EnableAutoModeServer);
            Assert.Equal("keep-me", saved.Headers["X-Custom"]);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void AddCustom_and_quick_preset_chips_open_editor_without_throwing()
    {
        var (vm, _) = CreateViewModel();
        using var _ = vm;

        vm.AddCustomCommand.Execute(null);
        Assert.True(vm.IsEditing);
        Assert.NotNull(vm.Editor);
        Assert.Equal("Custom Provider", vm.Editor!.Name);
        vm.Editor.CancelCommand.Execute(null);
        Assert.False(vm.IsEditing);

        Assert.NotEmpty(vm.Presets);
        vm.Presets[0].PickCommand.Execute(null);
        Assert.True(vm.IsEditing);
        Assert.NotNull(vm.Editor);
        Assert.False(string.IsNullOrWhiteSpace(vm.Editor!.Name));
    }

    [AvaloniaFact]
    public async Task SchemeB_two_step_template_gallery_wizard_filters_prefills_and_saves_with_pin()
    {
        var (vm, service) = CreateViewModel();
        using var _ = vm;

        var view = new ProvidersPageView { DataContext = vm };
        var window = new Window { Width = 1100, Height = 780, Content = view };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.ShowMainList);
            Assert.False(vm.ShowTemplateGallery);
            Assert.False(vm.ShowEditor);

            // Step 1: Enter template gallery via Add Provider button command.
            vm.StartAddWizardCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Assert.False(vm.ShowMainList);
            Assert.True(vm.ShowTemplateGallery);
            Assert.False(vm.ShowEditor);
            Assert.True(vm.FilteredTemplates.Count >= 16);

            // Filter by agent (Claude -> Anthropic-compatible templates only).
            var claudeChip = vm.AgentFilterChips.First(c => c.Id == "claude");
            claudeChip.SelectCommand.Execute(null);
            Assert.NotEmpty(vm.FilteredTemplates);
            Assert.All(vm.FilteredTemplates, t => Assert.Equal(ProviderProtocol.Anthropic, t.Preset.Protocol));

            // Search narrows down to Zhipu GLM template.
            vm.TemplateSearchQuery = "glm";
            var zhipu = Assert.Single(vm.FilteredTemplates);
            Assert.Equal("zhipu-anthropic", zhipu.Id);

            // Reset filters restores full template gallery.
            vm.ResetTemplateFiltersCommand.Execute(null);
            Assert.True(vm.FilteredTemplates.Count >= 16);

            // Select a template -> advances to Step 2 with prefilled fields and wizard controls.
            var deepseek = vm.FilteredTemplates.First(t => t.Id == "deepseek-anthropic");
            deepseek.SelectCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Assert.False(vm.ShowTemplateGallery);
            Assert.True(vm.ShowEditor);
            Assert.NotNull(vm.Editor);
            Assert.True(vm.Editor!.IsWizardMode);
            Assert.True(vm.Editor.CanChangeTemplate);
            Assert.Equal("https://api.deepseek.com/anthropic", vm.Editor.BaseUrl);
            Assert.NotEmpty(vm.Editor.CompatibleAgents);
            Assert.False(vm.Editor.IsAdvancedExpanded);

            // Effort toggle updates chip visual state.
            var firstEffort = vm.Editor.Models[0].Efforts[0];
            var wasSelected = firstEffort.IsSelected;
            firstEffort.ToggleCommand.Execute(null);
            Assert.Equal(!wasSelected, firstEffort.IsSelected);

            // Change Template returns to Step 1 Gallery.
            vm.Editor.ChangeTemplateCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.ShowTemplateGallery);
            Assert.False(vm.ShowEditor);

            // Pick Local Ollama and save with PinToLauncher enabled.
            var ollama = vm.FilteredTemplates.First(t => t.Id == "ollama-local");
            ollama.SelectCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Editor!.NoKeyRequired);
            Assert.True(vm.Editor.PinToLauncher);

            await vm.Editor.SaveCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.ShowMainList);
            var saved = Assert.Single(service.ListProviders());
            Assert.Equal("http://127.0.0.1:11434/v1", saved.BaseUrl);
            Assert.Single(service.ListPinnedPresets());
        }
        finally
        {
            window.Close();
        }
    }
}
