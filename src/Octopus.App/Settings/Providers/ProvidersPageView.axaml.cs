using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace Octopus.App.Settings.Providers;

public partial class ProvidersPageView : UserControl
{
    public static readonly StyledProperty<int> GalleryColumnsProperty =
        AvaloniaProperty.Register<ProvidersPageView, int>(nameof(GalleryColumns), defaultValue: 2);

    public static readonly StyledProperty<int> ProviderCardColumnsProperty =
        AvaloniaProperty.Register<ProvidersPageView, int>(nameof(ProviderCardColumns), defaultValue: 2);

    public ProvidersPageView()
    {
        InitializeComponent();
        SizeChanged += OnViewSizeChanged;
    }

    public int GalleryColumns
    {
        get => GetValue(GalleryColumnsProperty);
        private set => SetValue(GalleryColumnsProperty, value);
    }

    public int ProviderCardColumns
    {
        get => GetValue(ProviderCardColumnsProperty);
        private set => SetValue(ProviderCardColumnsProperty, value);
    }

    private void OnViewSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        if (width <= 0) return;
        ProviderCardColumns = width < 600 ? 1 : 2;
        GalleryColumns = width < 520 ? 1 : width < 820 ? 2 : 3;
    }

    private void OnTemplateCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.Source is Visual visual && visual.FindAncestorOfType<Button>(includeSelf: true) is not null)
        {
            return;
        }
        if (sender is Control { DataContext: ProviderTemplateCardViewModel card })
        {
            card.SelectCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnBlankCustomCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.Source is Visual visual && visual.FindAncestorOfType<Button>(includeSelf: true) is not null)
        {
            return;
        }
        if (DataContext is ProvidersSettingsViewModel vm)
        {
            vm.AddCustomCommand.Execute(null);
            e.Handled = true;
        }
    }
}
