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
        var host = UiTokens.Round(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Padding = new Thickness(12, 6, 12, 6),
            Background = (Brush)Microsoft.UI.Xaml.Application.Current.Resources["SystemControlBackgroundChromeMediumBrush"],
            VerticalAlignment = VerticalAlignment.Center,
        }, 16);
        host.Children.Add(UiTokens.Bind(UiTokens.Icon(new FontIcon
        {
            Glyph = "\uE917",
            FontFamily = new FontFamily("Segoe Fluent Icons"),
            VerticalAlignment = VerticalAlignment.Center,
        }, 2), x => x.Foreground = UiTokens.AccentBrush));
        _text = UiTokens.Text(new TextBlock
        {
            Text = Now(),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        }, 2);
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
        if (_text != null) _text.Text = Now();
    }

    private static string Now() => DateTime.Now.ToString(UiTokens.General.ShowClockSeconds ? "hh:mm:ss tt" : "hh:mm tt");
}
