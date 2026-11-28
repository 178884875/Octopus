using Octopus.Mobile.Shell;
using Page = TKCode.Arc.Mobile.Page;

namespace Octopus.Mobile.Platform;

/// <summary>Multi-agent Usage &amp; Quota Dashboard reached from the Me tab.</summary>
public partial class UsagePage : Page, IClosablePage
{
    private readonly UsageViewModel _viewModel;

    public UsagePage(UsageViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
    }

    public void OnClosed() => _viewModel.Dispose();
}
