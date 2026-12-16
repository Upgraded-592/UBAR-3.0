using System.Management;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Ubar3;

/// <summary>
/// System drive free space, with an activity light. Tooltip lists every fixed drive.
/// Activity uses the WMI perf class (names are not localized, unlike PerformanceCounter).
/// </summary>
public sealed class DiskModule : IUbarModule
{
    private TextBlock? _text;
    private FontIcon? _icon;
    private StackPanel? _host;
    private ModuleContext? _ctx;
    private ManagementObjectSearcher? _activity;
    private bool _activityBroken;
    private bool _busy;

    public string Id => "disk";
    public string DisplayName => "Disk";
    public string Glyph => ""; // Fluent: HardDrive
    public ModuleAlignment DefaultAlignment => ModuleAlignment.Right;
    public int DefaultOrder => 24;

    public FrameworkElement Initialize(ModuleContext ctx)
    {
        _ctx = ctx;
        _host = ModuleUi.IconText(Glyph, "--", "Disk", out _icon, out _text);
        try
        {
            _activity = new ManagementObjectSearcher(
                "SELECT PercentDiskTime FROM Win32_PerfFormattedData_PerfDisk_PhysicalDisk WHERE Name='_Total'");
        }
        catch (Exception ex) { _activityBroken = true; Logger.Log($"[DiskModule] activity query unavailable: {ex.Message}"); }
        return _host;
    }

    public void OnEnabled() { _ctx?.Metrics.Subscribe(OnTick); OnTick(default); }
    public void OnDisabled() => _ctx?.Metrics.Unsubscribe(OnTick);
    public void Dispose() => _activity?.Dispose();

    private async void OnTick(SystemMetrics _)
    {
        if (_busy || _text == null || _icon == null || _host == null) return;
        _busy = true;
        try
        {
            var sys = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!);
            _text.Text = $"{sys.Name.TrimEnd('\\')} {FormatSize(sys.AvailableFreeSpace)} free";

            var lines = DriveInfo.GetDrives()
                .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
                .Select(d => $"{d.Name.TrimEnd('\\')}  {FormatSize(d.AvailableFreeSpace)} free of {FormatSize(d.TotalSize)}");
            ToolTipService.SetToolTip(_host, string.Join("\n", lines));

            // Low space warning at under 10%.
            _text.Foreground = sys.AvailableFreeSpace < sys.TotalSize / 10
                ? new SolidColorBrush(Microsoft.UI.Colors.OrangeRed)
                : (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];

            double? busy = await Task.Run(ReadActivity);
            _icon.Opacity = busy is > 5 ? 1.0 : 0.5; // lit while the disk is working
        }
        catch (Exception ex) // async void: anything escaping here would reach the crash handler
        {
            _text.Text = "--";
            Logger.Log($"[DiskModule] {ex.GetType().Name}: {ex.Message}");
        }
        finally { _busy = false; }
    }

    private double? ReadActivity()
    {
        if (_activity == null || _activityBroken) return null;
        try
        {
            foreach (ManagementObject o in _activity.Get())
                using (o) return Convert.ToDouble(o["PercentDiskTime"]);
        }
        catch (Exception ex)
        {
            _activityBroken = true; // don't spam the log every tick
            Logger.Log($"[DiskModule] activity query failed (giving up until restart): {ex.Message}");
        }
        return null;
    }

    internal static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 40 => $"{bytes / (double)(1L << 40):F1} TB",
        >= 1L << 30 => $"{bytes / (double)(1L << 30):F0} GB",
        _ => $"{bytes / (double)(1L << 20):F0} MB",
    };
}
