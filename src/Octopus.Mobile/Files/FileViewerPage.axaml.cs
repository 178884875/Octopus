using Octopus.Mobile.Shell;
using TKCode.Arc.Mobile;

namespace Octopus.Mobile.Files;

/// <summary>Shows a single text, Markdown, or image file of the host read-only (design/ui/移动端功能扩展方案.html, ⑤).</summary>
public partial class FileViewerPage : Page, IClosablePage
{
    private readonly FileViewerViewModel _viewModel;

    public FileViewerPage(FileViewerViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        viewModel.TopLevelProvider = () => Avalonia.Controls.TopLevel.GetTopLevel(this);
        viewModel.ToastRequested += OnToastRequested;
        _ = viewModel.LoadAsync();
    }

    private void OnToastRequested(string message) => ViewerToast.Show(message);

    public void OnClosed()
    {
        _viewModel.ToastRequested -= OnToastRequested;
        _viewModel.TopLevelProvider = null;
        _viewModel.Dispose();
    }
}
