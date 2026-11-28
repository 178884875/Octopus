using Octopus.Mobile.Shell;
using TKCode.Arc.Mobile;

namespace Octopus.Mobile.Files;

/// <summary>Browses the files and folders of a project's folder on the host (design/ui/移动端功能扩展方案.html, ⑤).</summary>
public partial class FilesPage : Page, IClosablePage
{
    private readonly FilesViewModel _viewModel;

    public FilesPage(FilesViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        viewModel.TopLevelProvider = () => Avalonia.Controls.TopLevel.GetTopLevel(this);
        viewModel.ToastRequested += OnToastRequested;
        _ = viewModel.LoadAsync();
    }

    private void OnToastRequested(string message) => FilesToast.Show(message);

    public void OnClosed()
    {
        _viewModel.ToastRequested -= OnToastRequested;
        _viewModel.TopLevelProvider = null;
        _viewModel.Dispose();
    }
}
