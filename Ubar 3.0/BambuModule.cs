using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using UbarShared.Configuration;

namespace Ubar3;

/// <summary>
/// Bambu printer status over LAN: progress, time left, temperatures, filament grams; beeps when a print
/// finishes or fails. Read-only. Needs BambuPrinterIp + BambuSerial in general_settings.json
/// and the access code in Credential Manager:  cmdkey /generic:UBAR:Bambu /user:bblp /pass:CODE
/// </summary>
public sealed class BambuModule : IUbarModule
{
    public const string CredentialTarget = "UBAR:Bambu";

    private StackPanel? _host;
    private TextBlock? _text;
    private ImageIcon? _icon;
    private Windows.UI.Color? _iconColor;
    private readonly BambuAlert _alert = new();
    private BambuStatus? _last;
    private readonly StackPanel _slots = new() { Spacing = 8, MinWidth = 240 }; // click panel: every loaded AMS slot
    private BambuMqtt? _client;
    private DispatcherQueue? _ui;
    private string? _lastState;
    private FilamentSlot[] _filament = [];

    [DllImport("user32.dll")] private static extern bool MessageBeep(uint type);

    public string Id => "bambu";
    public string DisplayName => "3D Printer";
    public string Glyph => ""; // Fluent: Print
    public ModuleAlignment DefaultAlignment => ModuleAlignment.Right;
    public int DefaultOrder => 26;

    public FrameworkElement Initialize(ModuleContext ctx)
    {
        _ui = DispatcherQueue.GetForCurrentThread();
        _host = ModuleUi.IconText(Glyph, "Printer", "3D printer", out _, out _text);
        var flyout = new Flyout
        {
            Content = _slots,
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Bottom,
            ShouldConstrainToRootBounds = false, // the bar window is one row tall; draw the panel in its own window
        };
        _icon = new ImageIcon();
        _host.Children[0] = UiTokens.Bind(_icon, x => x.Width = x.Height = UiTokens.Current.TextSize + 6); // thin lines: larger than the font icons
        _host.Tapped += (_, e) =>
        {
            e.Handled = true;
            if (_last != null && BambuAlert.IsAlert(_alert.Apply(_last)))
            {
                _alert.Clear(_last);
                Render(_last);
            }
            if (flyout.IsOpen) flyout.Hide(); else flyout.ShowAt(_host);
        };
        return _host;
    }

    public void OnEnabled()
    {
        var s = SettingsStore.LoadGeneralSettings();
        string? code = BambuMqtt.ReadGenericCredential(CredentialTarget);
        if (string.IsNullOrWhiteSpace(s.BambuPrinterIp) || string.IsNullOrWhiteSpace(s.BambuSerial) || code == null)
        {
            Show("Set up", "Printer not configured.\nSet BambuPrinterIp and BambuSerial in general_settings.json,\nthen run: cmdkey /generic:UBAR:Bambu /user:bblp /pass:<access code>", Gray);
            return;
        }
        _client = new BambuMqtt(s.BambuPrinterIp, s.BambuSerial, code);
        _client.StatusChanged += st => _ui?.TryEnqueue(() => Render(st));
        _client.Start();
        Show("Connecting", $"Connecting to {s.BambuPrinterIp}", Gray);
    }

    public void OnDisabled()
    {
        _client?.Dispose(); // zero cost while hidden: drop the connection
        _client = null;
    }

    public void Dispose() => OnDisabled();

    private static Brush Gray => new SolidColorBrush(Microsoft.UI.Colors.Gray);
    private static Brush Primary => (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];

    public IconElement CreateIcon()
    {
        var icon = new ImageIcon { Width = 20, Height = 20 };
        Paint(icon, ((SolidColorBrush)Primary).Color);
        return icon;
    }

