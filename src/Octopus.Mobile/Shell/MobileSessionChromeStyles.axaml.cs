using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace Octopus.Mobile.Shell;

/// <summary>Scoped styles (MobileSessionChromeStyles.axaml) attached only to pages/controls that use them to avoid global selector overhead.</summary>
public partial class MobileSessionChromeStyles : Styles
{
    public MobileSessionChromeStyles() => AvaloniaXamlLoader.Load(this);
}
