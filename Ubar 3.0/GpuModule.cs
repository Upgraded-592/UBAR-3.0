using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static Microsoft.UI.Colors;

namespace Ubar3;

public sealed class GpuModule : IUbarModule
{
    private TextBlock? _text;
    private ProgressBar? _usageBar;
    private FontIcon? _icon;

    private HardwareMonitoringService? _monitor;

    public string Id => "gpu";
    public string DisplayName => "GPU Usage";
    public string Glyph => "\uEDA3"; // Fluent: GPU
    public ModuleAlignment DefaultAlignment => ModuleAlignment.Right;
    public int DefaultOrder => 13;

    public FrameworkElement Initialize(ModuleContext ctx)
    {
        _monitor = ctx.Metrics as HardwareMonitoringService;

        var host = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(host, "GPU Usage");

        _icon = new FontIcon
        {
            Glyph = "\uEDA3",
            FontFamily = new FontFamily("Segoe Fluent Icons"),
        };
        host.Children.Add(UiTokens.Icon(_icon, 1, dim: true));

        // Usage text and bar
        var usagePanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        _text = UiTokens.Text(new TextBlock { Text = "GPU: --%", VerticalAlignment = VerticalAlignment.Center }, width: 55);
        usagePanel.Children.Add(_text);
        _usageBar = UiTokens.Round(new ProgressBar { Minimum = 0, Maximum = 100, Width = 40, Height = 4, VerticalAlignment = VerticalAlignment.Center }, 2);
        usagePanel.Children.Add(_usageBar);
        host.Children.Add(usagePanel);

        ModuleUi.AttachDetails(host, _monitor, "Graphics", Details);
        return host;
    }

    internal static string Details(ExtendedSystemMetrics m) =>
        $"{m.GpuName ?? "GPU"}\n"
        + $"Usage: {(m.GpuUsagePercent is double u ? $"{u:F0}%" : "not available")}\n"
        + $"Temperature: {(m.GpuTemperatureCelsius is double t ? $"{t:F0}°C" : "not available")}\n"
        + $"Video memory: {(m.GpuMemoryUsagePercent is double v ? $"{v:F0}% in use" : "not available")}";

    public void OnEnabled() => _monitor?.SubscribeExtended(OnTick);
    public void OnDisabled() => _monitor?.UnsubscribeExtended(OnTick);
    public void Dispose() { }

    private void OnTick(ExtendedSystemMetrics m)
    {
        if (_text == null || _usageBar == null || _icon == null) 
            return;

        if (m.GpuUsagePercent is double usage)
        {
            _text.Text = $"GPU: {usage:F0}%";
            _usageBar.Value = usage;
            var a = UiTokens.General.Alerts;
            _text.Foreground = ModuleUi.AlertBrush(usage, a.GpuUsageWarn, a.GpuUsageCritical)
                ?? new SolidColorBrush(usage >= 50 ? Yellow : LimeGreen);
        }
        else
        {
            _text.Text = "GPU: --%";
            _usageBar.Value = 0;
            _text.Foreground = new SolidColorBrush(Gray);
        }
        _usageBar.Foreground = _text.Foreground;
        _icon.Foreground = _text.Foreground;
    }
}