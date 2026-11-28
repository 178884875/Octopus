using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace Octopus.Mobile.Shell;

/// <summary>Scoped styles (MobileFileStyles.axaml) attached only to pages/controls that use them to avoid global selector overhead.</summary>
public partial class MobileFileStyles : Styles
{
    public MobileFileStyles() => AvaloniaXamlLoader.Load(this);
}
