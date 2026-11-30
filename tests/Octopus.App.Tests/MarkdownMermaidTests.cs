using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Octopus.App.AgentGui;
using Octopus.App.Bots.Groups;
using Octopus.App.Services;
using Octopus.App.Tests.Files;
using Octopus.App.Updates;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Storage;
using StreamMark.Avalonia.Extensions;
using StreamMark.Avalonia.Rendering;
using StreamMark.Mermaid;
using Xunit;

namespace Octopus.App.Tests;

public sealed class MarkdownMermaidTests
{
    private const string FlowchartMarkdown = """
        # Architecture

        ```mermaid
        flowchart LR
            A["Client"] --> B["Host"]
        ```
        """;

    [Fact]
    public void Desktop_markdown_services_share_mermaid_plugin_and_preserve_safe_link_policy()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-mermaid-services-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var cache = new MarkdownImageCacheService(new StubPaths(tempDir), new InMemorySettingsStore());

            var expected = AgentMarkdownLinks.SharedMermaidPlugin;
            Assert.Contains(AgentMarkdownLinks.Services.Plugins, p => ReferenceEquals(p, expected));
            Assert.Contains(AgentMarkdownLinks.DefaultServices.Plugins, p => ReferenceEquals(p, expected));
            Assert.Contains(cache.AgentServices.Plugins, p => ReferenceEquals(p, expected));
            Assert.Contains(cache.PreviewServices.Plugins, p => ReferenceEquals(p, expected));
            Assert.Contains(cache.DefaultServices.Plugins, p => ReferenceEquals(p, expected));

            // Views without a tab-open LinkClicked handler must not allow local file: execution.
            Assert.Equal(LinkDecision.Block, AgentMarkdownLinks.DefaultServices.Links.Evaluate("file:///tmp/run.sh"));
            Assert.Equal(LinkDecision.Block, cache.DefaultServices.Links.Evaluate("file:///tmp/run.sh"));
            Assert.Equal(LinkDecision.Allow, AgentMarkdownLinks.Services.Links.Evaluate("file:///tmp/notes.md"));
            Assert.Equal(LinkDecision.Allow, cache.AgentServices.Links.Evaluate("file:///tmp/notes.md"));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Agent_timeline_renders_mermaid_diagram_during_streaming_and_after_seal()
    {
        var block = new MarkdownBlockViewModel("```mermaid\nflowchart LR\n");
        var timeline = new AgentTimelineView
        {
            ItemsSource = new object[] { block },
        };
        var window = new Window { Width = 800, Height = 600, Content = timeline };
        window.Show();
        try
        {
            Frames.Pump();
            // Open fence stays code until closed.
            Assert.DoesNotContain(timeline.GetVisualDescendants().OfType<DiagramBlockView>(), d => d.IsShowingDiagram);

            // Closing the mermaid fence triggers vector diagram rendering live while streaming.
            block.Append("    A[\"Start\"] --> B[\"Done\"]\n```\n");
            await FileTabHarness.WaitUntil(() => timeline.GetVisualDescendants()
                .OfType<DiagramBlockView>()
                .Any(d => d.IsShowingDiagram));

            // Sealing switches BoundMarkdown to static text and keeps the Mermaid diagram rendered cleanly.
            block.Seal();
            await FileTabHarness.WaitUntil(() => timeline.GetVisualDescendants()
                .OfType<DiagramBlockView>()
                .Any(d => d.IsShowingDiagram));
        }
        finally
        {
            block.Dispose();
            window.Close();
            Frames.Pump();
        }
    }

    [AvaloniaFact]
    public async Task Update_notes_and_bot_group_views_enable_mermaid_diagrams()
    {
        var notesView = new UpdateNotesView(FlowchartMarkdown);
        var window = new Window { Width = 600, Height = 500, Content = notesView };
        window.Show();
        try
        {
            await FileTabHarness.WaitUntil(() => notesView.GetVisualDescendants()
                .OfType<DiagramBlockView>()
                .Any(d => d.IsShowingDiagram));
        }
        finally
        {
            window.Close();
            Frames.Pump();
        }

        var botGroupView = new BotGroupRoomView();
        var services = MarkdownServices.GetServices(botGroupView);
        Assert.NotNull(services);
        Assert.Contains(services!.Plugins, p => p is MermaidPlugin);
    }

    private sealed class StubPaths(string root) : IAppPaths
    {
        public string ConfigDirectory => Path.Combine(root, "config");
        public string DataDirectory => Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");
        public string LogDirectory => Path.Combine(root, "logs");
        public string DefaultWorkspacesDirectory => Path.Combine(root, "workspaces");
        public string SettingsFile => Path.Combine(ConfigDirectory, "settings.json");
        public string ProjectsFile => Path.Combine(DataDirectory, "projects.json");
        public string SessionStateFile => Path.Combine(DataDirectory, "sessions.json");
    }

    private sealed class InMemorySettingsStore : ISettingsStore
    {
        public AppSettingsModel Current { get; } = new();
        public event EventHandler? Changed;
        public void Load() { }
        public void Flush() { }
        public void Update(Action<AppSettingsModel> mutate)
        {
            mutate(Current);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
