using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Ubar3;

/// <summary>Live download / upload rate across all active adapters.</summary>
public sealed class NetworkModule : IUbarModule
{
    private TextBlock? _text;
    private HardwareMonitoringService? _monitor;

    public string Id => "network";
    public string DisplayName => "Network Speed";
    public string Glyph => ""; // Fluent: Network
    public ModuleAlignment DefaultAlignment => ModuleAlignment.Right;
    public int DefaultOrder => 20;

    public FrameworkElement Initialize(ModuleContext ctx)
    {
        _monitor = ctx.Metrics as HardwareMonitoringService;
        var host = ModuleUi.IconText(Glyph, "↓ --  ↑ --", "Network throughput (all adapters)", out _, out _text);
        _text.MinWidth = 120;
        return host;
    }

    public void OnEnabled() => _monitor?.SubscribeExtended(OnTick);
    public void OnDisabled() => _monitor?.UnsubscribeExtended(OnTick);
    public void Dispose() { }

    private void OnTick(ExtendedSystemMetrics m)
    {
        if (_text != null) _text.Text = $"↓ {FormatRate(m.NetDownBytesPerSec)}  ↑ {FormatRate(m.NetUpBytesPerSec)}";
    }

    internal static string FormatRate(double bytesPerSec) => bytesPerSec switch
    {
        >= 1024 * 1024 * 1024 => $"{bytesPerSec / (1024 * 1024 * 1024):F1} GB/s",
        >= 1024 * 1024 => $"{bytesPerSec / (1024 * 1024):F1} MB/s",
        >= 1024 => $"{bytesPerSec / 1024:F0} KB/s",
        _ => $"{bytesPerSec:F0} B/s",
    };
}
