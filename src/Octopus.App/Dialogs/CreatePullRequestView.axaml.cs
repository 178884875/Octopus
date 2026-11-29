using Avalonia.Controls;

namespace Octopus.App.Dialogs;

public sealed partial class CreatePullRequestView : UserControl
{
    public CreatePullRequestView()
    {
        InitializeComponent();
    }

    public CreatePullRequestView(CreatePullRequestViewModel model) : this()
    {
        DataContext = model;
    }
}
