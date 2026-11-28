using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace Octopus.Mobile.Shell;

/// <summary>Scoped styles (MobileHostsExtrasStyles.axaml) attached only to pages/controls that use them to avoid global selector overhead.</summary>
public partial class MobileHostsExtrasStyles : Styles
{
    public MobileHostsExtrasStyles() => AvaloniaXamlLoader.Load(this);
}
