using Octopus.Mobile.Shell;
using Page = TKCode.Arc.Mobile.Page;

namespace Octopus.Mobile.Platform;

/// <summary>SSH Port-Forwarding Tunnels &amp; SSH Hosts page reached from the Me tab or Project Hub.</summary>
public partial class TunnelsPage : Page, IClosablePage
{
    private readonly TunnelsViewModel _viewModel;

    public TunnelsPage(TunnelsViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
    }

    public void OnClosed() => _viewModel.Dispose();
}
