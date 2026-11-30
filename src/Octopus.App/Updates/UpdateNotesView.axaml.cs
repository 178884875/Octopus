using Avalonia.Controls;
using Octopus.App.AgentGui;
using Octopus.App.Services;

namespace Octopus.App.Updates;

/// <summary>The body of the "what's new" dialog: the release notes, as Markdown.</summary>
public partial class UpdateNotesView : UserControl
{
    public UpdateNotesView() : this("")
    {
    }

    public UpdateNotesView(string markdown)
    {
        InitializeComponent();
        Notes.Services = MarkdownImageCacheService.TryCurrent?.DefaultServices ?? AgentMarkdownLinks.DefaultServices;
        Notes.Text = markdown;
    }
}
