using Octopus.Mobile.Shell;
using Page = TKCode.Arc.Mobile.Page;

namespace Octopus.Mobile.Platform;

/// <summary>Remote Desktop Settings Hub reached from the Me tab.</summary>
public partial class DesktopSettingsPage : Page, IClosablePage
{
    private readonly DesktopSettingsViewModel _viewModel;

    public DesktopSettingsPage(DesktopSettingsViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        viewModel.ToastRequested += OnToastRequested;
    }

    public void OnClosed()
    {
        _viewModel.ToastRequested -= OnToastRequested;
        _viewModel.Dispose();
    }

    private void OnToastRequested(string message) => DesktopSettingsToast.Show(message);
}
