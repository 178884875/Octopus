using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Platform;

namespace Octopus.App.Common;

/// <summary>
/// Loads the agent logos from the <c>Assets/AgentLogos/&lt;id&gt;.json</c> resources, once per id. A missing or broken
/// logo is null (the icon then falls back to its letter tile), never an exception.
/// </summary>
internal sealed partial class AgentLogoStore
{
    public static AgentLogoStore Instance { get; } = new();

    private readonly Dictionary<string, AgentLogo?> _cache = new(StringComparer.Ordinal);

    public AgentLogo? Get(string? id)
    {
        if (string.IsNullOrEmpty(id) || !IsSafeKey(id))
        {
            return null;
        }

        lock (_cache)
        {
            if (!_cache.TryGetValue(id, out var logo))
            {
                logo = Load(id);
                _cache[id] = logo;
            }

            return logo;
        }
    }

    private static bool IsSafeKey(string id)
    {
        foreach (var c in id)
        {
            if (!(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static AgentLogo? Load(string id)
    {
        try
        {
            var uri = new Uri($"avares://Octopus/Assets/AgentLogos/{id}.json");
            if (!AssetLoader.Exists(uri))
            {
                return null;
            }

            using var stream = AssetLoader.Open(uri);
            var raw = JsonSerializer.Deserialize(stream, LogoJsonContext.Default.RawLogo);
            return raw is null ? null : Convert(raw);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static AgentLogo? Convert(RawLogo raw)
    {
        if (raw.ViewBox is not { Length: 4 } vb || vb[2] <= 0 || vb[3] <= 0 || raw.Paths is not { Count: > 0 })
        {
            return null;
        }

        var shapes = new List<AgentLogoShape>(raw.Paths.Count);
        foreach (var p in raw.Paths)
        {
            if (string.IsNullOrWhiteSpace(p.D))
            {
                continue;
            }

            // Avalonia's path mini-language carries the fill rule as a prefix: F0 = even-odd, F1 = non-zero.
            var rule = string.Equals(p.FillRule, "evenodd", StringComparison.OrdinalIgnoreCase) ? "F0 " : "F1 ";
            var geometry = StreamGeometry.Parse(rule + p.D);

            IBrush? fill = null;
            var fillUsesForeground = false;
            if (p.Gradient is not null)
            {
                fill = BuildGradientBrush(p.Gradient);
            }
            else if (string.Equals(p.Fill, "currentColor", StringComparison.OrdinalIgnoreCase))
            {
                fillUsesForeground = true;
            }
            else if (!string.IsNullOrWhiteSpace(p.Fill) &&
                     !string.Equals(p.Fill, "none", StringComparison.OrdinalIgnoreCase))
            {
                if (!Color.TryParse(p.Fill, out var fillColor))
                {
                    continue;
                }

                fill = new ImmutableSolidColorBrush(fillColor);
            }

            IBrush? stroke = null;
            var strokeUsesForeground = false;
            if (string.Equals(p.Stroke, "currentColor", StringComparison.OrdinalIgnoreCase))
            {
                strokeUsesForeground = true;
            }
            else if (!string.IsNullOrWhiteSpace(p.Stroke) &&
                     !string.Equals(p.Stroke, "none", StringComparison.OrdinalIgnoreCase) &&
                     Color.TryParse(p.Stroke, out var strokeColor))
            {
                stroke = new ImmutableSolidColorBrush(strokeColor);
            }

            if (fill is null && !fillUsesForeground && stroke is null && !strokeUsesForeground)
            {
                continue;
            }

            var strokeWidth = p.StrokeWidth is > 0 ? p.StrokeWidth.Value : 1.0;
            var lineCap = ParseLineCap(p.StrokeLineCap);
            var lineJoin = ParseLineJoin(p.StrokeLineJoin);
            var opacity = p.Opacity is >= 0 and <= 1 ? p.Opacity.Value : 1.0;

            shapes.Add(new AgentLogoShape(
                geometry,
                fill,
                fillUsesForeground,
                stroke,
                strokeUsesForeground,
                strokeWidth,
                lineCap,
                lineJoin,
                opacity));
        }

        return shapes.Count == 0 ? null : new AgentLogo(new Rect(vb[0], vb[1], vb[2], vb[3]), shapes);
    }

    private static IBrush? BuildGradientBrush(RawGradient grad)
    {
        if (grad.Points is not { Length: >= 4 } pts || grad.Stops is not { Count: > 0 })
        {
            return null;
        }

        var stops = new GradientStops();
        foreach (var stop in grad.Stops)
        {
            if (stop.Color is null || !Color.TryParse(stop.Color, out var col))
            {
                continue;
            }

            if (stop.Opacity is >= 0 and < 1)
            {
                col = Color.FromArgb((byte)Math.Round(col.A * stop.Opacity.Value), col.R, col.G, col.B);
            }

            stops.Add(new GradientStop(col, Math.Clamp(stop.Offset, 0.0, 1.0)));
        }

        if (stops.Count == 0)
        {
            return null;
        }

        var unit = grad.UserSpace ? RelativeUnit.Absolute : RelativeUnit.Relative;
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(pts[0], pts[1], unit),
            EndPoint = new RelativePoint(pts[2], pts[3], unit),
            GradientStops = stops,
        };
    }

    private static PenLineCap ParseLineCap(string? raw) => raw?.ToLowerInvariant() switch
    {
        "round" => PenLineCap.Round,
        "square" => PenLineCap.Square,
        _ => PenLineCap.Flat,
    };

    private static PenLineJoin ParseLineJoin(string? raw) => raw?.ToLowerInvariant() switch
    {
        "round" => PenLineJoin.Round,
        "bevel" => PenLineJoin.Bevel,
        _ => PenLineJoin.Miter,
    };

    internal sealed class RawLogo
    {
        [JsonPropertyName("viewBox")] public double[]? ViewBox { get; set; }
        [JsonPropertyName("paths")] public List<RawPath>? Paths { get; set; }
    }

    internal sealed class RawPath
    {
        [JsonPropertyName("d")] public string? D { get; set; }
        [JsonPropertyName("fill")] public string? Fill { get; set; }
        [JsonPropertyName("fillRule")] public string? FillRule { get; set; }
        [JsonPropertyName("gradient")] public RawGradient? Gradient { get; set; }
        [JsonPropertyName("stroke")] public string? Stroke { get; set; }
        [JsonPropertyName("strokeWidth")] public double? StrokeWidth { get; set; }
        [JsonPropertyName("strokeLineCap")] public string? StrokeLineCap { get; set; }
        [JsonPropertyName("strokeLineJoin")] public string? StrokeLineJoin { get; set; }
        [JsonPropertyName("opacity")] public double? Opacity { get; set; }
    }

    internal sealed class RawGradient
    {
        [JsonPropertyName("userSpace")] public bool UserSpace { get; set; }
        [JsonPropertyName("points")] public double[]? Points { get; set; }
        [JsonPropertyName("stops")] public List<RawGradientStop>? Stops { get; set; }
    }

    internal sealed class RawGradientStop
    {
        [JsonPropertyName("offset")] public double Offset { get; set; }
        [JsonPropertyName("color")] public string? Color { get; set; }
        [JsonPropertyName("opacity")] public double? Opacity { get; set; }
    }

    [JsonSerializable(typeof(RawLogo))]
    internal sealed partial class LogoJsonContext : JsonSerializerContext;
}
