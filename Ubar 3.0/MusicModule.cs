using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Media;
using static Microsoft.UI.Colors;
using Windows.Media.Control;
using System;

namespace Ubar3;

public sealed class MusicModule : IUbarModule
{
    public string Id => "music";
    public string DisplayName => "Music";
    public string Glyph => "";  // Music icon
    public ModuleAlignment DefaultAlignment => ModuleAlignment.Center;
    public int DefaultOrder => 0;
    private GlobalSystemMediaTransportControlsSessionManager? _sessionManager;
    private GlobalSystemMediaTransportControlsSession? _currentSession;

    private bool _disposed;
    private bool _enabled;
    private TextBlock? _titleText;
    private TextBlock? _artistText;
    private Image? _albumArt;
    private LinearGradientBrush? _titleProgressBrush;
    private DispatcherQueue? _bugFixer;
    // Steps the title gradient while playing; stopped when paused, idle or disabled.
    private DispatcherQueueTimer? _progTimer;
    private DateTimeOffset _progAnchor;
    private TimeSpan _progDuration;
    // LyricsWebWindow (Upgraded Lyrics in WebView2), or MusicPlayerWindow when WebView2 is missing.
    private Window? _musicFlyout;
    private DateTimeOffset _flyoutClosedAt;
    // Bumped on every refresh request; a refresh that finishes after a newer one started drops its result.
    private int _refreshVersion;

    private void MusicFlyoutClosed(object sender, WindowEventArgs e)
    {
        _musicFlyout = null;
        _flyoutClosedAt = DateTimeOffset.UtcNow;
    }

