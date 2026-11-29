using Avalonia.Controls;

namespace Octopus.App.Dialogs;

public sealed partial class WorktreeConvergenceView : UserControl
{
    public WorktreeConvergenceView()
    {
        InitializeComponent();
    }

    public WorktreeConvergenceView(WorktreeConvergenceViewModel model) : this()
    {
        DataContext = model;
    }
}
