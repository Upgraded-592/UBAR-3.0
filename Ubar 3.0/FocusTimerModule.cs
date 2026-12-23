using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Ubar3;

/// <summary>
/// Pomodoro-style focus timer. Click: start / pause. Double-click: reset.
/// 25 minutes of focus, then a 5 minute break, then back to focus.
/// </summary>
public sealed class FocusTimerModule : IUbarModule
{
    private static readonly TimeSpan FocusLength = TimeSpan.FromMinutes(25);
    private static readonly TimeSpan BreakLength = TimeSpan.FromMinutes(5);

    private TextBlock? _text;
    private FontIcon? _icon;
    private DispatcherQueueTimer? _timer;
    private DateTime _endsAt;          // valid while running
    private TimeSpan _remaining = FocusLength;
    private bool _onBreak;

    [DllImport("user32.dll")] private static extern bool MessageBeep(uint type);

    public string Id => "focus";
    public string DisplayName => "Focus Timer";
    public string Glyph => ""; // Fluent: Stopwatch
    public ModuleAlignment DefaultAlignment => ModuleAlignment.Center;
    public int DefaultOrder => 20;

    public FrameworkElement Initialize(ModuleContext ctx)
    {
        var host = ModuleUi.IconText(Glyph, Format(FocusLength), "Focus timer: click to start / pause, double-click to reset", out _icon, out _text);
        host.Tapped += (_, _) => Toggle();
        host.DoubleTapped += (_, _) => Reset();

        _timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += (_, _) => OnSecond();
        Render();
        return host;
    }

    // The timer keeps running while hidden: hiding the module must not lose a session.
    public void OnEnabled() { }
    public void OnDisabled() { }
    public void Dispose() => _timer?.Stop();

    private bool Running => _timer?.IsRunning == true;

    private void Toggle()
    {
        if (_timer == null) return;
        if (Running)
        {
            _remaining = _endsAt - DateTime.UtcNow;
            _timer.Stop();
        }
        else
        {
            // Wall-clock end time, so sleep / timer drift can't stretch the session.
            _endsAt = DateTime.UtcNow + _remaining;
            _timer.Start();
        }
        Render();
    }

    private void Reset()
    {
        _timer?.Stop();
        _onBreak = false;
        _remaining = FocusLength;
        Render();
    }

    private void OnSecond()
    {
        _remaining = _endsAt - DateTime.UtcNow;
        if (_remaining <= TimeSpan.Zero)
        {
            MessageBeep(0x40); // MB_ICONINFORMATION
            _onBreak = !_onBreak;
            _remaining = _onBreak ? BreakLength : FocusLength;
            _endsAt = DateTime.UtcNow + _remaining;
        }
        Render();
    }

    private void Render()
    {
        if (_text == null || _icon == null) return;
        _text.Text = (_onBreak ? "Break " : "") + Format(_remaining);
        bool paused = !Running && _remaining != FocusLength; // started at least once
        _icon.Glyph = paused ? "" : Glyph;               // Fluent: Pause
        _icon.Foreground = _text.Foreground = _onBreak
            ? new SolidColorBrush(Microsoft.UI.Colors.LimeGreen)
            : (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
        _icon.Opacity = Running ? 1 : 0.6;
    }

    private static string Format(TimeSpan t) =>
        t < TimeSpan.Zero ? "00:00" : $"{(int)t.TotalMinutes:D2}:{t.Seconds:D2}";
}
