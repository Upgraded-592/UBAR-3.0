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
    private FontIcon? _icon;
    private Microsoft.UI.Xaml.Shapes.Path? _spool;
    private TextBlock? _grams;
    private readonly ToolTip _tip = new() { MaxWidth = 480 };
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
        _host = ModuleUi.IconText(Glyph, "Printer", "3D printer", out _icon, out _text);
        ToolTipService.SetToolTip(_host, _tip);
        _spool = UiTokens.Bind(new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = LoadSpoolIcon(),
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        }, x => { x.Width = x.Height = UiTokens.Current.TextSize + 1; x.Opacity = UiTokens.Current.IconOpacity; });
        _grams = UiTokens.Text(new TextBlock { VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed });
        _host.Children.Add(_spool);
        _host.Children.Add(_grams);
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

    /// <summary>The path in Assets\Filament.svg as a shape, so it can be tinted. Null (no icon) if the file is missing or broken.</summary>
    private static Geometry? LoadSpoolIcon()
    {
        try
        {
            string svg = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Assets", "Filament.svg"));
            string d = System.Text.RegularExpressions.Regex.Match(svg, "<path d=\"([^\"]+)\"").Groups[1].Value;
            return (Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(typeof(Geometry), d);
        }
        catch (Exception ex) { Logger.Log($"[BambuModule] Filament.svg: {ex.Message}"); return null; }
    }

    private void Render(BambuStatus st)
    {
        if (_client == null) return; // disabled while the update was queued
        _filament = st.Filament ?? [];

        string temps = $"Nozzle {st.Nozzle:F0}°C  Bed {st.Bed:F0}°C";
        string job = string.IsNullOrEmpty(st.Job) ? "" : $"\n{st.Job}";
        string err = st.Error != null ? $"\nPrinter reports {st.Error}" : "";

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
                Show($"{st.Percent}% · {FormatMinutes(st.RemainingMinutes)}", $"Printing {st.Percent}%, {FormatMinutes(st.RemainingMinutes)} left{job}\n{temps}{err}", Primary);
                break;
            case "PAUSE":
                Show($"Paused {st.Percent}%", $"Paused at {st.Percent}%{job}\n{temps}{err}", new SolidColorBrush(Microsoft.UI.Colors.Orange));
                break;
            case "FINISH":
                Show("Done", $"Print finished{job}\n{temps}", new SolidColorBrush(Microsoft.UI.Colors.LimeGreen));
                break;
            case "FAILED":
                Show("Failed", $"Print failed{job}{err}\n{temps}", new SolidColorBrush(Microsoft.UI.Colors.IndianRed));
                break;
            default:
                Show("Idle", $"Idle\n{temps}", Primary);
                break;
        }

        // Alert once on the transition into a finished state (not on the first report after connecting).
        if (_lastState is "RUNNING" or "PAUSE" && st.State is "FINISH" or "FAILED")
            MessageBeep(st.State == "FAILED" ? 0x10u /* MB_ICONHAND */ : 0x40u /* MB_ICONINFORMATION */);
        _lastState = st.State;
    }

    private void Show(string text, string tooltip, Brush color)
    {
        if (_host == null || _text == null || _icon == null) return;
        _text.Text = text;
        _icon.Foreground = _text.Foreground = color;

        // Bar: grams left on the spool in use. Tooltip: every loaded slot.
        int? left = _filament.FirstOrDefault(f => f.Active)?.GramsLeft;
        _grams!.Text = $"{left} g";
        _spool!.Fill = _grams.Foreground = Primary;
        _spool.Visibility = _grams.Visibility = left == null ? Visibility.Collapsed : Visibility.Visible;

        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock { Text = tooltip, TextWrapping = TextWrapping.Wrap });
        foreach (var f in _filament) panel.Children.Add(FilamentRow(f));
        _tip.Content = panel;
    }

    private static StackPanel FilamentRow(FilamentSlot f)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(new Border
        {
            Width = 12, Height = 12, CornerRadius = new CornerRadius(6), VerticalAlignment = VerticalAlignment.Center,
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
