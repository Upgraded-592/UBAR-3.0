using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Ubar3;

/// <summary>
/// Music flyout that hosts the Upgraded Lyrics player (Lyrics\upgraded-lyrics.js, a Spicetify
/// extension) in WebView2. Lyrics\ubar-shim.js stands in for the Spicetify APIs; this class feeds
/// it from the Windows media session, runs its player commands, answers its "C# server" lyrics
/// requests with UBAR's own LyricsProviderManager, and streams the output's loudness and notes for the music reactions.
/// </summary>
public sealed class LyricsWebWindow : Window, IMusicFlyout
{
    private const string Origin = "https://ubar.upgraded592"; // not a website: UBAR answers it itself
    private static readonly string ContentFolder = Path.Combine(AppContext.BaseDirectory, "Lyrics");

    // Only these files are served; nothing else on disk is reachable from the page.
    private static readonly (string Path, string File, string Type)[] StaticFiles =
    {
        ("/index.html", "index.html", "text/html; charset=utf-8"),
        ("/ubar-shim.js", "ubar-shim.js", "text/javascript; charset=utf-8"),
        ("/upgraded-lyrics.js", "upgraded-lyrics.js", "text/javascript; charset=utf-8"),
    };

    // /proxy: the player's CosmosAsync fallback for lyrics sites that send no CORS header.
    // https only, these hosts only, no redirects (a redirect could leave the list), 4 MB cap.
    private static readonly HashSet<string> ProxyHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "api.amll.dev", "api.betterlyrics.org", "unison.betterlyrics.org", "api.lrc.cx", "api.lyrics.ovh",
        "api.spicylyrics.org", "lrclib.net", "c.y.qq.com", "u.y.qq.com", "y.qq.com",
        "krcs.kugou.com", "lyrics.kugou.com", "songsearch.kugou.com", "m.kuwo.cn", "www.kuwo.cn", "newlyric.kuwo.cn",
    };
    private const int ProxyMaxBytes = 4 * 1024 * 1024;
    private static readonly HttpClient ProxyHttp = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
    })
    { Timeout = TimeSpan.FromSeconds(10) };

    private readonly WebView2 _web = new();
    private readonly LyricsProviderManager _lyrics = new();
    private readonly CancellationTokenSource _closing = new();
    private CoreWebView2Environment? _env;
    private GlobalSystemMediaTransportControlsSession? _session;
    private IAudioMeterInformation? _meter;
    private MusicNotes? _notes;
    private DispatcherQueueTimer? _meterTimer;
    private DispatcherQueueTimer? _metadataDebounce;
    private bool _ready;
    private bool _isClosed;
    private bool _playing;
    private int _pushVersion;
    private float _meterCeiling = 0.05f;
    private string? _coverKey;
    private string _cover = "";

    /// <summary>False when the WebView2 runtime or the player files are missing: use MusicPlayerWindow.</summary>
    public static bool IsAvailable()
    {
        try
        {
            return File.Exists(Path.Combine(ContentFolder, "upgraded-lyrics.js")) &&
                   !string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString());
        }
        catch (Exception ex)
        {
            Logger.Log($"[LyricsWeb] WebView2 unavailable: {ex.Message}");
            return false;
        }
    }

    public LyricsWebWindow(GlobalSystemMediaTransportControlsSession? session, FrameworkElement musicWidget)
    {
        // The player was designed full-screen: give it room, PlaceBelow shrinks it to the work area.
        // 780 high: the player card (art, controls, Sync and Beat sliders) needs about 720.
        MusicPlayerWindow.PlaceBelow(this, musicWidget, 1100, 780);
        Title = "Upgraded Lyrics";
        Content = new Grid { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Black), Children = { _web } };

        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated && !_isClosed)
                Close();
        };
        Closed += OnClosed;

        try { _meter = AudioDevices.GetMeter(AudioDevices.Flow.Render); }
        catch (Exception ex) { Logger.Log($"[LyricsWeb] No output meter: {ex.Message}"); }

        try { _notes = new MusicNotes(); }
        catch (Exception ex) { Logger.Log($"[LyricsWeb] Can't hear the notes: {ex.Message}"); } // the loudness still works

        var queue = DispatcherQueue.GetForCurrentThread();
        _metadataDebounce = queue.CreateTimer();
        _metadataDebounce.Interval = TimeSpan.FromMilliseconds(250); // title and art can arrive as separate events
        _metadataDebounce.IsRepeating = false;
        _metadataDebounce.Tick += (_, _) => _ = PushStateAsync();

        if (_meter != null)
        {
            _meterTimer = queue.CreateTimer();
            _meterTimer.Interval = TimeSpan.FromMilliseconds(33);
            _meterTimer.Tick += (_, _) => PushLoudness();
        }

        UpdateSession(session);
        _ = InitAsync();
    }

    public void UpdateSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (ReferenceEquals(_session, session))
            return;
        if (_session != null)
        {
            _session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            _session.TimelinePropertiesChanged -= OnTimelineChanged;
            _session.PlaybackInfoChanged -= OnPlaybackChanged;
        }
        _session = session;
        if (_session != null)
        {
            _session.MediaPropertiesChanged += OnMediaPropertiesChanged;
            _session.TimelinePropertiesChanged += OnTimelineChanged;
            _session.PlaybackInfoChanged += OnPlaybackChanged;
        }
        _ = PushStateAsync();
    }

    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs e)
        => DispatcherQueue.TryEnqueue(() => { _metadataDebounce?.Stop(); _metadataDebounce?.Start(); });

    private void OnTimelineChanged(GlobalSystemMediaTransportControlsSession s, TimelinePropertiesChangedEventArgs e)
        => DispatcherQueue.TryEnqueue(() => _ = PushStateAsync());

    private void OnPlaybackChanged(GlobalSystemMediaTransportControlsSession s, PlaybackInfoChangedEventArgs e)
        => DispatcherQueue.TryEnqueue(() => _ = PushStateAsync());

    private async Task InitAsync()
    {
        try
        {
            // Explicit data folder: the default (next to the exe) is not writable under Program Files.
            string dataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UBAR", "WebView2");
            _env = await CoreWebView2Environment.CreateWithOptionsAsync(null, dataFolder, new CoreWebView2EnvironmentOptions());
            await _web.EnsureCoreWebView2Async(_env);
            if (_isClosed)
                return;

            var core = _web.CoreWebView2;
#if !DEBUG
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
#endif
            core.Settings.IsStatusBarEnabled = false;
            core.AddWebResourceRequestedFilter($"{Origin}/*", CoreWebView2WebResourceContext.All);
            core.AddWebResourceRequestedFilter($"{LyricsOriginMove.OldOrigin}/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnWebResourceRequested;
            try { await LyricsOriginMove.PrepareAsync(core, dataFolder, Origin); }
            catch (Exception ex) { Logger.Log($"[LyricsWeb] Saved lyrics data not moved, will retry: {ex.Message}"); }
            if (_isClosed)
                return;
            core.WebMessageReceived += OnWebMessageReceived;
            // Links in the player (Unison song/curator pages) open in the browser, never in here.
            core.NavigationStarting += (_, e) =>
            {
                if (e.Uri.StartsWith(Origin + "/", StringComparison.Ordinal))
                    return;
                e.Cancel = true;
                OpenExternal(e.Uri);
            };
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                OpenExternal(e.Uri);
            };
            core.Navigate($"{Origin}/index.html");
        }
        catch (Exception ex)
        {
            Logger.Log($"[LyricsWeb] WebView2 start failed: {ex.Message}");
            if (!_isClosed)
                Close();
        }
    }

    private static void OpenExternal(string uri)
    {
        if (Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps)
            _ = Windows.System.Launcher.LaunchUriAsync(u);
    }

    // ---- page -> UBAR ---------------------------------------------------------------------

    private void OnWebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string cmd;
        long ms = 0;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            cmd = doc.RootElement.GetProperty("cmd").GetString() ?? "";
            if (doc.RootElement.TryGetProperty("ms", out var m) && m.TryGetInt64(out long v))
                ms = v;
        }
        catch (Exception ex)
        {
            Logger.Log($"[LyricsWeb] Bad page message: {ex.Message}");
            return;
        }

        switch (cmd)
        {
            case "ready":
                _ready = true;
                _ = PushStateAsync();
                break;
            case "close":
                if (!_isClosed)
                    Close();
                break;
            case "toggle": RunSessionAction("toggle", s => s.TryTogglePlayPauseAsync().AsTask()); break;
            case "next": RunSessionAction("next", s => s.TrySkipNextAsync().AsTask()); break;
            case "prev": RunSessionAction("prev", s => s.TrySkipPreviousAsync().AsTask()); break;
            case "seek":
                RunSessionAction("seek", s => s.TryChangePlaybackPositionAsync(TimeSpan.FromMilliseconds(ms).Ticks).AsTask());
                break;
        }
    }

    private async void RunSessionAction(string name, Func<GlobalSystemMediaTransportControlsSession, Task<bool>> action)
    {
        var session = _session;
        if (session == null)
            return;
        try
        {
            await action(session);
        }
        catch (Exception ex)
        {
            Logger.Log($"[LyricsWeb] {name} failed: {ex.Message}");
        }
    }

    // ---- UBAR -> page ---------------------------------------------------------------------

    private async Task PushStateAsync()
    {
        if (!_ready || _isClosed)
            return;
        int version = ++_pushVersion;
        var state = new JsonObject { ["type"] = "state", ["meter"] = _meter != null };
        var session = _session;
        try
        {
            if (session != null)
            {
                var props = await session.TryGetMediaPropertiesAsync();
                var timeline = session.GetTimelineProperties();
                _playing = session.GetPlaybackInfo().PlaybackStatus ==
                    GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

                string title = props?.Title ?? "";
                string artist = props?.Artist ?? "";
                string album = props?.AlbumTitle ?? "";
                if (!(session.SourceAppUserModelId ?? "").Contains("Spotify", StringComparison.OrdinalIgnoreCase))
                    (title, artist) = CleanVideoTitle(title, artist); // Spotify's metadata is already clean
                string key = $"{title}\u001F{artist}\u001F{album}";
                if (key != _coverKey && props != null)
                {
                    _cover = await ReadCoverAsync(props.Thumbnail);
                    _coverKey = key;
                }

                state["id"] = TrackId(key);
                state["title"] = title;
                state["artist"] = artist;
                state["album"] = album;
                state["isPaused"] = !_playing;
                state["durationMs"] = (long)timeline.EndTime.TotalMilliseconds;
                state["positionMs"] = (long)timeline.Position.TotalMilliseconds;
                state["updatedAt"] = timeline.LastUpdatedTime.ToUnixTimeMilliseconds();
                state["cover"] = _cover;
            }
            else
            {
                _playing = false;
                state["title"] = "";
                state["isPaused"] = true;
            }
        }
        catch (Exception ex)
        {
            // The session can vanish mid-read while Windows switches tracks; the next event retries.
            Logger.Log($"[LyricsWeb] State read failed: {ex.Message}");
            return;
        }

        // A newer push started while this one awaited: let it win.
        if (version != _pushVersion || _isClosed)
            return;
        _web.CoreWebView2?.PostWebMessageAsJson(state.ToJsonString());

        if (_playing) _meterTimer?.Start();
        else if (_meterTimer?.IsRunning == true)
        {
            _meterTimer.Stop();
            _web.CoreWebView2?.PostWebMessageAsJson("{\"type\":\"loudness\",\"value\":0}");
        }
    }

    private static readonly System.Text.RegularExpressions.Regex VideoTag = new(
        @"\s*[\(\[【][^\)\]】]*\b(official|video|audio|lyrics?|visuali[sz]er|mv|hd|4k|clip)\b[^\)\]】]*[\)\]】]",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private static readonly System.Text.RegularExpressions.Regex Dash = new(@"\s+[-–—]\s+");
    // shortcut: a version word after the dash means "Title - Remastered 2011", not "Artist - Title"; extend the list if a case slips through.
    private static readonly System.Text.RegularExpressions.Regex VersionTag = new(
        @"\b(remaster(ed)?|live|edit|version|mix|acoustic|instrumental|demo|mono|stereo)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// Browser players (YouTube) report "Artist - Title (Official Music Video)" by the uploader's channel
    /// (Cloud9, "Alan Walker - Topic", "Release - Topic"). Returns what lyrics providers search for;
    /// an empty artist means none is known.
    /// </summary>
    internal static (string Title, string Artist) CleanVideoTitle(string title, string artist)
    {
        title = VideoTag.Replace(title.Split(" | ")[0], "").Trim(); // "Song | Dubstep | NCS - Copyright Free Music"
        if (artist.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase)) artist = artist[..^8].Trim();
        if (artist.Equals("Release", StringComparison.OrdinalIgnoreCase)) artist = ""; // YouTube's generic release channel
        var parts = Dash.Split(title, 2);
        if (parts.Length == 2 && parts[0].Trim().Length > 0 && parts[1].Trim().Length > 0 && !VersionTag.IsMatch(parts[1]))
            (title, artist) = (parts[1].Trim(), parts[0].Trim());
        // Providers index "Scars", not "Scars (w/ Diandra Faye)"; only the title, so "A ft. B - Song" keeps its song.
        return (Feat.Replace(title, "").Trim(), artist);
    }

    private static readonly System.Text.RegularExpressions.Regex Feat = new(
        @"\s*[\(\[](feat|ft|with|w/)\.?\s[^\)\]]*[\)\]]|\s+(feat|ft)\.\s.*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // Stable 22-char id per track (the extension keys its caches and Unison lookup on it).
    private static string TrackId(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..22].ToLowerInvariant();

    private static async Task<string> ReadCoverAsync(IRandomAccessStreamReference? thumbnail)
    {
        if (thumbnail == null)
            return "";
        try
        {
            using var stream = await thumbnail.OpenReadAsync();
            if (stream.Size == 0 || stream.Size > 4 * 1024 * 1024)
                return "";
            var bytes = new byte[stream.Size];
            using (var reader = new DataReader(stream))
            {
                await reader.LoadAsync((uint)stream.Size);
                reader.ReadBytes(bytes);
            }
            string type = string.IsNullOrEmpty(stream.ContentType) ? "image/jpeg" : stream.ContentType;
            return $"data:{type};base64,{Convert.ToBase64String(bytes)}";
        }
        catch (Exception ex)
        {
            Logger.Log($"[LyricsWeb] Cover read failed: {ex.Message}");
            return "";
        }
    }

    private void PushLoudness()
    {
        if (_isClosed || _meter == null || _web.CoreWebView2 == null)
            return;
        if (_meter.GetPeakValue(out float peak) != 0)
            return;
        // Normalise against a slowly falling recent ceiling, so quiet tracks still pulse
        // (same idea as the extension's floor/ceiling over Spotify's analysis).
        _meterCeiling = Math.Max(peak, Math.Max(0.05f, _meterCeiling * 0.998f));
        double value = Math.Clamp(peak / _meterCeiling, 0, 1);
        string notes = _notes?.Read() is { } heard
            ? $",\"notes\":[{string.Join(',', heard.Select(n => n.ToString("0.##", CultureInfo.InvariantCulture)))}]"
            : "";
        _web.CoreWebView2.PostWebMessageAsJson(
            $"{{\"type\":\"loudness\",\"value\":{value.ToString("0.###", CultureInfo.InvariantCulture)}{notes}}}");
    }

    // ---- page's requests: static files and the "C# server" ---------------------------------

    private async void OnWebResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            var uri = new Uri(e.Request.Uri);
            int status = 404;
            string type = "text/plain; charset=utf-8";
            byte[] body = "Not found"u8.ToArray();

            foreach (var file in StaticFiles)
            {
                if (uri.AbsolutePath != file.Path)
                    continue;
                body = await File.ReadAllBytesAsync(Path.Combine(ContentFolder, file.File));
                status = 200;
                type = file.Type;
            }

            if (uri.AbsolutePath == "/lyrics")
            {
                (status, body) = await LyricsJsonAsync(uri);
                type = "application/json; charset=utf-8";
            }
            else if (uri.AbsolutePath == "/proxy")
            {
                (status, body, type) = await ProxyAsync(uri);
            }

            if (_env != null && !_isClosed)
                e.Response = _env.CreateWebResourceResponse(
                    new MemoryStream(body).AsRandomAccessStream(), status, status == 200 ? "OK" : "Error",
                    $"Content-Type: {type}\r\nCache-Control: no-store");
        }
        catch (Exception ex)
        {
            Logger.Log($"[LyricsWeb] Request failed: {ex.Message}");
        }
        finally
        {
            deferral.Complete();
        }
    }

    /// <summary>GET /proxy?url=&amp;referer=: fetches an allow-listed lyrics URL for the page (see ProxyHosts).</summary>
    private async Task<(int Status, byte[] Body, string Type)> ProxyAsync(Uri uri)
    {
        const string text = "text/plain; charset=utf-8";
        var q = System.Web.HttpUtility.ParseQueryString(uri.Query);
        if (!Uri.TryCreate(q["url"], UriKind.Absolute, out var target) ||
            target.Scheme != Uri.UriSchemeHttps || !ProxyHosts.Contains(target.Host))
        {
            return (403, "Host not allowed"u8.ToArray(), text);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, target);
        request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
        if (Uri.TryCreate(q["referer"], UriKind.Absolute, out var referer) &&
            referer.Scheme == Uri.UriSchemeHttps && ProxyHosts.Contains(referer.Host))
        {
            request.Headers.Referrer = referer; // QQ answers only with its own site as referer
        }

        try
        {
            using var response = await ProxyHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, _closing.Token);
            if (response.Content.Headers.ContentLength > ProxyMaxBytes)
                return (502, "Response too large"u8.ToArray(), text);

            await using var stream = await response.Content.ReadAsStreamAsync(_closing.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, _closing.Token)) > 0)
            {
                if (buffer.Length + read > ProxyMaxBytes)
                    return (502, "Response too large"u8.ToArray(), text);
                buffer.Write(chunk, 0, read);
            }
            // Kuwo's word-sync lyrics are zlib binary, which the page's text fetch would mangle: decode here.
            if (target.Host.Equals("newlyric.kuwo.cn", StringComparison.OrdinalIgnoreCase))
            {
                try { return (200, Encoding.UTF8.GetBytes(Kuwo.DecodeResponse(buffer.ToArray())), text); }
                catch (Exception ex) when (ex is InvalidDataException or FormatException) { return (404, "No Kuwo lyrics"u8.ToArray(), text); }
            }
            return ((int)response.StatusCode, buffer.ToArray(),
                response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            Logger.Log($"[LyricsWeb] Proxy to {target.Host} failed: {ex.Message}");
            return (502, "Upstream failed"u8.ToArray(), text);
        }
    }

    /// <summary>
    /// Same contract as the Upgraded Lyrics C# LyricsServer's GET /lyrics, served in-process.
    /// </summary>
    private async Task<(int Status, byte[] Body)> LyricsJsonAsync(Uri uri)
    {
        var q = System.Web.HttpUtility.ParseQueryString(uri.Query);
        string title = q["title"] ?? "";
        string artist = q["artist"] ?? "";
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist))
            return (404, "{\"error\":\"NOT_FOUND\"}"u8.ToArray());
        double? duration = double.TryParse(q["duration"], NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : null;

        LyricsCandidate? candidate;
        try
        {
            candidate = await _lyrics.GetLyricsAsync(
                title, artist, q["album"] ?? "", durationSeconds: duration, cancellationToken: _closing.Token);
        }
        catch (OperationCanceledException)
        {
            return (404, "{\"error\":\"CANCELLED\"}"u8.ToArray());
        }
        if (candidate?.IsUsable != true)
            return (404, "{\"error\":\"NOT_FOUND\"}"u8.ToArray());

        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("provider", candidate.Provider);
            json.WriteString("source", candidate.Source);
            json.WriteString("syncType", candidate.SyncType);
            json.WriteBoolean("isWordSynced", candidate.SyncLevel == LyricsSyncLevel.Word);
            json.WriteBoolean("isUnsynchronized", candidate.SyncLevel == LyricsSyncLevel.Static);
            json.WriteStartArray("words");
            foreach (var w in candidate.Words)
            {
                json.WriteStartObject();
                json.WriteString("text", w.Text);
                json.WriteNumber("startTime", w.StartTime);
                json.WriteNumber("endTime", w.EndTime);
                json.WriteNumber("lineIndex", w.LineIndex);
                json.WriteBoolean("isPartOfWord", w.IsPartOfWord);
                json.WriteNumber("singer", w.Singer);
                json.WriteBoolean("isBackground", w.IsBackground);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
        return (200, buffer.ToArray());
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        _closing.Cancel();
        _meterTimer?.Stop();
        _notes?.Dispose();
        _notes = null;
        _metadataDebounce?.Stop();
        UpdateSession(null);
        _web.Close();
    }
}
