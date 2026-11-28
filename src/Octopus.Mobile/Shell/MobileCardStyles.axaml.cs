using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace Octopus.Mobile.Shell;

/// <summary>Scoped styles (MobileCardStyles.axaml) attached only to pages/controls that use them to avoid global selector overhead.</summary>
public partial class MobileCardStyles : Styles
{
    public MobileCardStyles() => AvaloniaXamlLoader.Load(this);
}
