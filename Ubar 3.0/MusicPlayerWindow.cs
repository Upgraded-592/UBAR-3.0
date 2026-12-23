using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Net.Http.Headers;
using System.Net.Http;
using Windows.Media.Control;
using Windows.Media;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Windowing;
using Microsoft.UI.Dispatching;
using static Microsoft.UI.Colors;

namespace Ubar3;

/// <summary>What MusicModule needs from whichever music flyout it opened.</summary>
internal interface IMusicFlyout
{
    void UpdateSession(GlobalSystemMediaTransportControlsSession? session);
}

public sealed class MusicPlayerWindow : Window, IMusicFlyout
{
    private Image? _albumArt;
    private TextBlock? _titleText;
    private TextBlock? _artistText;
    private Button? _preSong = null!;
    private Button? _nextSong = null!;
    private Button? _playSong = null!;
    private Button? _repeat = null!;
    private Button? _shuffle = null!;
    private MediaPlaybackAutoRepeatMode _repeatMode;
    private Slider? _progressBar;
    private RichTextBlock? _lyricsText;
    private TextBlock? _lyricsAttribution;
    private GlobalSystemMediaTransportControlsSession? _currentSession;
    private FrameworkElement _musicWidget;
    private bool _isDrifting;
    private DispatcherQueueTimer? _progTimer;

    // How the hell does chatgpt keep track of this shit.

    private readonly List<KaraokeWord> _karWords = new();
    private DispatcherQueueTimer? _karTimer;
    private readonly List<Run> _displayedLineRuns = new();
    private readonly List<int> _displayedLineWordIndices = new();
    private SolidColorBrush? _activeKaraokeBrush;
    private SolidColorBrush? _inactiveKaraokeBrush;
    private int _displayedLineIndex = -1;
    private int _lastDisplayedWordIndex = -2;
    private string? _lastTrackKey;
    private string? _lyricsLoadedTrackKey;
    private string? _lyricsLoadingTrackKey;
    private bool _metadataUpdateInProgress;
    private bool _metadataDirty;
    private bool _isClosed;
    private int _lastSungCount = -1;
    private System.Threading.CancellationTokenSource? _lyricsCts;
    // Refreshed by the 250 ms tick and session events; the karaoke tick reads only these.
    private GlobalSystemMediaTransportControlsSessionTimelineProperties? _cachedTimeline;
    private bool _cachedPlaying;
    private readonly LyricsProviderManager _lyricsProviderManager = new();

    public MusicPlayerWindow(
        GlobalSystemMediaTransportControlsSession? currentSession, FrameworkElement musicWidget)
    {
        _currentSession = currentSession;
        _musicWidget = musicWidget;
        _activeKaraokeBrush = new SolidColorBrush(LimeGreen);
        _inactiveKaraokeBrush = new SolidColorBrush(White);

        PlaceBelow(this, _musicWidget, 650, 325);
        Title = "Music Player";

        Activated += MusicPlayerWindow_Activated;
        Closed += MusicPlayerWindow_Closed;

        Content = BuildContent();
        SubscribeToSession(_currentSession);
        UpdateUI();
        StartKaraokeTimer();

        // The slider only needs a few updates a second. This tick is also what refreshes the
        // cached timeline the 33 ms karaoke tick extrapolates from, so that tick makes no WinRT calls.
        _progTimer = DispatcherQueue.GetForCurrentThread()?.CreateTimer();
        if (_progTimer != null)
        {
            _progTimer.Interval = TimeSpan.FromMilliseconds(250);
            _progTimer.Tick += (_, _) => UpdateProgressDisplay();
            _progTimer.Start();
        }
    }

