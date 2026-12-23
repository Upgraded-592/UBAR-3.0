using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Ubar3;

public sealed class CpuTempModule : IUbarModule
{
    private TextBlock? _text;
    private ProgressBar? _bar;
    private FontIcon? _icon;
    private HardwareMonitoringService? _monitor;

    public string Id => "cputemp";
    public string DisplayName => "CPU Temperature";
    public string Glyph => "\uD83C\uDF21"; // 🌡 thermometer (monochrome via Segoe UI Symbol)
    public ModuleAlignment DefaultAlignment => ModuleAlignment.Right;
    public int DefaultOrder => 11;

    public FrameworkElement Initialize(ModuleContext ctx)
    {
        _monitor = ctx.Metrics as HardwareMonitoringService;

        var host = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(host, "CPU Temperature");

        _icon = new FontIcon
        {
            Glyph = "\uD83C\uDF21", // 🌡 thermometer
            FontFamily = new FontFamily("Segoe UI Symbol"), // monochrome code-style icon, not the color emoji
        };
        host.Children.Add(UiTokens.Icon(_icon, 3, dim: true)); // +3: emoji glyphs render smaller than Fluent PUA glyphs, so bump up to match the 13px neighbors

        _text = UiTokens.Text(new TextBlock { Text = "CPU: --°C", VerticalAlignment = VerticalAlignment.Center }, width: 65);
        host.Children.Add(_text);

        _bar = UiTokens.Round(new ProgressBar { Minimum = 0, Maximum = 100, Width = 40, Height = 4, VerticalAlignment = VerticalAlignment.Center }, 2);
        host.Children.Add(_bar);

        ModuleUi.AttachDetails(host, _monitor, "Processor", CpuModule.Details);
        return host;
    }

    public void OnEnabled() => _monitor?.SubscribeExtended(OnTick);
    public void OnDisabled() => _monitor?.UnsubscribeExtended(OnTick);
    public void Dispose() { }

    private void OnTick(ExtendedSystemMetrics m)
    {
        if (_text == null || _bar == null || _icon == null) return;

        if (m.CpuTemperatureCelsius.HasValue)
        {
            double temp = m.CpuTemperatureCelsius.Value;
            _text.Text = $"CPU: {temp:F0}°C";
            _bar.Value = Math.Clamp(temp, 0, 100);

            // Color coding based on temperature
            var a = UiTokens.General.Alerts;
            _text.Foreground = ModuleUi.AlertBrush(temp, a.CpuTempWarn, a.CpuTempCritical) ?? temp switch
            {
                >= 65 => new SolidColorBrush(Microsoft.UI.Colors.Orange),
                >= 55 => new SolidColorBrush(Microsoft.UI.Colors.Yellow),
                _ => new SolidColorBrush(Microsoft.UI.Colors.LimeGreen)
            };
            _bar.Foreground = _text.Foreground;
            _icon.Foreground = _text.Foreground;
        }
        else
        {
            _text.Text = "CPU: N/A";
            _bar.Value = 0;
            _text.Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray);
            _bar.Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray);
            _icon.Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray);
        }
    }
}