using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Ubar3;

public sealed class ClockModule : IUbarModule
{
    private TextBlock? _text;
    private ModuleContext? _ctx;

    public string Id => "clock";
    public string DisplayName => "Clock";
    public string Glyph => "\uE917"; // Fluent: Clock
    public ModuleAlignment DefaultAlignment => ModuleAlignment.Center;
    public int DefaultOrder => 1;

    public FrameworkElement Initialize(ModuleContext ctx)
    {
        _ctx = ctx;

        Brush accent;
        try { accent = (Brush)Microsoft.UI.Xaml.Application.Current.Resources["AccentFillColorDefaultBrush"]; }
        catch { accent = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0, 120, 212)); }

        var host = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Padding = new Thickness(12, 6, 12, 6),
            Background = (Brush)Microsoft.UI.Xaml.Application.Current.Resources["SystemControlBackgroundChromeMediumBrush"],
            CornerRadius = new CornerRadius(16),
            VerticalAlignment = VerticalAlignment.Center,
        };
        host.Children.Add(new FontIcon
        {
            Glyph = "\uE917",
            FontFamily = new FontFamily("Segoe Fluent Icons"),
            FontSize = 14,
            Foreground = accent,
            VerticalAlignment = VerticalAlignment.Center,
        });
        _text = new TextBlock
        {
            Text = DateTime.Now.ToString("hh:mm:ss tt"),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
        };
        host.Children.Add(_text);

        // World clocks: built when the tooltip opens, so the times are current.
        var tip = new ToolTip();
        tip.Opened += (_, _) => tip.Content = WorldClockText(DateTime.UtcNow,
            UbarShared.Configuration.SettingsStore.LoadGeneralSettings().WorldClockZones);
        ToolTipService.SetToolTip(host, tip);
        return host;
    }

    internal static string WorldClockText(DateTime utcNow, IEnumerable<string> zoneIds)
    {
        var lines = new List<string> { $"Local  {DateTime.Now:ddd hh:mm tt}" };
        foreach (var id in zoneIds)
        {
            // FindSystemTimeZoneById accepts both Windows and IANA ids on .NET 6+.
            if (!TimeZoneInfo.TryFindSystemTimeZoneById(id, out var tz))
            {
                lines.Add($"{id}  (unknown time zone)");
                continue;
            }
            var t = TimeZoneInfo.ConvertTimeFromUtc(utcNow, tz);
            lines.Add($"{id}  {t:ddd hh:mm tt}");
        }
        return string.Join("\n", lines);
    }

    public void OnEnabled()  => _ctx?.Metrics.Subscribe(OnTick);
    public void OnDisabled() => _ctx?.Metrics.Unsubscribe(OnTick);
    public void Dispose() { }

    private void OnTick(SystemMetrics _)
    {
        if (_text != null) _text.Text = DateTime.Now.ToString("hh:mm:ss tt");
    }
}