    /// <summary>
    /// Borderless, always-on-top flyout centred under the bar widget, kept inside the work area.
    /// Size is in DIPs.
    /// </summary>
    internal static void PlaceBelow(Window window, FrameworkElement widget, double widthDip, double heightDip)
    {
        // TransformToVisual gives DIPs relative to the bar's client area; AppWindow.Move/Resize
        // take physical screen pixels. Scale by the bar's DPI and add the bar window's screen origin.
        var point = widget.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
        var xamlRoot = widget.XamlRoot;
        double scale = xamlRoot?.RasterizationScale ?? 1.0;
        var barOrigin = new Windows.Graphics.PointInt32(0, 0);
        if (xamlRoot?.ContentIslandEnvironment is { } island)
            barOrigin = AppWindow.GetFromWindowId(island.AppWindowId)?.Position ?? barOrigin;

        int centerX = barOrigin.X + (int)((point.X + widget.ActualWidth / 2) * scale);
        int top = barOrigin.Y + (int)((point.Y + widget.ActualHeight + 10) * scale);

        var work = DisplayArea.GetFromPoint(new Windows.Graphics.PointInt32(centerX, top), DisplayAreaFallback.Nearest).WorkArea;
        int width = Math.Min((int)Math.Round(widthDip * scale), work.Width);
        int height = Math.Min((int)Math.Round(heightDip * scale), work.Y + work.Height - top);
        int x = Math.Max(work.X, Math.Min(centerX - width / 2, work.X + work.Width - width));

        window.AppWindow.Move(new Windows.Graphics.PointInt32(x, top));

        var presenter = window.AppWindow.Presenter as OverlappedPresenter;
        presenter?.IsAlwaysOnTop = true;
        presenter?.SetBorderAndTitleBar(false, false);
        presenter?.IsResizable = false;
        presenter?.IsMaximizable = false;
        presenter?.IsMinimizable = false;

        window.AppWindow.Resize(new Windows.Graphics.SizeInt32(width, height));
    }