    /// <summary>Draws Assets\Printer3D.svg in one colour: Windows does not tint SVGs, so its currentColor is filled in here.</summary>
    private static async void Paint(ImageIcon icon, Windows.UI.Color c)
    {
        try
        {
            string svg = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Assets", "Printer3D.svg"))
                .Replace("currentColor", $"#{c.R:X2}{c.G:X2}{c.B:X2}");
            var source = new Microsoft.UI.Xaml.Media.Imaging.SvgImageSource();
            icon.Source = source;
            using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(svg));
            await source.SetSourceAsync(stream.AsRandomAccessStream());
        }
        catch (Exception ex) { Logger.Log($"[BambuModule] Printer3D.svg: {ex.Message}"); }
    }

    private void Render(BambuStatus st)
    {
        if (_client == null) return; // disabled while the update was queued
        _last = st;
        string raw = st.State;
        st = _alert.Apply(st);
        _filament = st.Filament ?? [];

        string temps = $"Nozzle {st.Nozzle:F0}°C  Bed {st.Bed:F0}°C";
        string job = string.IsNullOrEmpty(st.Job) ? "" : $"\n{st.Job}";
        string err = st.Error != null ? $"\nPrinter reports {st.Error} (click to clear)" : "";

        switch (st.State)
        {
            case "OFFLINE":
                Show("Offline", "Printer unreachable (retrying every 30 s)", Gray);
                break;
            case "CERT_CHANGED":
                Show("Check printer", "The printer's security certificate changed, so UBAR did not send the access code. "
                    + "If you reset or replaced the printer, use Settings > Modules > 3D printer > Trust printer again.",
                    new SolidColorBrush(Microsoft.UI.Colors.OrangeRed));
                break;
            case "RUNNING" or "PREPARE":
                var (phase, step) = BambuStage.Describe(st.State, st.Stage, st.Layer);
                string progress = $"{st.Percent}% · {FormatMinutes(st.RemainingMinutes)}";
                Show(phase == "Printing" ? $"Printing {progress}{(step == null ? "" : $" · {step}")}" : step == null ? phase : $"{phase} · {step}",
                    $"{phase}{(step == null ? "" : $": {step}")}\n{st.Percent}%, {FormatMinutes(st.RemainingMinutes)} left{job}\n{temps}{err}", Primary);
                break;
            case "PAUSE":
                Show($"Paused {st.Percent}%", $"Paused at {st.Percent}%{job}\n{temps}{err}", new SolidColorBrush(Microsoft.UI.Colors.Orange));
                break;
            case "FINISH":
                Show("Done", $"Print finished (click to clear){job}\n{temps}", new SolidColorBrush(Microsoft.UI.Colors.LimeGreen));
                break;
            case "FAILED":
                Show("Failed", $"Print failed (click to clear){job}{err}\n{temps}", new SolidColorBrush(Microsoft.UI.Colors.IndianRed));
                break;
            default:
                Show("Idle", $"Idle\n{temps}", Primary);
                break;
        }

        // Alert once on the transition into a finished state (not on the first report after connecting).
        if (_lastState is "RUNNING" or "PAUSE" && raw is "FINISH" or "FAILED")
            MessageBeep(raw == "FAILED" ? 0x10u /* MB_ICONHAND */ : 0x40u /* MB_ICONINFORMATION */);
        _lastState = raw;
    }

    private void Show(string text, string tooltip, Brush color)
    {
        if (_host == null || _text == null) return;
        // Bar: grams left on the spool in use. Click panel: every loaded slot.
        _text.Text = _filament.FirstOrDefault(f => f.Active)?.GramsLeft is int left ? $"{text} · {left} g" : text;
        _text.Foreground = color;
        var c = ((SolidColorBrush)color).Color;
        if (_iconColor != c) { _iconColor = c; Paint(_icon!, c); }

        ToolTipService.SetToolTip(_host, tooltip);
        _slots.Children.Clear();
        _slots.Children.Add(new TextBlock { Text = "Filament", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
        foreach (var f in _filament) _slots.Children.Add(FilamentRow(f));
        if (_filament.Length == 0) _slots.Children.Add(new TextBlock { Text = "No AMS filament reported" });
    }

    private static StackPanel FilamentRow(FilamentSlot f)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(new Border
        {
            Width = 18, Height = 18, CornerRadius = new CornerRadius(9), VerticalAlignment = VerticalAlignment.Center,
            BorderThickness = new Thickness(1), BorderBrush = Gray, // keeps black and white spools visible
            Background = uint.TryParse(f.Color, System.Globalization.NumberStyles.HexNumber, null, out uint c) // RRGGBBAA
                ? new SolidColorBrush(Windows.UI.Color.FromArgb((byte)c, (byte)(c >> 24), (byte)(c >> 16), (byte)(c >> 8))) : null,
        });
        string grams = f.GramsLeft is int left ? $"about {left} g left, {f.GramsUsed} g used" : "amount unknown (no Bambu tag)";
        row.Children.Add(new TextBlock { Text = $"{f.Name}  {f.Type}: {grams}{(f.Active ? " (in use)" : "")}" });
        return row;
    }

    private static string FormatMinutes(int m) => m >= 60 ? $"{m / 60}h{m % 60:D2}m" : $"{m}m";
}
