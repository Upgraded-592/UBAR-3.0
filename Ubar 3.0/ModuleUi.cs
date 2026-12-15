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
        icon = UiTokens.Icon(new FontIcon { Glyph = glyph, FontFamily = new FontFamily("Segoe Fluent Icons") }, 1, dim: true);
        label = UiTokens.Text(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        host.Children.Add(icon);
        host.Children.Add(label);
        return host;
    }
}
