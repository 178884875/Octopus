using Octopus.Mobile.Shell;
using TKCode.Arc.Mobile;

namespace Octopus.Mobile.Settings;

/// <summary>Focused mobile Preferences page reached from the "Me" tab.</summary>
public partial class SettingsPage : Page, IClosablePage
{
    private readonly SettingsViewModel _viewModel;

    public SettingsPage(SettingsViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        _viewModel.ToastRequested += OnToastRequested;
    }

    private void OnToastRequested(string message) => SettingsToast.Show(message);

    public void OnClosed()
    {
        _viewModel.ToastRequested -= OnToastRequested;
        _viewModel.Dispose();
    }
}
