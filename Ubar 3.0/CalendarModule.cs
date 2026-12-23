using System;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Ubar3;

public sealed class CalendarModule : IUbarModule
{
    private ModuleContext? _ctx;
    private DispatcherQueue? _uiDispatcher;
    private Border? _host;
    private TextBlock? _dateText;
    private DispatcherTimer? _timer;

    public string Id => "calendar";
    public string DisplayName => "Calendar";
    public string Glyph => "\uE787";
    public ModuleAlignment DefaultAlignment => ModuleAlignment.Center;
    public int DefaultOrder => 0;

    public FrameworkElement Initialize(ModuleContext ctx)
    {
        _ctx = ctx;
        _uiDispatcher = DispatcherQueue.GetForCurrentThread();

        var backgroundBrush = UiTokens.CardBackground;
        var textBrush = UiTokens.CardForeground;

        _host = UiTokens.Round(new Border
        {
            Background = backgroundBrush,
            Padding = new Thickness(10, 6, 10, 6),
            VerticalAlignment = VerticalAlignment.Center,
        }, 12);

        _dateText = UiTokens.Text(new TextBlock
        {
            Text = DateTime.Now.ToString("ddd, MMM d"),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = textBrush,
        });

        _host.Child = _dateText;
        // Click the date for a month view, drawn in its own window below the one-row bar.
        var calendar = new CalendarView { SelectionMode = CalendarViewSelectionMode.None, IsTodayHighlighted = true };
        var flyout = new Flyout
        {
            Content = calendar,
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Bottom,
            ShouldConstrainToRootBounds = false,
        };
        flyout.Opening += (_, _) => calendar.SetDisplayDate(DateTimeOffset.Now); // open on this month
        _host.IsHitTestVisible = true;
        _host.Tapped += (_, e) =>
        {
            e.Handled = true;
            if (flyout.IsOpen) flyout.Hide(); else flyout.ShowAt(_host);
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _timer.Tick += (_, _) => UpdateDate();
        _timer.Start();

        UpdateDate();

        return _host;
    }

    private void UpdateDate()
    {
        if (_dateText != null)
        {
            _dateText.Text = DateTime.Now.ToString("ddd, MMM d");
        }
    }

    public void OnEnabled()
    {
        _timer?.Start();
    }

    public void OnDisabled()
    {
        _timer?.Stop();
    }

    public void Dispose()
    {
        _timer?.Stop();
        _timer = null;
    }
}