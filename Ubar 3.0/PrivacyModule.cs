using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Win32;

namespace Ubar3;

/// <summary>
/// Shows which apps are using the camera or microphone right now. Collapsed when nothing is.
/// Source: the CapabilityAccessManager consent store, the same data behind the Windows
/// privacy indicator. An entry with LastUsedTimeStart set and LastUsedTimeStop = 0 is in use.
/// </summary>
public sealed class PrivacyModule : IUbarModule
{
    private const string StoreRoot = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\";

    private StackPanel? _host;
    private FontIcon? _icon;
    private TextBlock? _text;
    private ModuleContext? _ctx;

    public string Id => "privacy";
    public string DisplayName => "Camera / Mic In Use";
    public string Glyph => ""; // Fluent: Video
    public ModuleAlignment DefaultAlignment => ModuleAlignment.Right;
    public int DefaultOrder => 23;

    public FrameworkElement Initialize(ModuleContext ctx)
    {
        _ctx = ctx;
        _host = ModuleUi.IconText(Glyph, "", "", out _icon, out _text);
        _icon.Foreground = _text.Foreground = new SolidColorBrush(Microsoft.UI.Colors.Orange);
        _icon.Opacity = 1;
        _host.Visibility = Visibility.Collapsed;
        return _host;
    }

    public void OnEnabled() { _ctx?.Metrics.Subscribe(OnTick); Refresh(); }
    public void OnDisabled() => _ctx?.Metrics.Unsubscribe(OnTick);
    public void Dispose() { }

    private void OnTick(SystemMetrics _) => Refresh();

    private void Refresh()
    {
        if (_host == null || _icon == null || _text == null) return;
        var cam = AppsInUse("webcam");
        var mic = AppsInUse("microphone");

        if (cam.Count == 0 && mic.Count == 0)
        {
            _host.Visibility = Visibility.Collapsed;
            return;
        }

        _host.Visibility = Visibility.Visible;
        _icon.Glyph = cam.Count > 0 ? "" : ""; // camera wins: it is the more sensitive one
        _text.Text = cam.Count > 0 && mic.Count > 0 ? "Cam + Mic" : cam.Count > 0 ? "Camera" : "Mic";

        var lines = new List<string>();
        if (cam.Count > 0) lines.Add("Camera: " + string.Join(", ", cam));
        if (mic.Count > 0) lines.Add("Microphone: " + string.Join(", ", mic));
        ToolTipService.SetToolTip(_host, string.Join("\n", lines));
    }

    internal static List<string> AppsInUse(string capability)
    {
        var apps = new List<string>();
        using var root = Registry.CurrentUser.OpenSubKey(StoreRoot + capability);
        if (root == null) return apps;

        foreach (var name in root.GetSubKeyNames())
        {
            using var key = root.OpenSubKey(name);
            if (key == null) continue;
            if (name == "NonPackaged")
            {
                // Desktop apps: one subkey per exe, path with '#' instead of '\'.
                foreach (var exe in key.GetSubKeyNames())
                {
                    using var exeKey = key.OpenSubKey(exe);
                    if (exeKey != null && IsActive(exeKey))
                        apps.Add(Path.GetFileNameWithoutExtension(exe.Replace('#', '\\')));
                }
            }
            else if (IsActive(key))
            {
                // Packaged apps: "Publisher.AppName_hash" -> "AppName".
                var friendly = name.Split('_')[0];
                apps.Add(friendly[(friendly.LastIndexOf('.') + 1)..]);
            }
        }
        return apps;
    }

    private static bool IsActive(RegistryKey key) =>
        key.GetValue("LastUsedTimeStart") is long start && start > 0 &&
        key.GetValue("LastUsedTimeStop") is long stop && stop == 0;
}
