using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Ubar3;

/// <summary>One-click mute / unmute of the default microphone.</summary>
public sealed class MicModule : IUbarModule
{
    private TextBlock? _text;
    private FontIcon? _icon;
    private ModuleContext? _ctx;
    private Guid _ctxGuid = Guid.Empty;

    public string Id => "mic";
    public string DisplayName => "Microphone";
    public string Glyph => ""; // Fluent: Microphone
    public ModuleAlignment DefaultAlignment => ModuleAlignment.Right;
    public int DefaultOrder => 22;

    public FrameworkElement Initialize(ModuleContext ctx)
    {
        _ctx = ctx;
        var host = ModuleUi.IconText(Glyph, "Mic", "Click to mute / unmute the microphone", out _icon, out _text);
        host.Tapped += (_, _) => Toggle();
        return host;
    }

    public void OnEnabled()
    {
        _ctx?.Metrics.Subscribe(OnTick); // reflects mutes done in Teams/Zoom/Windows
        Refresh();
    }
    public void OnDisabled() => _ctx?.Metrics.Unsubscribe(OnTick);
    public void Dispose() { }

    private void OnTick(SystemMetrics _) => Refresh();

    private void Toggle()
    {
        var vol = AudioDevices.GetVolume(AudioDevices.Flow.Capture);
        if (vol == null || vol.GetMute(out bool muted) != 0) return;
        vol.SetMute(!muted, ref _ctxGuid);
        Refresh();
    }

    private void Refresh()
    {
        if (_text == null || _icon == null) return;
        var vol = AudioDevices.GetVolume(AudioDevices.Flow.Capture);
        if (vol == null || vol.GetMute(out bool muted) != 0)
        {
            _text.Text = "No mic";
            _icon.Glyph = "";
            _icon.Foreground = _text.Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray);
            return;
        }
        _text.Text = muted ? "Muted" : "Live";
        _icon.Glyph = muted ? "" : ""; // MicOff / Microphone
        _icon.Foreground = _text.Foreground = muted
            ? new SolidColorBrush(Microsoft.UI.Colors.IndianRed)
            : (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
    }
}