    public FrameworkElement Initialize(ModuleContext context)
    {
        _bugFixer = DispatcherQueue.GetForCurrentThread();
        _titleProgressBrush = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0.5),
            EndPoint = new Windows.Foundation.Point(1, 0.5),
        };

        _titleProgressBrush.GradientStops.Add(new GradientStop
        {
            Color = SteelBlue,
            Offset = 0
        });
         _titleProgressBrush.GradientStops.Add(new GradientStop
        {
            Color = SteelBlue,
            Offset = 0
        });
         _titleProgressBrush.GradientStops.Add(new GradientStop
        {
            Color = MediumSpringGreen,
            Offset = 0
        });
         _titleProgressBrush.GradientStops.Add(new GradientStop
        {
            Color = MediumSpringGreen,
            Offset = 1
        });

        _titleText = new TextBlock
        {
            Text = "Nothing playing",
            Foreground = _titleProgressBrush,
        };
        _artistText = new TextBlock
        {
            Text = "",
            Foreground = _titleProgressBrush,
        };

        _albumArt = new Image
        {
            Width = 40,
            Height = 40,
            Stretch = Stretch.UniformToFill,
        };


        var albumContainer = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(5),
            Child = _albumArt,
            Margin = new Thickness(0, 0, 10, 0),
        };
        var textPanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
        };

        textPanel.Children.Add(_titleText);
        textPanel.Children.Add(_artistText);
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        panel.Children.Add(albumContainer);
        panel.Children.Add(textPanel);

        panel.Tapped += (_, _) =>
        {
            // Pressing the bar deactivates (and closes) an open flyout before Tapped fires;
            // without this the same click would reopen it.
            if (DateTimeOffset.UtcNow - _flyoutClosedAt < TimeSpan.FromMilliseconds(300))
                return;

            try
            {
                if (_musicFlyout == null)
                {
                    _musicFlyout = LyricsWebWindow.IsAvailable()
                        ? new LyricsWebWindow(_currentSession, panel)
                        : new MusicPlayerWindow(_currentSession, panel);
                    _musicFlyout.Closed += MusicFlyoutClosed;
                }
                _musicFlyout.Activate();
            }
            catch (Exception ex)
            {
                Logger.Log($"[Music] Flyout failed: {ex.Message}");
                _musicFlyout = null;
            }
        };

        return panel;
    }

    public void OnEnabled()
    {
        if (_disposed)
            return;

        _enabled = true;
        _ = InitializeMediaSessionAsync();
    }

    public void OnDisabled()
    {
        if (_disposed)
            return;

        _enabled = false;
        Detach();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _enabled = false;
        Detach();
        _disposed = true;
    }

    private void Detach()
    {
        if (_sessionManager != null)
        {
            _sessionManager.SessionsChanged -= OnSessionsChanged;
            _sessionManager.CurrentSessionChanged -= OnCurrentSessionChanged;
        }
        UnsubscribeFromSession(_currentSession);
        _currentSession = null;
        _refreshVersion++;
        _progTimer?.Stop();
        _musicFlyout?.Close();
        _musicFlyout = null;
    }

    private void SubscribeToSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (session == null)
            return;
        session.MediaPropertiesChanged += OnMediaPropertiesChanged;
        session.PlaybackInfoChanged += OnPlaybackInfoChanged;
        session.TimelinePropertiesChanged += OnTimelinePropertiesChanged;
    }

    private void UnsubscribeFromSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (session == null)
            return;
        session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
        session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
        session.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
    }

    private async Task InitializeMediaSessionAsync()
    {
        try
        {
            _sessionManager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        }
        catch (Exception ex)
        {
            Logger.Log($"[Music] Media session manager unavailable: {ex.Message}");
        }

        if (_sessionManager == null || !_enabled)
        {
            if (_sessionManager == null)
                _titleText?.Text = "Media controls unavailable";
            return;
        }

        _sessionManager.SessionsChanged -= OnSessionsChanged;
        _sessionManager.SessionsChanged += OnSessionsChanged;
        _sessionManager.CurrentSessionChanged -= OnCurrentSessionChanged;
        _sessionManager.CurrentSessionChanged += OnCurrentSessionChanged;
        SwitchSession();
    }

    // SessionsChanged fires on add/remove; CurrentSessionChanged fires when Windows picks a different player.
    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
        => _bugFixer?.TryEnqueue(SwitchSession);

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
        => _bugFixer?.TryEnqueue(SwitchSession);

    // UI thread only.
    private void SwitchSession()
    {
        if (!_enabled || _sessionManager == null)
            return;

        GlobalSystemMediaTransportControlsSession? newSession;
        try
        {
            newSession = _sessionManager.GetCurrentSession();
        }
        catch (Exception ex)
        {
            Logger.Log($"[Music] GetCurrentSession failed: {ex.Message}");
            newSession = null;
        }

        if (!ReferenceEquals(newSession, _currentSession))
        {
            UnsubscribeFromSession(_currentSession);
            _currentSession = newSession;
            SubscribeToSession(_currentSession);
            (_musicFlyout as IMusicFlyout)?.UpdateSession(_currentSession);
        }

        _ = RefreshAsync();
    }

    // Session events arrive on a thread-pool thread: hop to the UI thread before touching state.
    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
        => _bugFixer?.TryEnqueue(() => _ = RefreshAsync());

    private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
        => _bugFixer?.TryEnqueue(UpdateProgress);

    private void OnTimelinePropertiesChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
        => _bugFixer?.TryEnqueue(UpdateProgress);

    // UI thread only. Never throws.
    private async Task RefreshAsync()
    {
        int version = ++_refreshVersion;
        var session = _currentSession;

        try
        {
            if (session == null)
            {
                _titleText?.Text = "Nothing playing";
                _artistText?.Text = "";
                _albumArt?.Source = null;
                _progTimer?.Stop();
                SetProgress(0);
                return;
            }

            var properties = await session.TryGetMediaPropertiesAsync();
            if (version != _refreshVersion || properties == null)
                return;

            _titleText?.Text = string.IsNullOrWhiteSpace(properties.Title) ? "Unknown title" : properties.Title;
            _artistText?.Text = properties.Artist ?? "";
            UpdateProgress();

            if (properties.Thumbnail == null)
            {
                _albumArt?.Source = null;
                return;
            }

            using var stream = await properties.Thumbnail.OpenReadAsync();
            if (version != _refreshVersion)
                return;
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            if (version == _refreshVersion)
                _albumArt?.Source = bitmap;
        }
        catch (Exception ex)
        {
            // The session can close mid-call during track changes; the next event refreshes again.
            Logger.Log($"[Music] Refresh failed: {ex.Message}");
        }
    }

    // UI thread only. Restarts the title gradient from the current position; runs only while playing.
    private void UpdateProgress()
    {
        _progTimer?.Stop();
        var session = _currentSession;
        if (session == null || _titleProgressBrush == null)
            return;

        try
        {
            var timeline = session.GetTimelineProperties();
            bool playing = session.GetPlaybackInfo().PlaybackStatus ==
                GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

            var duration = timeline.EndTime - timeline.StartTime;
            if (duration <= TimeSpan.Zero)
            {
                SetProgress(0);
                return;
            }

            var position = timeline.Position;
            if (playing && timeline.LastUpdatedTime != default)
            {
                var sinceUpdate = DateTimeOffset.UtcNow - timeline.LastUpdatedTime;
                if (sinceUpdate > TimeSpan.Zero && sinceUpdate < TimeSpan.FromSeconds(10))
                    position += sinceUpdate;
            }

            double progress = Math.Clamp(position.TotalSeconds / duration.TotalSeconds, 0, 1);
            SetProgress(progress);

            if (!playing || position >= duration)
                return;

            // A dependent (UI-thread) animation would redraw the text ~60x/s for the whole song;
            // the gradient moves ~0.5%/s, so stepping it twice a second looks the same.
            _progAnchor = DateTimeOffset.UtcNow - position;
            _progDuration = duration;
            _progTimer ??= CreateProgressTimer();
            _progTimer?.Start();
        }
        catch (Exception ex)
        {
            Logger.Log($"[Music] Progress update failed: {ex.Message}");
        }
    }

    private DispatcherQueueTimer? CreateProgressTimer()
    {
        var timer = _bugFixer?.CreateTimer();
        if (timer == null)
            return null;
        timer.Interval = TimeSpan.FromMilliseconds(500);
        timer.Tick += (_, _) =>
        {
            double progress = (DateTimeOffset.UtcNow - _progAnchor).TotalSeconds / _progDuration.TotalSeconds;
            SetProgress(Math.Clamp(progress, 0, 1));
            if (progress >= 1)
                timer.Stop();
        };
        return timer;
    }

    private void SetProgress(double progress)
    {
        if (_titleProgressBrush == null)
            return;
        _titleProgressBrush.GradientStops[1].Offset = progress;
        _titleProgressBrush.GradientStops[2].Offset = progress;
    }
}
