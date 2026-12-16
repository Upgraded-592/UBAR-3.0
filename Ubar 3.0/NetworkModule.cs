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
        ModuleUi.AttachDetails(host, _monitor, "Network", m =>
            $"Download: {FormatRate(m.NetDownBytesPerSec)}\nUpload: {FormatRate(m.NetUpBytesPerSec)}\n"
            + $"Peak: ↓ {FormatRate(_peakDown)}  ↑ {FormatRate(_peakUp)}\n"
            + $"While shown on the bar: ↓ {FormatBytes(_totalDown)}  ↑ {FormatBytes(_totalUp)}");
        return host;
    }

    public void OnEnabled() { _lastTick = Environment.TickCount64; _monitor?.SubscribeExtended(OnTick); } // no made-up seconds after a pause
    public void OnDisabled() => _monitor?.UnsubscribeExtended(OnTick);
    public void Dispose() { }

    // Session statistics for the details panel; totals integrate the rate over the real time between ticks.
    private double _peakDown, _peakUp, _totalDown, _totalUp;
    private long _lastTick = Environment.TickCount64;

    private void OnTick(ExtendedSystemMetrics m)
    {
        long now = Environment.TickCount64;
        double seconds = Math.Min((now - _lastTick) / 1000.0, 10); // a long gap (sleep) adds nothing made up
        _lastTick = now;
        _totalDown += m.NetDownBytesPerSec * seconds;
        _totalUp += m.NetUpBytesPerSec * seconds;
        _peakDown = Math.Max(_peakDown, m.NetDownBytesPerSec);
        _peakUp = Math.Max(_peakUp, m.NetUpBytesPerSec);
        if (_text != null) _text.Text = $"↓ {FormatRate(m.NetDownBytesPerSec)}  ↑ {FormatRate(m.NetUpBytesPerSec)}";
    }

    private static string FormatBytes(double bytes) => FormatRate(bytes)[..^2]; // same units without "/s"

    internal static string FormatRate(double bytesPerSec) => bytesPerSec switch
    {
        >= 1024 * 1024 * 1024 => $"{bytesPerSec / (1024 * 1024 * 1024):F1} GB/s",
        >= 1024 * 1024 => $"{bytesPerSec / (1024 * 1024):F1} MB/s",
        >= 1024 => $"{bytesPerSec / 1024:F0} KB/s",
        _ => $"{bytesPerSec:F0} B/s",
    };
}
