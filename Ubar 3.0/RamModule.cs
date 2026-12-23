using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Ubar3;

public sealed class RamModule : IUbarModule
{
    private TextBlock? _text;
    private ProgressBar? _bar;
    private ModuleContext? _ctx;

    public string Id => "ram";
    public string DisplayName => "RAM Usage";
    public string Glyph => "\uEEA0"; // Fluent: RAM
    public ModuleAlignment DefaultAlignment => ModuleAlignment.Right;
    public int DefaultOrder => 1;

    public FrameworkElement Initialize(ModuleContext ctx)
    {
        _ctx = ctx;
        var host = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(host, "Memory Usage");
        host.Children.Add(UiTokens.Icon(new FontIcon { Glyph = "\uEEA0", FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe Fluent Icons") }, 1, dim: true));
        _text = UiTokens.Text(new TextBlock { Text = "RAM: --%", VerticalAlignment = VerticalAlignment.Center }, width: 55);
        host.Children.Add(_text);
        _bar = UiTokens.Round(new ProgressBar { Minimum = 0, Maximum = 100, Width = 40, Height = 4, VerticalAlignment = VerticalAlignment.Center }, 2);
        host.Children.Add(_bar);
        ModuleUi.AttachDetails(host, ctx.Metrics as HardwareMonitoringService, "Memory", m =>
        {
            double total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1073741824.0; // physical RAM, GB
            double used = total * m.RamUsage / 100;
            return $"In use: {used:F1} GB of {total:F1} GB ({m.RamUsage:F0}%)\nAvailable: {total - used:F1} GB";
        });
        return host;
    }

    public void OnEnabled()  => _ctx?.Metrics.Subscribe(OnTick);
    public void OnDisabled() => _ctx?.Metrics.Unsubscribe(OnTick);
    public void Dispose() { }

    private void OnTick(SystemMetrics m)
    {
        if (_text == null || _bar == null) return;
        _text.Text = $"RAM: {m.RamUsage:F0}%";
        _bar.Value = m.RamUsage;
        var a = UiTokens.General.Alerts;
        if (ModuleUi.AlertBrush(m.RamUsage, a.RamUsageWarn, a.RamUsageCritical) is { } brush)
        {
            _text.Foreground = brush;
            _bar.Foreground = brush;
        }
        else
        {
            _text.ClearValue(TextBlock.ForegroundProperty);
            _bar.ClearValue(ProgressBar.ForegroundProperty);
        }
    }
}
