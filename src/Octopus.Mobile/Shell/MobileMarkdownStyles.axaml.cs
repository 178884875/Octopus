using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace Octopus.Mobile.Shell;

/// <summary>Scoped styles (MobileMarkdownStyles.axaml) attached only to pages/controls that use them to avoid global selector overhead.</summary>
public partial class MobileMarkdownStyles : Styles
{
    public MobileMarkdownStyles() => AvaloniaXamlLoader.Load(this);
}
