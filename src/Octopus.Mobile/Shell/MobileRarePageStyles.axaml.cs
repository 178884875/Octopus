using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace Octopus.Mobile.Shell;

/// <summary>Scoped styles (MobileRarePageStyles.axaml) attached only to pages/controls that use them to avoid global selector overhead.</summary>
public partial class MobileRarePageStyles : Styles
{
    public MobileRarePageStyles() => AvaloniaXamlLoader.Load(this);
}
