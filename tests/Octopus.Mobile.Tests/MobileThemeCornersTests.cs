using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Octopus.Mobile.Common;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Mobile;
using Xunit;
using MobileTokens = TKCode.Arc.Mobile.DesignTokens;

namespace Octopus.Mobile.Tests;

/// <summary>Verifies that mobile halves Arc component corner radii while keeping pill/circle radii intact.</summary>
public sealed class MobileThemeCornersTests
{
    [AvaloniaFact]
    public void Mobile_startup_theme_halves_arc_and_mobile_component_corners_and_preserves_them_across_theme_switches()
    {
        using var phone = new Phone();
        var host = phone.Shell;

        AssertHalvedCorners(host);

        // Verify actual rendered TKCode.Arc.Mobile controls pick up the halved radii.
        var segmented = new Segmented { ItemsSource = new[] { "A", "B" }, SelectedIndex = 0 };
        var listGroup = new ListGroup();
        var checkbox = new TKCode.Arc.Mobile.Checkbox { Content = "Check" };
        var probe = new Window
        {
            Width = 360,
            Height = 400,
            Content = new StackPanel { Children = { segmented, listGroup, checkbox } },
        };
        probe.Show();
        try
        {
            Phone.Pump();
            Assert.Equal(new CornerRadius(13), listGroup.CornerRadius);
            var segBorder = segmented.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.CornerRadius == new CornerRadius(5));
            Assert.NotNull(segBorder);
            var boxBorder = checkbox.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.CornerRadius == new CornerRadius(3));
            Assert.NotNull(boxBorder);
        }
        finally
        {
            probe.Close();
            Phone.Pump();
        }

        // Switching Light / Dark / System must keep the halved corner preset and mobile token overrides active.
        try
        {
            MobilePreferences.Current.ThemeMode = MobileThemeMode.Dark;
            Phone.Pump();
            AssertHalvedCorners(host);

            MobilePreferences.Current.ThemeMode = MobileThemeMode.Light;
            Phone.Pump();
            AssertHalvedCorners(host);
        }
        finally
        {
            MobilePreferences.Current.ThemeMode = MobileThemeMode.System;
            Phone.Pump();
        }
    }

    private static void AssertHalvedCorners(Control host)
    {
        // ArcDesign radii (defaults: Control=18, Panel=26, Surface=34, Step16=16, Pill=9999).
        Assert.Equal(new CornerRadius(9), ArcTokens.GetCornerRadius(host, ArcDesignTokenKind.RadiusControl, default));
        Assert.Equal(new CornerRadius(13), ArcTokens.GetCornerRadius(host, ArcDesignTokenKind.RadiusPanel, default));
        Assert.Equal(new CornerRadius(17), ArcTokens.GetCornerRadius(host, ArcDesignTokenKind.RadiusSurface, default));
        Assert.Equal(new CornerRadius(8), ArcTokens.GetCornerRadius(host, ArcDesignTokenKind.RadiusStep16, default));
        Assert.Equal(new CornerRadius(9999), ArcTokens.GetCornerRadius(host, ArcDesignTokenKind.RadiusPill, default));

        // TKCode.Arc.Mobile control-specific radii.
        Assert.Equal(new CornerRadius(8, 8, 0, 0), GetResourceCornerRadius(host, MobileTokens.SheetTokens.Key(MobileTokens.SheetTokenKind.PanelRadius)));
        Assert.Equal(new CornerRadius(8, 8, 0, 0), GetResourceCornerRadius(host, MobileTokens.ModalPageTokens.Key(MobileTokens.ModalPageTokenKind.SheetRadius)));
        Assert.Equal(new CornerRadius(7), GetResourceCornerRadius(host, MobileTokens.BannerNotificationTokens.Key(MobileTokens.BannerNotificationTokenKind.CardRadius)));
        Assert.Equal(new CornerRadius(9.5), GetResourceCornerRadius(host, MobileTokens.RadioCardTokens.Key(MobileTokens.RadioCardTokenKind.FocusRingRadius)));
        Assert.Equal(new CornerRadius(5), GetResourceCornerRadius(host, MobileTokens.SegmentedTokens.Key(MobileTokens.SegmentedTokenKind.TrackRadius)));
        Assert.Equal(new CornerRadius(4), GetResourceCornerRadius(host, MobileTokens.SegmentedItemTokens.Key(MobileTokens.SegmentedItemTokenKind.ItemRadius)));
        Assert.Equal(new CornerRadius(3), GetResourceCornerRadius(host, MobileTokens.CheckboxTokens.Key(MobileTokens.CheckboxTokenKind.BoxRadius)));
    }

    private static CornerRadius GetResourceCornerRadius(Control host, object key)
    {
        Assert.True(host.TryFindResource(key, host.ActualThemeVariant, out var value), $"Expected resource '{key}' to be present.");
        return Assert.IsType<CornerRadius>(value);
    }
}
