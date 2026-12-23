using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Ubar3;

/// <summary>
/// Output volume. Mouse wheel changes volume, click opens the output device switcher.
/// (Right-click stays the bar's module menu.)
/// </summary>
public sealed class VolumeModule : IUbarModule
{
    private TextBlock? _text;
    private FontIcon? _icon;
    private ModuleContext? _ctx;
    private Guid _ctxGuid = Guid.Empty;

    public string Id => "volume";
    public string DisplayName => "Volume";
    public string Glyph => ""; // Fluent: Volume
    public ModuleAlignment DefaultAlignment => ModuleAlignment.Right;
    public int DefaultOrder => 21;

    public FrameworkElement Initialize(ModuleContext ctx)
    {
        _ctx = ctx;
        var host = ModuleUi.IconText(Glyph, "--%", "Volume: scroll to change, click to switch output", out _icon, out _text);
        _text.MinWidth = 32;
        host.PointerWheelChanged += OnWheel;
        host.Tapped += (s, e) => ShowOutputMenu((FrameworkElement)s);
        return host;
    }

    public void OnEnabled()
    {
        _ctx?.Metrics.Subscribe(OnTick); // picks up changes made elsewhere (keyboard keys, other apps)
        Refresh();
    }
    public void OnDisabled() => _ctx?.Metrics.Unsubscribe(OnTick);
    public void Dispose() { }

    private void OnTick(SystemMetrics _) => Refresh();

    private void Refresh()
    {
        if (_text == null || _icon == null) return;
        var vol = AudioDevices.GetVolume(AudioDevices.Flow.Render);
        if (vol == null || vol.GetMasterVolumeLevelScalar(out float level) != 0)
        {
            _text.Text = "--";
            return;
        }
        vol.GetMute(out bool muted);
        _text.Text = muted ? "Mute" : $"{level * 100:F0}%";
        _icon.Glyph = muted ? "" : level switch { < 0.01f => "", < 0.34f => "", < 0.67f => "", _ => "" };
    }

    private void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        var vol = AudioDevices.GetVolume(AudioDevices.Flow.Render);
        if (vol == null || vol.GetMasterVolumeLevelScalar(out float level) != 0) return;
        int delta = e.GetCurrentPoint((UIElement)sender).Properties.MouseWheelDelta;
        float next = Math.Clamp(level + (delta > 0 ? 0.02f : -0.02f), 0f, 1f); // 2% per notch, like the Windows flyout
        vol.SetMasterVolumeLevelScalar(next, ref _ctxGuid);
        if (next > 0) vol.SetMute(false, ref _ctxGuid);
        Refresh();
        e.Handled = true;
    }

    private void ShowOutputMenu(FrameworkElement anchor)
    {
        var menu = new MenuFlyout();
        string? current = AudioDevices.GetDefaultId(AudioDevices.Flow.Render);
        foreach (var dev in AudioDevices.ListActive(AudioDevices.Flow.Render))
        {
            var item = new ToggleMenuFlyoutItem { Text = dev.Name, IsChecked = dev.Id == current };
            item.Click += (_, _) => { AudioDevices.SetDefault(dev.Id); Refresh(); };
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuFlyoutItem { Text = "No output devices", IsEnabled = false });
        menu.ShowAt(anchor);
    }
}
