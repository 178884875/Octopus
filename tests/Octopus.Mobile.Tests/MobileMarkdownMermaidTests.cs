using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Octopus.Mobile.Common;
using Octopus.Mobile.Files;
using Octopus.Remote.Tests;
using StreamMark.Avalonia.Rendering;
using StreamMark.Mermaid;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Verifies Mermaid diagram rendering across mobile Markdown surfaces: static &amp; streaming
/// <see cref="MobileMarkdownView"/>, narrow phone-width layout + fullscreen overlay, remote Markdown file preview,
/// and graceful source fallback on invalid syntax.
/// </summary>
public sealed class MobileMarkdownMermaidTests
{
    private const string FlowchartMarkdown = """
        # Flow

        ```mermaid
        flowchart TD
            A["Phone"] --> B["Host"]
        ```
        """;

    [Fact]
    public void Mobile_markdown_services_include_shared_mermaid_plugin()
    {
        var defaultServices = MobileMarkdownImagePipeline.Default.Services;
        Assert.Contains(defaultServices.Plugins, p => ReferenceEquals(p, MobileMarkdownImagePipeline.SharedMermaidPlugin));

        using var custom = new MobileMarkdownImagePipeline(workspace: null, diskCacheDirectory: null);
        Assert.Contains(custom.Services.Plugins, p => ReferenceEquals(p, MobileMarkdownImagePipeline.SharedMermaidPlugin));
        Assert.Contains(custom.Services.Plugins, p => p is MermaidPlugin);
    }

    [AvaloniaFact]
    public void Mobile_markdown_view_renders_mermaid_diagram_within_phone_width_and_opens_fullscreen()
    {
        var view = new MobileMarkdownView { Markdown = FlowchartMarkdown };
        var window = new Window { Width = MobileApp.PreviewWidth, Height = 640, Content = view };
        window.Show();
        try
        {
            Assert.True(Phone.Until(() => view.GetVisualDescendants()
                .OfType<DiagramBlockView>()
                .Any(d => d.IsShowingDiagram)));

            var diagram = view.GetVisualDescendants().OfType<DiagramBlockView>().First(d => d.IsShowingDiagram);
            Assert.True(diagram.Bounds.Width > 0 && diagram.Bounds.Width <= MobileApp.PreviewWidth);

            var overlay = diagram.OpenFullscreen();
            Assert.NotNull(overlay);
            overlay!.Close();
        }
        finally
        {
            window.Close();
            Phone.Pump();
        }
    }

    [AvaloniaFact]
    public void Mobile_markdown_view_streams_mermaid_block_and_renders_diagram_when_fence_closes()
    {
        var view = new MobileMarkdownView { IsStreaming = true };
        var window = new Window { Width = MobileApp.PreviewWidth, Height = 640, Content = view };
        window.Show();
        try
        {
            // Open fence while streaming stays code until the closing fence arrives.
            view.Markdown = "```mermaid\nsequenceDiagram\n    Alice->>Bob: Hello";
            Phone.Pump();
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<DiagramBlockView>(), d => d.IsShowingDiagram);

            // Finish streaming with closed fence -> vector diagram renders cleanly.
            view.Markdown = "```mermaid\nsequenceDiagram\n    Alice->>Bob: Hello\n    Bob-->>Alice: Hi\n```\n";
            view.IsStreaming = false;

            Assert.True(Phone.Until(() => view.GetVisualDescendants()
                .OfType<DiagramBlockView>()
                .Any(d => d.IsShowingDiagram)));
        }
        finally
        {
            window.Close();
            Phone.Pump();
        }
    }

    [AvaloniaFact]
    public async Task Mobile_file_viewer_renders_mermaid_diagram_in_remote_markdown_file_preview()
    {
        await using var relay = new FakeRelay();
        await using var computer = await Computer.StartAsync(relay);
        computer.Workspace.AddProject("App", "/repo/app");
        computer.Workspace.Files["/repo/app/docs/arch.md"] = Encoding.UTF8.GetBytes(FlowchartMarkdown);

        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        phone.Pair(computer);

        var host = phone.Remote.Workspace.Hosts.Single(h => h.Id == computer.Identity.Id);
        Assert.True(Phone.Until(() => host.Projects.Count == 1));

        phone.Shell.ShowFile(host.Projects[0], "/repo/app/docs/arch.md");
        var page = phone.Top<FileViewerPage>();
        var viewer = (FileViewerViewModel)page.DataContext!;
        Assert.True(Phone.Until(() => !viewer.IsLoading && viewer.ShowMarkdownPreview));

        var mdView = page.FindControl<MobileMarkdownView>("MarkdownPreview")!;
        Assert.True(Phone.Until(() => mdView.GetVisualDescendants()
            .OfType<DiagramBlockView>()
            .Any(d => d.IsShowingDiagram)));
    }

    [AvaloniaFact]
    public async Task Mobile_markdown_view_falls_back_gracefully_for_invalid_mermaid_syntax()
    {
        var view = new MobileMarkdownView
        {
            Markdown = "```mermaid\nthis is not valid mermaid syntax @@@\n```\n",
        };
        var window = new Window { Width = MobileApp.PreviewWidth, Height = 640, Content = view };
        window.Show();
        try
        {
            Assert.True(Phone.Until(() => view.ArcMarkdown.IsDocumentReady));
            await Task.Delay(150);
            Phone.Pump();

            var diagram = Assert.Single(view.GetVisualDescendants().OfType<DiagramBlockView>());
            Assert.False(diagram.IsShowingDiagram);
        }
        finally
        {
            window.Close();
            Phone.Pump();
        }
    }
}
