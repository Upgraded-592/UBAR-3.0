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

    private static readonly SolidColorBrush WarnBrush = new(Microsoft.UI.Colors.OrangeRed);
    private static readonly SolidColorBrush CriticalBrush = new(Microsoft.UI.Colors.Red);

    /// <summary>Red at or above <paramref name="critical"/>, orange at or above <paramref name="warn"/>, otherwise null (the module's own colour).</summary>
    public static Brush? AlertBrush(double value, double warn, double critical) =>
        value >= Math.Max(warn, critical) ? CriticalBrush : value >= warn ? WarnBrush : null;

    /// <summary>Click opens a panel of live details under the module; it listens to the monitor only while open.</summary>
    public static void AttachDetails(Panel host, HardwareMonitoringService? monitor, string title, Func<ExtendedSystemMetrics, string> details)
    {
        if (monitor == null) return;
        host.Background ??= new SolidColorBrush(Microsoft.UI.Colors.Transparent); // gaps between icon and text take the click too
        var body = new TextBlock { Margin = new Thickness(0, 6, 0, 0), IsTextSelectionEnabled = true };
        var panel = new StackPanel { MinWidth = 240 };
        panel.Children.Add(new TextBlock { Text = title, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
        panel.Children.Add(body);
        var flyout = new Flyout
        {
            Content = panel,
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Bottom,
            ShouldConstrainToRootBounds = false, // the bar window is one row tall; draw the panel in its own window
        };
        Action<ExtendedSystemMetrics> update = m => body.Text = details(m);
        bool subscribed = false; // Subscribe counts calls, so keep it to one per open panel
        flyout.Opened += (_, _) => { if (!subscribed) { subscribed = true; monitor.SubscribeExtended(update); } };
        flyout.Closed += (_, _) => { if (subscribed) { subscribed = false; monitor.UnsubscribeExtended(update); } };
        host.Tapped += (_, e) =>
        {
            if (flyout.IsOpen) { flyout.Hide(); e.Handled = true; return; }
            body.Text = "Reading…";
            flyout.ShowAt(host);
            e.Handled = true;
        };
    }
}
