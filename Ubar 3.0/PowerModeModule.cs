using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Ubar3;

/// <summary>
/// Windows power mode (Settings > System > Power): Best efficiency / Balanced / Best performance.
/// Click cycles. Uses the overlay-scheme API in powrprof.dll; Windows only honours overlays
/// while the Balanced power plan is active, so the module says so when the call is refused.
/// </summary>
public sealed class PowerModeModule : IUbarModule
{
    // shortcut: PowerGet/SetActiveOverlayScheme are exported but thinly documented; re-test after major Windows updates.
    [DllImport("powrprof.dll")] private static extern uint PowerGetEffectiveOverlayScheme(out Guid overlay);
    [DllImport("powrprof.dll")] private static extern uint PowerSetActiveOverlayScheme(Guid overlay);

    private static readonly (Guid Id, string Name, string Glyph)[] Modes =
    {
        (new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a"), "Efficiency", ""),  // leaf
        (Guid.Empty,                                       "Balanced",   ""),
        (new Guid("ded574b5-45a0-4f42-8737-46345c09c238"), "Performance", ""),
    };

    private TextBlock? _text;
    private FontIcon? _icon;
    private StackPanel? _host;
    private ModuleContext? _ctx;

    public string Id => "powermode";
    public string DisplayName => "Power Mode";
    public string Glyph => ""; // Fluent: LightningBolt
    public ModuleAlignment DefaultAlignment => ModuleAlignment.Right;
    public int DefaultOrder => 25;

    public FrameworkElement Initialize(ModuleContext ctx)
    {
        _ctx = ctx;
        _host = ModuleUi.IconText(Glyph, "--", "Power mode: click to cycle", out _icon, out _text);
        _host.Tapped += (_, _) => Cycle();
        return _host;
    }

    public void OnEnabled() { _ctx?.Metrics.Subscribe(OnTick); Refresh(); }
    public void OnDisabled() => _ctx?.Metrics.Unsubscribe(OnTick);
    public void Dispose() { }

    private void OnTick(SystemMetrics _) => Refresh();

    private int CurrentIndex() =>
        PowerGetEffectiveOverlayScheme(out Guid g) == 0 ? Array.FindIndex(Modes, m => m.Id == g) : -1;

    private void Refresh()
    {
        if (_text == null || _icon == null) return;
        int i = CurrentIndex();
        _text.Text = i >= 0 ? Modes[i].Name : "--";
        _icon.Glyph = i >= 0 ? Modes[i].Glyph : Glyph;
    }

    private void Cycle()
    {
        int next = (Math.Max(CurrentIndex(), 0) + 1) % Modes.Length;
        uint err = PowerSetActiveOverlayScheme(Modes[next].Id);
        if (err != 0 && _host != null)
        {
            Logger.Log($"[PowerModeModule] PowerSetActiveOverlayScheme failed: {err}");
            ToolTipService.SetToolTip(_host, "Power mode can only change while the Balanced power plan is active");
        }
        Refresh();
    }
}
