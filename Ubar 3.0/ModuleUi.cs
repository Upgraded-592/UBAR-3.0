using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Ubar3;

/// <summary>Icon + text layout used by the simple readout modules (matches RamModule's look).</summary>
internal static class ModuleUi
{
    public static StackPanel IconText(string glyph, string text, string tooltip, out FontIcon icon, out TextBlock label)
    {
        var host = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), // hit-testable gaps for Tapped/wheel
        };
        ToolTipService.SetToolTip(host, tooltip);
        icon = new FontIcon { Glyph = glyph, FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = 13, Opacity = 0.8 };
        label = new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        host.Children.Add(icon);
        host.Children.Add(label);
        return host;
    }
}
