using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Octopus.App.Plugins;
using Octopus.Plugins.Themes;

namespace Octopus.App.Appearance;

/// <summary>
/// Renders a subtle declarative background grid or dot matrix when the active plugin theme enables
/// <see cref="Octopus.Core.Plugins.AmbientGridEffect"/>. Zero cost when disabled.
/// </summary>
public sealed class ThemeAmbientGridOverlay : Control
{
    private DrawingBrush? _cachedDotsBrush;
    private Pen? _cachedGridPen;
    private Color _cachedColor;

    public ThemeAmbientGridOverlay()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        PluginThemes.ActiveEffectsChanged += OnEffectsChanged;
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        PluginThemes.ActiveEffectsChanged -= OnEffectsChanged;
    }

    private void OnEffectsChanged(object? sender, EventArgs e)
    {
        _cachedDotsBrush = null;
        _cachedGridPen = null;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var grid = PluginThemes.CurrentEffects?.AmbientGrid;
        if (grid is null || grid.Opacity <= 0.001) return;

        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w < 8 || h < 8) return;

        var tint = Color.FromRgb(0x38, 0xBD, 0xF8);
        if (ThemeColor.TryParse(PluginThemes.CurrentAccentHex, out var acc))
        {
            tint = Color.FromRgb(acc.R, acc.G, acc.B);
        }

        var alpha = (byte)Math.Clamp((int)Math.Round(255 * grid.Opacity), 1, 80);
        var color = Color.FromArgb(alpha, tint.R, tint.G, tint.B);
        if (color != _cachedColor)
        {
            _cachedDotsBrush = null;
            _cachedGridPen = null;
            _cachedColor = color;
        }

        if (string.Equals(grid.Pattern, "dots", StringComparison.OrdinalIgnoreCase))
        {
            var dotsBrush = _cachedDotsBrush ??= CreateDotsTileBrush(color);
            context.FillRectangle(dotsBrush, new Rect(0, 0, w, h));
            return;
        }

        const double cell = 28.0;
        var pen = _cachedGridPen ??= new Pen(new SolidColorBrush(color), 1.0);
        for (var x = cell; x < w; x += cell)
        {
            context.DrawLine(pen, new Point(x, 0), new Point(x, h));
        }
        for (var y = cell; y < h; y += cell)
        {
            context.DrawLine(pen, new Point(0, y), new Point(w, y));
        }
    }

    private static DrawingBrush CreateDotsTileBrush(Color color)
    {
        const double tileSize = 24.0;
        var drawing = new GeometryDrawing
        {
            Brush = new SolidColorBrush(color),
            Geometry = new EllipseGeometry(new Rect(tileSize * 0.5 - 1.0, tileSize * 0.5 - 1.0, 2.0, 2.0)),
        };
        return new DrawingBrush(drawing)
        {
            TileMode = TileMode.Tile,
            SourceRect = new RelativeRect(0, 0, tileSize, tileSize, RelativeUnit.Absolute),
            DestinationRect = new RelativeRect(0, 0, tileSize, tileSize, RelativeUnit.Absolute),
            Stretch = Stretch.None,
        };
    }
}
