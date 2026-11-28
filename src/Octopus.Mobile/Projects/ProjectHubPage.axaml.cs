using Octopus.Mobile.Shell;
using Page = TKCode.Arc.Mobile.Page;

namespace Octopus.Mobile.Projects;

/// <summary>Unified Mobile 2.0 Project Hub page (Sessions, Files, Git Changes, Branch Workspaces &amp; Tunnels).</summary>
public partial class ProjectHubPage : Page, IClosablePage
{
    private readonly ProjectHubViewModel _viewModel;

    public ProjectHubPage(ProjectHubViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
    }

    public void OnClosed() => _viewModel.Dispose();
}