    private void MusicPlayerWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated && !_isClosed)
        {
            Close();
        }

    }

    private void MusicPlayerWindow_Closed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        _progTimer?.Stop();
        _progTimer = null;

        _karTimer?.Stop();
        _karTimer = null;

        _lyricsCts?.Cancel();
        _lyricsCts = null;

        UnsubscribeFromSession(_currentSession);
        _currentSession = null;
    }

    public void UpdateSession(GlobalSystemMediaTransportControlsSession? newSession)
    {
        if (ReferenceEquals(_currentSession, newSession))
            return;

        UnsubscribeFromSession(_currentSession);
        _currentSession = newSession;
        _cachedTimeline = null;
        _lastTrackKey = null;
        _displayedLineIndex = -1;
        _lastDisplayedWordIndex = -2;
        SubscribeToSession(_currentSession);
        UpdateUI();
        UpdateKaraokeDisplay();
    }

    private void SubscribeToSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (session != null)
        {
            session.MediaPropertiesChanged += OnMediaPropertiesChanged;
            session.TimelinePropertiesChanged += OnTimelinePropertiesChanged;
            session.PlaybackInfoChanged += OnPlaybackInfoChanged;
        }
    }

    private void UnsubscribeFromSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (session != null)
        {
            session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            session.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
            session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
        }
    }

    private void OnMediaPropertiesChanged(
        GlobalSystemMediaTransportControlsSession sender,
        MediaPropertiesChangedEventArgs args)
    {
        DispatcherQueue.TryEnqueue(() => _ = UpdateUIAsync());
    }

    private void OnTimelinePropertiesChanged(
        GlobalSystemMediaTransportControlsSession sender,
        TimelinePropertiesChangedEventArgs args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            UpdateProgressDisplay();
            UpdateKaraokeDisplay();
        });
    }

    private void OnPlaybackInfoChanged(
        GlobalSystemMediaTransportControlsSession sender,
        PlaybackInfoChangedEventArgs args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            UpdateProgressDisplay();
            UpdateKaraokeDisplay();
            buttonContentSet();
        });
    }

    private void UpdateUI()
    {
        _ = UpdateUIAsync();
        UpdateProgressDisplay();
        buttonContentSet();
    }

    // Re-reads the session timeline and play state into the cache. Never throws.
    private void RefreshTimelineCache()
    {
        try
        {
            var session = _currentSession;
            if (session == null)
            {
                _cachedTimeline = null;
                return;
            }
            _cachedTimeline = session.GetTimelineProperties();
            _cachedPlaying = session.GetPlaybackInfo().PlaybackStatus ==
                GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        }
        catch (Exception ex)
        {
            // The media session can disappear while Windows is changing tracks.
            Logger.Log($"[MusicPlayer] Timeline read failed: {ex.Message}");
            _cachedTimeline = null;
        }
    }

    private void UpdateProgressDisplay() //just because its there, i added other things :)
    {
        if (_isClosed)
            return;

        RefreshTimelineCache();

        var timeline = _cachedTimeline;
        if (_progressBar == null || _isDrifting || timeline == null || timeline.EndTime <= TimeSpan.Zero)
            return;

        var position = GetPlaybackPosition();
        _progressBar.Value = Math.Clamp(position.TotalSeconds / timeline.EndTime.TotalSeconds * 100.0, 0, 100);
    }

    private async Task UpdateUIAsync()
    {
        var session = _currentSession;
        if (_isClosed || session == null)
            return;

        // A second MediaPropertiesChanged during the awaits below (Spotify sends title, then art)
        // must not be lost: mark it and run once more when this pass finishes.
        if (_metadataUpdateInProgress)
        {
            _metadataDirty = true;
            return;
        }

        _metadataUpdateInProgress = true;
        _metadataDirty = false;
        try
        {
            var properties = await session.TryGetMediaPropertiesAsync();
            if (properties == null || _isClosed || !ReferenceEquals(session, _currentSession))
                return;

            string trackKey = $"{properties.Title}\u001F{properties.Artist}";
            bool trackChanged = _lastTrackKey != trackKey;
            _lastTrackKey = trackKey;

            if (trackChanged)
            {
                _displayedLineIndex = -1;
                _lastDisplayedWordIndex = -2;
                _displayedLineRuns.Clear();
                _displayedLineWordIndices.Clear();

                _karWords.Clear();

                if (_lyricsText != null)
                {
                    _lyricsText.Blocks.Clear();

                    _lyricsText.Blocks.Add(new Paragraph
                    {
                        Inlines =
                        {
                            new Run
                            {
                                Text = "Finding lyrics...",
                                Foreground = new SolidColorBrush(White)
                            }
                        }
                    });
                }

                _lyricsLoadedTrackKey = null;
                _lyricsCts?.Cancel();
                _lyricsCts = null;
                _lyricsLoadingTrackKey = null;
                if (_lyricsAttribution != null)
                    _lyricsAttribution.Text = "";

                if (string.IsNullOrWhiteSpace(properties.Title) || string.IsNullOrWhiteSpace(properties.Artist))
                    ShowLyricsMessage("No lyrics: this player does not report a title and artist.");
            }

            if (trackChanged &&
                !string.IsNullOrWhiteSpace(properties.Title) &&
                !string.IsNullOrWhiteSpace(properties.Artist))
            {
                _lyricsLoadingTrackKey = trackKey;
                _lyricsCts = new System.Threading.CancellationTokenSource();

                _ = LoadLyricsForTrackAsync(
                    properties.Title,
                    properties.Artist,
                    properties.AlbumTitle ?? string.Empty,
                    trackKey,
                    _lyricsCts.Token);
            }

            if (_titleText != null)
                _titleText.Text = string.IsNullOrWhiteSpace(properties.Title) ? "Nothing playing" : properties.Title;

            if (_artistText != null)
                _artistText.Text = properties.Artist ?? "";

            if (_albumArt != null && properties.Thumbnail != null)
            {
                using var stream = await properties.Thumbnail.OpenReadAsync();
                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(stream);
                if (!_isClosed && ReferenceEquals(session, _currentSession) && _albumArt != null)
                    _albumArt.Source = bitmap;
            }
            else if (_albumArt != null)
            {
                _albumArt.Source = null;
            }

            buttonContentSet();
            UpdateProgressDisplay();
            UpdateKaraokeDisplay();
        }
        catch (Exception ex)
        {
            // Media sessions can disappear during track changes; the next event retries. You found the secret PISSFISH
            Logger.Log($"[MusicPlayer] Metadata update failed: {ex.Message}");
        }
        finally
        {
            _metadataUpdateInProgress = false;
        }

        if (_metadataDirty && !_isClosed)
            _ = UpdateUIAsync();
    }

    private void ShowLyricsMessage(string message)
    {
        _karWords.Clear();
        _displayedLineRuns.Clear();
        _displayedLineWordIndices.Clear();
        _displayedLineIndex = -1;
        _lastDisplayedWordIndex = -2;
        if (_lyricsText == null)
            return;
        _lyricsText.Blocks.Clear();
        _lyricsText.Blocks.Add(new Paragraph
        {
            Inlines = { new Run { Text = message, Foreground = _inactiveKaraokeBrush } }
        });
    }


    private async Task LoadLyricsForTrackAsync(
        string title,
        string artist,
        string albumTitle,
        string trackKey,
        System.Threading.CancellationToken cancellationToken)
    {
        try
        {
            // Debounces rapid skips, and lets the player publish the new track's length:
            // at the metadata event the timeline can still hold the previous track's EndTime.
            await Task.Delay(600, cancellationToken);
            RefreshTimelineCache();
            double? durationSeconds = _cachedTimeline is { } t && t.EndTime > TimeSpan.Zero
                ? t.EndTime.TotalSeconds
                : null;

            var candidate = await _lyricsProviderManager.GetLyricsAsync(
                title,
                artist,
                albumTitle,
                durationSeconds: durationSeconds,
                cancellationToken: cancellationToken);

            if (_isClosed || _lastTrackKey != trackKey)
                return;

            _karWords.Clear();

            if (candidate?.IsUsable == true &&
                candidate.SyncLevel != LyricsSyncLevel.Static)
            {
                _karWords.AddRange(candidate.Words);

                _lyricsLoadedTrackKey = trackKey;

                if (_lyricsAttribution != null)
                    _lyricsAttribution.Text = candidate.Attribution;
            }

            else
            {
                ShowLyricsMessage(candidate?.SyncLevel == LyricsSyncLevel.Static
                    ? "Plain lyrics found, but synchronization is unavailable."
                    : "No synchronized lyrics found.");

                if (_lyricsAttribution != null)
                {
                    _lyricsAttribution.Text = candidate == null
                        ? "No source had lyrics for this track."
                        : candidate.SyncLevel == LyricsSyncLevel.Static
                            ? "Only unsynced lyrics exist. You can submit synced ones to Better Lyrics Unison or Spicy Lyrics."
                            : candidate.Attribution;
                }
            }


            _displayedLineIndex = -1;
            _lastDisplayedWordIndex = -2;
            _lastSungCount = -1;

            UpdateKaraokeDisplay();
        }
        catch (OperationCanceledException)
        {
            // Track changed or window closed; the newer load owns the display.
        }
        catch (Exception ex)
        {
            Logger.Log($"[MusicPlayer] Lyrics load failed: {ex.Message}");
            if (!_isClosed && _lastTrackKey == trackKey)
                ShowLyricsMessage("No synchronized lyrics found.");
        }
        finally
        {
            if (_lyricsLoadingTrackKey == trackKey)
                _lyricsLoadingTrackKey = null;
        }
    }
    // GSMTC's timeline position is a snapshot. While playing, estimate the current
    // position from LastUpdatedTime instead of repeatedly reading a stale snapshot.
    private TimeSpan GetPlaybackPosition()
    {
        var timeline = _cachedTimeline;
        if (timeline == null)
            return TimeSpan.Zero;

        try
        {
            TimeSpan position = timeline.Position;

            if (_cachedPlaying &&
                timeline.LastUpdatedTime != default)
            {
                var sinceUpdate = DateTimeOffset.UtcNow - timeline.LastUpdatedTime;
                if (sinceUpdate > TimeSpan.Zero && sinceUpdate < TimeSpan.FromSeconds(10))
                    position += sinceUpdate;
            }

            if (position < TimeSpan.Zero)
                position = TimeSpan.Zero;
            if (timeline.EndTime > TimeSpan.Zero && position > timeline.EndTime)
                position = timeline.EndTime;

            return position;
        }
        catch
        {
            return TimeSpan.Zero;
        }
    }

    public sealed class KaraokeWord
    {
        public string Text { get; set; } = "";
        public double StartTime { get; set; }
        public double EndTime { get; set; }
        public int LineIndex { get; set; }
        public bool IsPartOfWord { get; set; }
        // 0 = single singer; 1 = left, 2 = right, 3 = centre (duets/trios).
        public int Singer { get; set; }
        // Backing vocal (Spicy "Background", TTML ttm:role="x-bg").
        public bool IsBackground { get; set; }
    }

    private int FindActiveKaraokeWord(double elapsedSeconds)
    {
        // Search backwards so the newest word wins if timestamps overlap slightly.
        for (int i = _karWords.Count - 1; i >= 0; i--)
        {
            var word = _karWords[i];
            if (elapsedSeconds >= word.StartTime && elapsedSeconds < word.EndTime)
                return i;
        }

        return -1;
    }

    private int FindKaraokeLine(double elapsedSeconds, int activeWordIndex)
    {
        if (activeWordIndex >= 0)
            return _karWords[activeWordIndex].LineIndex;

        // During a gap between lines, keep the most recently started line visible.
        for (int i = _karWords.Count - 1; i >= 0; i--)
        {
            if (_karWords[i].StartTime <= elapsedSeconds)
                return _karWords[i].LineIndex;
        }

        return -1;
    }

    private void UpdateKaraokeDisplay()
    {
        if (_isClosed || _karWords.Count == 0 || _lyricsText == null)
            return;

        double elapsedSeconds = GetPlaybackPosition().TotalSeconds;
        int activeWordIndex = FindActiveKaraokeWord(elapsedSeconds);
        int activeLineIndex = FindKaraokeLine(elapsedSeconds, activeWordIndex);

        if (activeLineIndex < 0)
        {
            // Seeked back before the first lyric: drop the line that was showing.
            if (_displayedLineIndex >= 0)
            {
                _lyricsText.Blocks.Clear();
                _displayedLineRuns.Clear();
                _displayedLineWordIndices.Clear();
                _displayedLineIndex = -1;
                _lastSungCount = -1;
            }
            return;
        }

        if (activeLineIndex != _displayedLineIndex)
            BuildDisplayedLine(activeLineIndex);

        // Words already started stay lit (progressive fill). Only touch foregrounds
        // when that count changes; do not rebuild the RichTextBlock every tick.
        int sungCount = 0;
        for (int i = 0; i < _displayedLineWordIndices.Count; i++)
        {
            if (_karWords[_displayedLineWordIndices[i]].StartTime <= elapsedSeconds)
                sungCount++;
        }

        if (sungCount == _lastSungCount)
            return;

        _lastSungCount = sungCount;
        _lastDisplayedWordIndex = activeWordIndex;
        for (int i = 0; i < _displayedLineRuns.Count; i++)
        {
            bool sung = _karWords[_displayedLineWordIndices[i]].StartTime <= elapsedSeconds;
            _displayedLineRuns[i].Foreground = sung
                ? _activeKaraokeBrush
                : _inactiveKaraokeBrush;
        }
    }

    private void BuildDisplayedLine(int lineIndex)
    {
        if (_lyricsText == null)
            return;

        var paragraph = new Paragraph();
        _displayedLineRuns.Clear();
        _displayedLineWordIndices.Clear();

        for (int i = 0; i < _karWords.Count; i++)
        {
            if (_karWords[i].LineIndex != lineIndex)
                continue;

            var run = new Run
            {
                Text = _karWords[i].Text + 
                        (_karWords[i].IsPartOfWord ? "" : " "),
                Foreground = _inactiveKaraokeBrush ?? new SolidColorBrush(White)
            };
            paragraph.Inlines.Add(run);
            _displayedLineRuns.Add(run);
            _displayedLineWordIndices.Add(i);
        }

        _lyricsText.Blocks.Clear();
        _lyricsText.Blocks.Add(paragraph);
        _displayedLineIndex = lineIndex;
        _lastDisplayedWordIndex = -2; // Force active colour to be applied to the new line.
        _lastSungCount = -1;
    }

    private void StartKaraokeTimer()
    {
        _karTimer = DispatcherQueue.GetForCurrentThread()?.CreateTimer();
        if (_karTimer == null)
            return;

        // 30 FPS is smooth enough for highlighting, without hammering the UI thread.
        // Playback time is interpolated from the cached media timeline, not inferred from ticks.
        _karTimer.Interval = TimeSpan.FromMilliseconds(33);
        _karTimer.Tick += (_, _) => UpdateKaraokeDisplay();
        _karTimer.Start();
    }



    private UIElement BuildContent() //we are unity
    {
        _albumArt = new Image
        {
            Width = 180,
            Height = 180,
            Stretch = Stretch.UniformToFill,
        };

        _titleText = new TextBlock
        {
            Text = "Title",
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Left,
            MaxWidth = 200,
            FontSize = 18,
            Margin = new Thickness(0, 0, 0, 5)
        };

        _artistText = new TextBlock
        {
            Text = "Artist",
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Right,
            MaxWidth = 200,
            FontSize = 18,
            Margin = new Thickness(0, 0, 0, 10)
        };

//----------------------BUTTON CREATION----------------------\\

        _playSong = new Button
        { 
            Content = "Loading...",
            Width = 40,
            Height = 40,
            Background = new SolidColorBrush(Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
        };
        
        _preSong = new Button
        {
            Content = "<<",
            Width = 40,
            Height = 40,
            Background = new SolidColorBrush(Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
        };

        _nextSong = new Button{
            Content = ">>",
            Width = 40,
            Height = 40,
            Background = new SolidColorBrush(Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
        };

        _repeat = new Button{
            Content = "Loading...",
            Width = 40,
            Height = 40,
            Background = new SolidColorBrush(Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
        };

        _shuffle = new Button{
            Content = "Loading...",
            Width = 40,
            Height = 40,
            Background = new SolidColorBrush(Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
        };

//---------------------------------BUTTON ACTIONS-----------------------------\\

        _playSong.Click += (_, _) => RunSessionAction("play/pause", s => s.TryTogglePlayPauseAsync().AsTask());

        _preSong.Click += (_, _) => RunSessionAction("previous", s => s.TrySkipPreviousAsync().AsTask());

        _nextSong.Click += (_, _) => RunSessionAction("next", s => s.TrySkipNextAsync().AsTask());

        _repeat.Click += (_, _) => RunSessionAction("repeat", s =>
        {
            _repeatMode = s.GetPlaybackInfo().AutoRepeatMode ?? MediaPlaybackAutoRepeatMode.None;
            var next = _repeatMode switch
            {
                MediaPlaybackAutoRepeatMode.None => MediaPlaybackAutoRepeatMode.List,
                MediaPlaybackAutoRepeatMode.List => MediaPlaybackAutoRepeatMode.Track,
                _ => MediaPlaybackAutoRepeatMode.None,
            };
            return s.TryChangeAutoRepeatModeAsync(next).AsTask();
        });

        _shuffle.Click += (_, _) => RunSessionAction("shuffle", s =>
            s.TryChangeShuffleActiveAsync(!(s.GetPlaybackInfo().IsShuffleActive ?? false)).AsTask());

        _progressBar = new Slider
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Height = 50
        };

        _progressBar.AddHandler(
            UIElement.PointerReleasedEvent,
            new PointerEventHandler((_, _) =>
            {
                _isDrifting = false;
                double percent = _progressBar.Value;
                RunSessionAction("seek", s =>
                {
                    var timeline = s.GetTimelineProperties();
                    if (timeline.EndTime.TotalSeconds <= 0)
                        return Task.CompletedTask;
                    var newPosition = TimeSpan.FromSeconds(percent / 100.0 * timeline.EndTime.TotalSeconds);
                    return s.TryChangePlaybackPositionAsync(newPosition.Ticks).AsTask();
                });
            }),
            true
        );
        _progressBar.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler((_, _) =>
            {
                _isDrifting = true;
            }),
            true
        );
        // A drag can end without PointerReleased (capture stolen, cancelled); never leave the slider frozen.
        _progressBar.PointerCaptureLost += (_, _) => _isDrifting = false;
        _progressBar.PointerCanceled += (_, _) => _isDrifting = false;

        _lyricsText = new RichTextBlock
        {
            FontSize = 16,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Width = 350,
            // Fixed height so a one-line lyric followed by a two-line one does not shift the controls.
            Height = 110,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 12, 0, 8),
            TextIndent = 0,
            Blocks =
            {
                new Paragraph
                {
                    Inlines =
                    {
                        new Run
                        {
                            Text = "No lyrics yet",
                            Foreground = new SolidColorBrush(White)
                        }
                    }
                }
            }
        };
        _lyricsAttribution = new TextBlock
        {
            Text = "",
            FontSize = 10, 
            Opacity = 0.7,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,            
        };
//---------------------------------LAYOUT----------------------------------\\

        var albumPanel = new Border
        {
            Width = 180,
            Height = 180,
            CornerRadius = new CornerRadius(10),
            Child = _albumArt,
            Margin = new Thickness(0, 0, 25, 25)
        };

        var lyricsPanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Children = 
            {
                _lyricsText,
                _lyricsAttribution
            }
        };

        var progPanel = new StackPanel {
            Orientation = Orientation.Vertical,
            Children = {
                _progressBar
            }
        };

        var topPanel = new StackPanel {
            Orientation = Orientation.Horizontal,
            Children = {
                albumPanel,
                lyricsPanel
            }
        };
        
        var controlPanel = new StackPanel {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(5, 0, 5, 0),
            Children = {
                _repeat,
                _preSong,
                _playSong,
                _nextSong,
                _shuffle,
            }
        };

        var midPanel = new StackPanel {
            Orientation = Orientation.Horizontal,
            Children = {
                _titleText,
                controlPanel,
                _artistText
            }
        };

        var mainPanel = new StackPanel {
            Orientation = Orientation.Vertical,
            Children = {
                topPanel,
                midPanel, 
                progPanel
            }
        };

        return new Border
        {
            Padding = new Thickness(20),
            Child = new StackPanel{
                Orientation = Orientation.Vertical,
                Children = 
                {
                    mainPanel
                }
            }
        };
    }
    // Runs a media command; the session can close mid-call, which must not crash the bar.
    private async void RunSessionAction(string name, Func<GlobalSystemMediaTransportControlsSession, Task> action)
    {
        var session = _currentSession;
        if (session == null)
            return;
        try
        {
            await action(session);
        }
        catch (Exception ex)
        {
            Logger.Log($"[MusicPlayer] {name} failed: {ex.Message}");
        }
    }

    // Called on PlaybackInfoChanged and metadata refresh, not per tick.
    private void buttonContentSet(){

        if (_currentSession == null)
            return;

        if (_shuffle == null)
            return;

        if (_repeat == null)
            return;

        if (_playSong == null)
            return;

        GlobalSystemMediaTransportControlsSessionPlaybackInfo playbackInfo;
        try
        {
            playbackInfo = _currentSession.GetPlaybackInfo();
        }
        catch (Exception ex)
        {
            Logger.Log($"[MusicPlayer] Playback info read failed: {ex.Message}");
            return;
        }
        _repeatMode = playbackInfo.AutoRepeatMode
            ?? MediaPlaybackAutoRepeatMode.None;

        if (playbackInfo.IsShuffleActive == true) {
            _shuffle.Content = "↳↰";
        }
        else {
            _shuffle.Content = "⇉";
        }


        if (_repeatMode == MediaPlaybackAutoRepeatMode.None){ 
            _repeat.Content = "⦸";
            }
        else if (_repeatMode == MediaPlaybackAutoRepeatMode.List){
            _repeat.Content = "↻";
            }
        else{
            _repeat.Content = "↻¹";
        }
        

        if (playbackInfo.PlaybackStatus == 
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
        {
            _playSong.Content = "||";
        }
        else
        {
            _playSong.Content = "▶";
        }
    }
}