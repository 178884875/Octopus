using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Octopus.Agents;
using Octopus.App.Common;
using Octopus.Platform;
using Xunit;

namespace Octopus.App.Tests;

public class AgentIconTests
{
    private sealed class EmptyPaths : IAppPaths
    {
        public string DataDirectory => System.IO.Path.Combine(System.IO.Path.GetTempPath(), "octopus-agent-icon-tests-unused");
        public string CacheDirectory => DataDirectory;
    }

    [AvaloniaTheory]
    [InlineData("agy")]
    [InlineData("gemini")]
    [InlineData("claude")]
    [InlineData("devin")]
    [InlineData("codebuddy")]
    [InlineData("comate")]
    [InlineData("crush")]
    [InlineData("dirac")]
    [InlineData("omp")]
    public void An_agent_with_a_logo_file_shows_the_logo_not_the_letter_tile(string id)
    {
        var icon = new AgentIcon { AgentId = id, AgentName = id };

        Assert.IsType<Viewbox>(icon.Child);
        Assert.Null(icon.Background);
    }

    [AvaloniaFact]
    public void Every_built_in_agent_has_a_valid_brand_logo()
    {
        var catalog = new AgentCatalog(new EmptyPaths());
        Assert.NotEmpty(catalog.Definitions);

        foreach (var def in catalog.Definitions)
        {
            var icon = new AgentIcon { AgentId = def.Id, AgentName = def.Name };
            var viewbox = Assert.IsType<Viewbox>(icon.Child);
            var canvas = Assert.IsType<Canvas>(viewbox.Child);
            Assert.True(canvas.Children.Count > 0, $"Expected at least one path in logo for '{def.Id}'.");
            Assert.Null(icon.Background);
        }
    }

    [AvaloniaFact]
    public void Logos_with_gradients_and_strokes_apply_brushes_and_pens()
    {
        var gradIcon = new AgentIcon { AgentId = "codebuddy", AgentName = "CodeBuddy" };
        var gradCanvas = Assert.IsType<Canvas>(Assert.IsType<Viewbox>(gradIcon.Child).Child);
        Assert.Contains(gradCanvas.Children.OfType<Avalonia.Controls.Shapes.Path>(), p => p.Fill is LinearGradientBrush);

        var strokeIcon = new AgentIcon { AgentId = "agoragentic", AgentName = "Agoragentic" };
        var strokeCanvas = Assert.IsType<Canvas>(Assert.IsType<Viewbox>(strokeIcon.Child).Child);
        Assert.Contains(strokeCanvas.Children.OfType<Avalonia.Controls.Shapes.Path>(), p => p.StrokeThickness > 0);
    }

    [AvaloniaFact]
    public void An_agent_without_a_logo_file_falls_back_to_the_letter_tile()
    {
        var icon = new AgentIcon { AgentId = "no-such-agent", AgentName = "Nope" };

        Assert.IsType<TextBlock>(icon.Child);
        Assert.NotNull(icon.Background);
    }
}
