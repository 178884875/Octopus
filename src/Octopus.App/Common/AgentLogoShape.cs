using Avalonia.Media;

namespace Octopus.App.Common;

/// <summary>
/// One shape of a logo. <see cref="Fill"/> and <see cref="Stroke"/> use <see cref="FillUsesForeground"/> /
/// <see cref="StrokeUsesForeground"/> to signal "currentColor" (binds to the theme's foreground brush).
/// </summary>
internal sealed record AgentLogoShape(
    Geometry Geometry,
    IBrush? Fill,
    bool FillUsesForeground = false,
    IBrush? Stroke = null,
    bool StrokeUsesForeground = false,
    double StrokeWidth = 1.0,
    PenLineCap StrokeLineCap = PenLineCap.Flat,
    PenLineJoin StrokeLineJoin = PenLineJoin.Miter,
    double Opacity = 1.0);
