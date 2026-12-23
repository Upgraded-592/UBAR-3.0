#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Ubar3;

/// <summary>
/// Queries multiple lyric sources and normalizes their results into
/// MusicPlayerWindow.KaraokeWord objects.
///
/// Provider routes:
///  0. Better Lyrics Unison (highest priority)
///  1. Spicy Lyrics
///  2. AMLL search
///  3. Better Lyrics TTML
///  4. Better Lyrics KuGou
///  5. Better Lyrics QQ Music
///  6. KuGou
///  7. KuWo
///  8. lrc.cx
///  9. LRCLIB
///  10. AMLL LRCLIB-compatible API
///  11. lrc.red, using ISRC
///  12. NetEase Cloud Music
///  13. Lyrics.ovh
///
/// Important:
/// - Spicy Lyrics uses one endpoint. Its response determines whether the
///   returned source is community lyrics, Apple Music, or Spotify.
/// - All times in KaraokeWord are seconds.
/// - Line-synced lyrics are represented as one KaraokeWord per line.
/// - Word/syllable-synced lyrics retain their finer timing.
/// - A failed provider is allowed to fail without preventing other providers
///   from being queried.
/// </summary>
public sealed class LyricsProviderManager
{
    private static readonly HttpClient Http = CreateHttpClient();



    private readonly string? _spicyApiKey;

    public LyricsProviderManager()
    {
        _spicyApiKey =
            Environment.GetEnvironmentVariable("SPICY_LYRICS_API_KEY");
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(12)
        };

        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "UBAR-Lyrics/1.0"
        );

        client.DefaultRequestHeaders.Accept.ParseAdd(
            "application/json"
        );

        return client;
    }

    private static readonly Regex NoWordsNote = new(
        @"纯音乐|純音樂|请欣赏|請欣賞|此歌曲为没有填词|沒有填詞|无歌词|暫無歌詞|暂无歌词|此歌曲为没有填词的纯音乐，请您欣赏|" +
        @"^\W*instrumental\W*$|^\W*no lyrics\W*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex ChineseCredit = new(
        @"^\s*[一-鿿]{0,6}?(?:作词|作曲|编曲|制作|出品|监制|录音|混音|母带|吉他|贝斯|鼓|键盘|和声|弦乐|人声|策划|统筹|发行|工程师|演奏|词|曲)[一-鿿]{0,2}?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex EnglishCredit = new(
        @"^\s*(?:lyrics?|lyricist|compos(?:ed|er|ition)|writ(?:ten|er)|music|arrang(?:ed|er|ement)|produc(?:ed|er|tion)|mix(?:ed|ing)?|talkbox|rap|master(?:ed|ing)?|record(?:ed|ing)?|vocals?|performed|engineer(?:ed)?|backing vocals?|guitars?|bass|drums|keyboards?|strings?|piano)\s*(?:by)?\s*[:：]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex QqCredit = new(
        @"^.{0,40}\bby\s*[:：]|^.{0,30}\b(?:title|writer|publisher|lyrics?|composer|arranger|producer|vocals?|programming|engineer|mix|master)\s*[:：]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex QrcEndMarker = new(
        @"^~+\s*end\s*~+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    /// <summary>
    /// Finds lyrics using the available providers and returns the strongest
    /// candidate found.
    /// spotifyTrackId is optional, but required by Spicy Lyrics.
    /// isrc is optional, but helps AMLL LRCLIB and lrc.red find the exact recording.
    /// durationSeconds is optional and helps rank matching results.
    /// </summary>
    public async Task<LyricsCandidate?> GetLyricsAsync(
        string title,
        string artist,
        string album = "",
        string? spotifyTrackId = null,
        string? isrc = null,
        double? durationSeconds = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(title) ||
            string.IsNullOrWhiteSpace(artist))
        {
            return null;
        }

        album = album?.Trim() ?? string.Empty;

        title = CleanQuery(title);
        artist = CleanQuery(artist);

        // One shared budget: the slowest provider must not hold the lyrics back.
        // Cancelled early when a top-priority provider returns word-synced lyrics,
        // because nothing lower can outscore it.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(OverallBudget);
        CancellationToken token = budget.Token;

        Task<LyricsCandidate?> StopOthersWhenWordSynced(Task<LyricsCandidate?> job) =>
            job.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully && t.Result is { IsWordSynced: true })
                    budget.Cancel();
                return t;
            }, TaskScheduler.Default).Unwrap();

        var jobs = new List<Task<LyricsCandidate?>>
        {
            StopOthersWhenWordSynced(TryUnisonAsync(
                title, artist, durationSeconds, token)),

            StopOthersWhenWordSynced(TrySpicyAsync(
                title, artist, spotifyTrackId, token)),

            TryAmllSearchAsync(
                title, artist, durationSeconds, token),

            TryBetterLyricsTtmlAsync(
                title, artist, album, durationSeconds, token),

            TryBetterLyricsKugouAsync(
                title, artist, token),

            TryBetterLyricsQqAsync(
                title, artist, token),

            TryKuGouAsync(
                title, artist, durationSeconds, token),

            Kuwo.FetchAsync(
                title, artist, token),

            QQ.FetchAsync(
                title, artist, token),

            TryLrcCxAsync(
                title, artist, token),

            TryLrcLibAsync(
                title, artist, durationSeconds, token),

            TryAmllLrcLibAsync(
                title, artist, isrc, durationSeconds, token),

            TryLrcRedAsync(
                isrc, token),

            TryNetEaseAsync(
                title, artist, durationSeconds, token),

            TryLyricsOvhAsync(
                title, artist, token),

        };

        LyricsCandidate? best = null;

        try
        {
            LyricsCandidate?[] results = await Task.WhenAll(
            jobs.Select(async job =>
            {
                try
                {
                    return await job;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    // Stopped by the shared budget or the early exit: expected, not a failure.
                    return null;
                }
                catch (Exception ex)
                {
                    Logger.Log($"[Lyrics] Provider task failed: {ex.GetType().Name}: {ex.Message}");

                    return null;
                }
            }));
            foreach (LyricsCandidate? candidate in results)
            {
                if (candidate is null || candidate.Words.Count == 0)
                    continue;

                if (IsKnownPlaceholder(candidate))
                {
                    Logger.Log($"[Lyrics] Rejected placeholder from {candidate.Provider}");
                    continue;
                }

                StripLeadingCreditLines(candidate);
                if (candidate.Words.Count == 0)
                    continue;

                // Providers without title/artist metadata (lrc.cx, lrc.red) can return a
                // different song; its lyrics will not fit the playing track's length.
                if (durationSeconds is > 30 && !candidate.IsUnsynchronized &&
                    candidate.Words.Max(word => word.StartTime) > durationSeconds.Value + 15)
                {
                    Logger.Log($"[Lyrics] Rejected {candidate.Provider}: timeline longer than the track");
                    continue;
                }

                // KRC/QRC/Kuwo syllables carry their own spacing ("Hel", "lo "); CJK has none.
                // Either way the display must not add a space after every syllable.
                if (candidate.IsWordSynced &&
                    candidate.Words.Any(word => word.Text.Length > 0 && char.IsWhiteSpace(word.Text[^1])))
                {
                    foreach (var word in candidate.Words)
                        word.IsPartOfWord = true;
                }

                candidate.Score = ScoreCandidate(
                    candidate,
                    title,
                    artist,
                    durationSeconds
                );

                if (best is null || candidate.Score > best.Score)
                    best = candidate;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Log($"[Lyrics] Provider aggregation error: {ex.Message}");
        }

        if (best != null)
            Logger.Log($"[Lyrics] Using {best.Provider} ({best.SyncType}, score {best.Score})");
        return best;
    }

    private static readonly TimeSpan OverallBudget = TimeSpan.FromSeconds(12);

    // ================================================================
    // 0. BETTER LYRICS UNISON (community-voted, Apple-style word-synced TTML)
    // API: https://unison.boidu.dev/docs
    // ================================================================

    private async Task<LyricsCandidate?> TryUnisonAsync(
        string title,
        string artist,
        double? durationSeconds,
        CancellationToken cancellationToken)
    {
        string url =
            "https://unison.betterlyrics.org/lyrics" +
            $"?song={Escape(title)}&artist={Escape(artist)}";

        if (durationSeconds is > 0)
            url += $"&duration={Math.Round(durationSeconds.Value).ToString(CultureInfo.InvariantCulture)}";

        try
        {
            // 404 = no lyrics; 503 = still matching. Either way there is nothing to show yet.
            using JsonDocument? document = await GetJsonAsync(url, cancellationToken);
            if (document is null ||
                !TryGetPropertyIgnoreCase(document.RootElement, "data", out var data) ||
                data.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string lyrics = GetString(data, "lyrics") ?? "";
            string format = GetString(data, "format") ?? "";
            string syncType = GetString(data, "syncType") ?? "";
            string confidence = GetString(data, "confidence") ?? "";

            if (string.IsNullOrWhiteSpace(lyrics))
                return null;

            string attribution = string.IsNullOrEmpty(confidence)
                ? "Better Lyrics Unison"
                : $"Better Lyrics Unison · {confidence} confidence";

            if (format.Equals("ttml", StringComparison.OrdinalIgnoreCase))
            {
                List<MusicPlayerWindow.KaraokeWord> words = ParseTtml(lyrics, out bool fromSpans);
                if (words.Count == 0)
                    return null;

                return new LyricsCandidate
                {
                    Provider = "Better Lyrics Unison",
                    Source = "Unison",
                    SyncType = fromSpans ? "Syllable" : "Line",
                    Words = words,
                    IsWordSynced = fromSpans,
                    ProviderPriority = 130,
                    Attribution = attribution
                };
            }

            // LRC and plain variants: the LRC parser handles both and flags unsynced text.
            LyricsCandidate? lrc = ParseLrcCandidate(lyrics, "Better Lyrics Unison", "Unison", 130);
            if (lrc != null)
                lrc.Attribution = attribution;
            return lrc;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogProviderFailure("Better Lyrics Unison", ex);
            return null;
        }
    }

    // ================================================================
    // 1. SPICY LYRICS
    // ================================================================

    private async Task<LyricsCandidate?> TrySpicyAsync(
        string title,
        string artist,
        string? spotifyTrackId,
        CancellationToken cancellationToken)
    {
        // Without a key Spicy cannot answer, so do not send the track to the ID lookup service either.
        if (string.IsNullOrWhiteSpace(_spicyApiKey))
            return null;

        try
        {
            // Only Spicy needs a Spotify ID; resolving it here keeps the lookup off every other provider's path.
            spotifyTrackId ??= await LinkedUbar.GetLinkedSpotifyTrackIdAsync(title, artist, cancellationToken);
            if (string.IsNullOrWhiteSpace(spotifyTrackId) || spotifyTrackId.Length != 22)
                return null;

            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"https://api.spicylyrics.org/v1/lyrics/" +
                Uri.EscapeDataString(spotifyTrackId)
            );

            request.Headers.Authorization =
                new AuthenticationHeaderValue(
                    "Bearer",
                    _spicyApiKey
                );

            using HttpResponseMessage response = await Http.SendAsync(
                request,
                cancellationToken
            );

            if (!response.IsSuccessStatusCode)
                return null;

            using JsonDocument document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(
                    cancellationToken
                )
            );

            JsonElement root = document.RootElement;

            if (!TryGetPropertyIgnoreCase(root, "Body", out var body) ||
                body.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string source = GetString(body, "source") ?? "unknown";
            string syncType = GetString(body, "Type") ?? "Unknown";

            var candidate = new LyricsCandidate
            {
                Provider = "Spicy Lyrics",
                Source = source,
                SyncType = syncType,
                TrackId = GetString(body, "id") ?? spotifyTrackId,
                ProviderPriority = 120,
                IsWordSynced = false
            };

            if (TryGetPropertyIgnoreCase(
                    body, "Content", out var content) &&
                content.ValueKind == JsonValueKind.Array)
            {
                int lineIndex = 0;

                foreach (JsonElement segment in content.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // OppositeAligned = second singer (shown on the right).
                    int singer =
                        TryGetPropertyIgnoreCase(segment, "OppositeAligned", out var opposite) &&
                        opposite.ValueKind == JsonValueKind.True
                            ? 2
                            : 1;

                    if (syncType.Equals(
                            "Line",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        string? lineText = GetString(segment, "Text");
                        double start = GetDouble(segment, "StartTime");
                        double end = GetDouble(segment, "EndTime");

                        if (!string.IsNullOrWhiteSpace(lineText) &&
                            end > start)
                        {
                            candidate.Words.Add(
                                new MusicPlayerWindow.KaraokeWord
                                {
                                    Text = lineText,
                                    StartTime = start,
                                    EndTime = end,
                                    LineIndex = lineIndex,
                                    Singer = singer
                                }
                            );
                        }

                        lineIndex++;
                        continue;
                    }

                    if (!TryGetPropertyIgnoreCase(
                            segment, "Lead", out var lead) ||
                        lead.ValueKind != JsonValueKind.Object)
                    {
                        lineIndex++;
                        continue;
                    }

                    if (TryGetPropertyIgnoreCase(
                            lead, "Syllables", out var syllables) &&
                        syllables.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement syllable
                                 in syllables.EnumerateArray())
                        {
                            string? text = GetString(syllable, "Text");
                            double start = GetDouble(syllable, "StartTime");
                            double end = GetDouble(syllable, "EndTime");

                            if (string.IsNullOrEmpty(text) || end <= start)
                                continue;

                            candidate.Words.Add(
                                new MusicPlayerWindow.KaraokeWord
                                {
                                    Text = text,
                                    StartTime = start,
                                    EndTime = end,
                                    LineIndex = lineIndex,
                                    // Spicy marks syllables that join the next one ("Hel"+"lo").
                                    IsPartOfWord = TryGetPropertyIgnoreCase(syllable, "IsPartOfWord", out var part) &&
                                                   part.ValueKind == JsonValueKind.True,
                                    Singer = singer
                                }
                            );
                        }

                        candidate.IsWordSynced = true;
                    }

                    // Backing vocals: Background = [{ Syllables, StartTime, EndTime }].
                    if (TryGetPropertyIgnoreCase(segment, "Background", out var background) &&
                        background.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement group in background.EnumerateArray())
                        {
                            if (!TryGetPropertyIgnoreCase(group, "Syllables", out var bgSyllables) ||
                                bgSyllables.ValueKind != JsonValueKind.Array)
                            {
                                continue;
                            }

                            foreach (JsonElement syllable in bgSyllables.EnumerateArray())
                            {
                                string? text = GetString(syllable, "Text");
                                double start = GetDouble(syllable, "StartTime");
                                double end = GetDouble(syllable, "EndTime");

                                if (string.IsNullOrEmpty(text) || end <= start)
                                    continue;

                                candidate.Words.Add(
                                    new MusicPlayerWindow.KaraokeWord
                                    {
                                        Text = text,
                                        StartTime = start,
                                        EndTime = end,
                                        LineIndex = lineIndex,
                                        IsPartOfWord = TryGetPropertyIgnoreCase(syllable, "IsPartOfWord", out var bgPart) &&
                                                       bgPart.ValueKind == JsonValueKind.True,
                                        Singer = singer,
                                        IsBackground = true
                                    }
                                );
                            }
                        }
                    }

                    lineIndex++;
                }

                // Only lay out by singer when there really is a second singer.
                if (!candidate.Words.Any(w => w.Singer == 2))
                {
                    foreach (var w in candidate.Words)
                        w.Singer = 0;
                }
            }

            // Spicy Lyrics can include community-upload attribution.
            // Commercial sources do not necessarily have these fields.
            if (TryGetPropertyIgnoreCase(
                    body, "UploadAttribution", out var attribution) &&
                attribution.ValueKind == JsonValueKind.Object)
            {
                candidate.UploaderName = GetNestedString(
                    attribution, "Uploader", "username");

                candidate.UploaderUrl = GetNestedString(
                    attribution, "Uploader", "url");

                candidate.MakerName = GetNestedString(
                    attribution, "Maker", "username");

                candidate.MakerUrl = GetNestedString(
                    attribution, "Maker", "url");
            }

            if (candidate.Words.Count == 0)
                return null;

            candidate.Attribution = BuildSpicyAttribution(candidate);

            return candidate;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogProviderFailure("Spicy Lyrics", ex);
            return null;
        }
    }

    private static string BuildSpicyAttribution(
        LyricsCandidate candidate)
    {
        string sourceName = FormatSpicySource(candidate.Source);

        if (candidate.Source.Equals(
                "spicy_lyrics",
                StringComparison.OrdinalIgnoreCase))
        {
            var parts = new List<string>
            {
                "Spicy Lyrics"
            };

            if (!string.IsNullOrWhiteSpace(candidate.UploaderName))
            {
                parts.Add(
                    $"Uploader: {candidate.UploaderName}"
                );
            }

            if (!string.IsNullOrWhiteSpace(candidate.MakerName))
            {
                parts.Add(
                    $"Maker: {candidate.MakerName}"
                );
            }

            return string.Join(" • ", parts);
        }

        return $"Spicy Lyrics · {sourceName}";
    }

    private static string FormatSpicySource(string source)
    {
        return source.ToLowerInvariant() switch
        {
            "apple_music" => "Apple Music",
            "spotify" => "Spotify",
            "spicy_lyrics" => "Spicy Lyrics community",
            _ => string.IsNullOrWhiteSpace(source)
                ? "Unknown source"
                : source
        };
    }

    // ================================================================
    // 2. AMLL SEARCH
    // ================================================================

    private async Task<LyricsCandidate?> TryAmllSearchAsync(
        string title,
        string artist,
        double? durationSeconds,
        CancellationToken cancellationToken)
    {
        string url =
            "https://api.amll.dev/v1/lyrics/search" +
            $"?title={Escape(title)}&artist={Escape(artist)}";

        try
        {
            using JsonDocument? document = await GetJsonAsync(
                url,
                cancellationToken
            );

            if (document is null)
                return null;

            JsonElement root = document.RootElement;

            // API versions can wrap results differently, so look for common
            // response containers instead of assuming a single wrapper.
            JsonElement results = root;

            if (TryGetPropertyIgnoreCase(root, "data", out var data))
                results = data;
            else if (TryGetPropertyIgnoreCase(root, "results", out var found))
                results = found;

            if (results.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in results.EnumerateArray())
                {
                    if (!ItemMatchesTrack(item, title, artist, durationSeconds))
                        continue;

                    string text =
                        GetString(item, "lyrics") ??
                        GetString(item, "lrc") ??
                        GetString(item, "content") ??
                        "";

                    LyricsCandidate? candidate = ParseLrcCandidate(
                        text,
                        "AMLL Search",
                        "AMLL",
                        75
                    );

                    if (candidate is not null)
                        return candidate;
                }
            }

            if (results.ValueKind == JsonValueKind.Object &&
                ItemMatchesTrack(results, title, artist, durationSeconds))
            {
                string text =
                    GetString(results, "lyrics") ??
                    GetString(results, "lrc") ??
                    GetString(results, "content") ??
                    "";

                return ParseLrcCandidate(
                    text,
                    "AMLL Search",
                    "AMLL",
                    75
                );
            }

            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogProviderFailure("AMLL Search", ex);
            return null;
        }
    }

    // ================================================================
    // 3. BETTER LYRICS TTML
    // ================================================================

    private async Task<LyricsCandidate?> TryBetterLyricsTtmlAsync(
        string title,
        string artist,
        string album,
        double? durationSeconds,
        CancellationToken cancellationToken)
    {
        string duration = durationSeconds is > 0
            ? durationSeconds.Value.ToString(CultureInfo.InvariantCulture)
            : "";

        string url =
            "https://api.betterlyrics.org/ttml/getLyrics" +
            $"?s={Escape(title)}&a={Escape(artist)}&al={Escape(album)}&d={Escape(duration)}";

        try
        {
            using HttpResponseMessage response = await Http.GetAsync(
                url,
                cancellationToken
            );

            if (!response.IsSuccessStatusCode)
                return null;

            string text = await response.Content.ReadAsStringAsync(
                cancellationToken
            );

            if (string.IsNullOrWhiteSpace(text))
                return null;

            List<MusicPlayerWindow.KaraokeWord> words =
                ParseTtml(text, out bool fromSpans);

            if (words.Count == 0)
            {
                LyricsCandidate? lrc = ParseLrcCandidate(
                    text,
                    "Better Lyrics TTML",
                    "Better Lyrics",
                    100
                );

                return lrc;
            }

            return new LyricsCandidate
            {
                Provider = "Better Lyrics TTML",
                Source = "Better Lyrics",
                // Paragraph-only TTML is line-synced; do not score it as word-synced.
                SyncType = fromSpans ? "Syllable" : "Line",
                Words = words,
                IsWordSynced = fromSpans,
                ProviderPriority = 100,
                Attribution = "Better Lyrics"
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogProviderFailure("Better Lyrics TTML", ex);
            return null;
        }
    }

    // ================================================================
    // 4. BETTER LYRICS KUGOU
    // ================================================================

    private async Task<LyricsCandidate?> TryBetterLyricsKugouAsync(
        string title,
        string artist,
        CancellationToken cancellationToken)
    {
        string url =
            "https://api.betterlyrics.org/kugou/getLyrics" +
            $"?s={Escape(title)}&a={Escape(artist)}";

        try
        {
            using JsonDocument? document = await GetJsonAsync(
                url,
                cancellationToken
            );

            if (document is null)
                return null;

            string lyrics = ExtractLyricsText(document.RootElement);

            return ParseLrcCandidate(
                lyrics,
                "Better Lyrics KuGou",
                "KuGou",
                85
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogProviderFailure("Better Lyrics KuGou", ex);
            return null;
        }
    }

    // ================================================================
    // 5. BETTER LYRICS QQ MUSIC
    // ================================================================

    private async Task<LyricsCandidate?> TryBetterLyricsQqAsync(
        string title,
        string artist,
        CancellationToken cancellationToken)
    {
        string url =
            "https://api.betterlyrics.org/qq/getLyrics" +
            $"?s={Escape(title)}&a={Escape(artist)}";

        try
        {
            using JsonDocument? document = await GetJsonAsync(
                url,
                cancellationToken
            );

            if (document is null)
                return null;

            string lyrics = ExtractLyricsText(document.RootElement);

            // QQ QRC can contain timestamps such as (start,duration)text.
            LyricsCandidate? qrc = ParseQrcCandidate(
                lyrics,
                "Better Lyrics QQ Music",
                "QQ Music",
                90
            );

            if (qrc is not null)
                return qrc;

            return ParseLrcCandidate(
                lyrics,
                "Better Lyrics QQ Music",
                "QQ Music",
                80
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogProviderFailure("Better Lyrics QQ Music", ex);
            return null;
        }
    }

    // ================================================================
    // 6. KuGou
    // ================================================================

    private async Task<LyricsCandidate?> TryKuGouAsync(
        string title,
        string artist,
        double? requestedDuration,
        CancellationToken cancellationToken
    )
    {
        string keyword = $"{artist} {title}";

        try {
            // Each matching song costs up to 1 + 2N requests in series; 3 is plenty.
            string searchUrl = "https://mobileservice.kugou.com/api/v3/search/song" +
                        $"?format=json&keyword={Escape(keyword)}" +
                        "&page=1&pagesize=3";
                using JsonDocument? search = await GetJsonAsync(
            searchUrl,
            cancellationToken);

            if (search is null ||
                !TryGetPropertyIgnoreCase(
                    search.RootElement, "data", out var data) ||
                !TryGetPropertyIgnoreCase(
                    data, "info", out var songs) ||
                songs.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (JsonElement song in songs.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();

                string songTitle = GetString(song, "songname") ?? "";
                string songArtist = GetString(song, "singername") ?? "";
                string? hash = GetString(song, "hash");

                if (string.IsNullOrWhiteSpace(hash))
                    continue;

                // Reject obviously unrelated search results.
                if (!SameTrackText(songTitle, title) ||
                    !SameTrackText(songArtist, artist))
                {
                    continue;
                }

                int duration = 0;

                if (TryGetPropertyIgnoreCase(
                        song, "duration", out var durationElement))
                {
                    if (durationElement.ValueKind == JsonValueKind.Number)
                        durationElement.TryGetInt32(out duration);
                    else
                        int.TryParse(durationElement.ToString(), out duration);
                }

                if (duration <= 0 && requestedDuration is > 0)
                    duration = (int)Math.Round(requestedDuration.Value);

                // Avoid lyrics for a different-length recording.
                if (requestedDuration is > 0 &&
                    duration > 0 &&
                    Math.Abs(duration - requestedDuration.Value) > 15)
                {
                    continue;
                }

                // 2. Find lyric candidates for this song hash.
                string candidateUrl =
                    "https://krcs.kugou.com/search" +
                    "?ver=1&man=yes&client=mobi" +
                    $"&keyword={Escape(keyword)}" +
                    $"&duration={duration * 1000}" +
                    $"&hash={Escape(hash)}";

                using JsonDocument? candidateDocument =
                    await GetJsonAsync(candidateUrl, cancellationToken);

                if (candidateDocument is null ||
                    !TryGetPropertyIgnoreCase(
                        candidateDocument.RootElement,
                        "candidates",
                        out var candidates) ||
                    candidates.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (JsonElement candidate in candidates.EnumerateArray())
                {
                    string? id = GetString(candidate, "id");
                    string? accessKey = GetString(candidate, "accesskey");

                    if (string.IsNullOrWhiteSpace(id) ||
                        string.IsNullOrWhiteSpace(accessKey))
                    {
                        continue;
                    }

                    // 3. Prefer KRC, which contains word-level timestamps.
                    string krcUrl =
                        "https://lyrics.kugou.com/download" +
                        "?ver=1&client=pc" +
                        $"&id={Escape(id)}" +
                        $"&accesskey={Escape(accessKey)}" +
                        "&fmt=krc&charset=utf8";

                    using JsonDocument? krcDocument =
                        await GetJsonAsync(krcUrl, cancellationToken);

                    string encodedKrc = krcDocument is not null
                        ? GetString(krcDocument.RootElement, "content") ?? ""
                        : "";

                    if (!string.IsNullOrWhiteSpace(encodedKrc))
                    {
                        string? decodedKrc = DecodeKrc(encodedKrc);

                        if (!string.IsNullOrWhiteSpace(decodedKrc))
                        {
                            List<MusicPlayerWindow.KaraokeWord> words =
                                ParseKrcWords(decodedKrc);

                            if (words.Count > 0)
                            {
                                return new LyricsCandidate
                                {
                                    Provider = "Kugou",
                                    Source = "Kugou",
                                    SyncType = "Word",
                                    Words = words,
                                    IsWordSynced = true,
                                    IsUnsynchronized = false,
                                    ProviderPriority = 95,
                                    Attribution = "Kugou"
                                };
                            }
                        }
                    }

                    // 4. KRC unavailable or invalid? Try ordinary LRC.
                    string lrcUrl =
                        "https://lyrics.kugou.com/download" +
                        "?ver=1&client=pc" +
                        $"&id={Escape(id)}" +
                        $"&accesskey={Escape(accessKey)}" +
                        "&fmt=lrc&charset=utf8";

                    using JsonDocument? lrcDocument =
                        await GetJsonAsync(lrcUrl, cancellationToken);

                    string encodedLrc = lrcDocument is not null
                        ? GetString(lrcDocument.RootElement, "content") ?? ""
                        : "";

                    if (string.IsNullOrWhiteSpace(encodedLrc))
                        continue;

                    try
                    {
                        string lrc = Encoding.UTF8.GetString(
                            Convert.FromBase64String(encodedLrc));

                        LyricsCandidate? fallback = ParseLrcCandidate(
                            lrc,
                            "Kugou",
                            "Kugou",
                            85);

                        if (fallback is not null)
                            return fallback;
                    }
                    catch (FormatException)
                    {
                        // Malformed Base64. Continue searching candidates.
                    }
                }
            }

            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogProviderFailure("Kugou", ex);
            return null;
        }
    }

    private static readonly Regex NonAlphanumeric = new(@"[^\p{L}\p{N}]", RegexOptions.Compiled);
    // "(feat. X)", "[Live]", " - Remastered 2011", "feat. X" tails.
    private static readonly Regex VersionSuffix = new(
        @"\s*(\(.*?\)|\[.*?\]|\s-\s.*$|\b(feat|ft|featuring)\.?\s.*$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool SameTrackText(string actual, string expected)
    {
        static string Normalize(string value) =>
            NonAlphanumeric.Replace(value.ToLowerInvariant(), "");

        static bool Close(string a, string b)
        {
            if (a.Length == 0 || b.Length == 0)
                return false;
            if (a == b)
                return true;
            // Substring only when the shorter side is long enough to mean something:
            // "i" or "eve" would otherwise match almost anything.
            string shorter = a.Length < b.Length ? a : b;
            string longer = ReferenceEquals(shorter, a) ? b : a;
            return shorter.Length >= 4 && longer.Contains(shorter);
        }

        return Close(Normalize(actual), Normalize(expected)) ||
               Close(Normalize(VersionSuffix.Replace(actual, "")), Normalize(VersionSuffix.Replace(expected, "")));
    }

    /// <summary>
    /// Checks a search result's own title/artist/duration against the playing track.
    /// Fields a provider does not return are not held against it.
    /// </summary>
    private static bool ItemMatchesTrack(JsonElement item, string title, string artist, double? durationSeconds)
    {
        if (item.ValueKind != JsonValueKind.Object)
            return false;

        string? itemTitle = GetString(item, "trackName") ?? GetString(item, "track_name") ??
                            GetString(item, "title") ?? GetString(item, "name") ?? GetString(item, "songname");
        if (itemTitle != null && !SameTrackText(itemTitle, title))
            return false;

        string? itemArtist = GetString(item, "artistName") ?? GetString(item, "artist_name") ??
                             GetString(item, "artist") ?? GetString(item, "singer");
        if (itemArtist == null && TryGetPropertyIgnoreCase(item, "artists", out var artists) &&
            artists.ValueKind == JsonValueKind.Array)
        {
            itemArtist = string.Join(" ", artists.EnumerateArray()
                .Select(a => a.ValueKind == JsonValueKind.String ? a.GetString() : GetString(a, "name")));
        }
        if (!string.IsNullOrWhiteSpace(itemArtist) && !SameTrackText(itemArtist, artist))
            return false;

        if (durationSeconds is > 0 &&
            TryGetPropertyIgnoreCase(item, "duration", out var d) &&
            d.ValueKind == JsonValueKind.Number && d.TryGetDouble(out double itemDuration) && itemDuration > 0)
        {
            if (itemDuration > 10_000)
                itemDuration /= 1000; // NetEase reports milliseconds.
            if (Math.Abs(itemDuration - durationSeconds.Value) > 10)
                return false;
        }

        return true;
    }



    // ================================================================
    // 8. LRC.CX
    // ================================================================

    private async Task<LyricsCandidate?> TryLrcCxAsync(
        string title,
        string artist,
        CancellationToken cancellationToken)
    {
        string url =
            "https://api.lrc.cx/api/v1/lyrics/advance" +
            $"?title={Escape(title)}&artist={Escape(artist)}";

        try
        {
            using JsonDocument? document = await GetJsonAsync(
                url,
                cancellationToken
            );

            if (document is null)
                return null;

            string lyrics = ExtractLyricsText(document.RootElement);

            return ParseLrcCandidate(
                lyrics,
                "lrc.cx",
                "lrc.cx",
                75
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogProviderFailure("lrc.cx", ex);
            return null;
        }
    }

    // ================================================================
    // 9. LRCLIB
    // ================================================================

    private async Task<LyricsCandidate?> TryLrcLibAsync(
        string title,
        string artist,
        double? durationSeconds,
        CancellationToken cancellationToken)
    {
        try
        {
            // Exact search first.
            string url =
                "https://lrclib.net/api/get" +
                $"?track_name={Escape(title)}" +
                $"&artist_name={Escape(artist)}";

            if (durationSeconds is > 0)
            {
                url +=
                    $"&duration={Math.Round(durationSeconds.Value)}";
            }

            using JsonDocument? document = await GetJsonAsync(
                url,
                cancellationToken
            );

            LyricsCandidate? candidate = document is null
                ? null
                : CandidateFromLrcLib(
                    document.RootElement,
                    "LRCLIB",
                    80
                );

            if (candidate is not null)
                return candidate;

            // Fallback to search endpoint.
            string searchUrl =
                "https://lrclib.net/api/search" +
                $"?track_name={Escape(title)}" +
                $"&artist_name={Escape(artist)}";

            using JsonDocument? search = await GetJsonAsync(
                searchUrl,
                cancellationToken
            );

            if (search is null ||
                search.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (JsonElement item in search.RootElement.EnumerateArray())
            {
                if (!ItemMatchesTrack(item, title, artist, durationSeconds))
                    continue;

                candidate = CandidateFromLrcLib(
                    item,
                    "LRCLIB",
                    80
                );

                if (candidate is not null)
                    return candidate;
            }

            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogProviderFailure("LRCLIB", ex);
            return null;
        }
    }

    // ================================================================
    // 10. AMLL LRCLIB-COMPATIBLE API
    // ================================================================

    private async Task<LyricsCandidate?> TryAmllLrcLibAsync(
        string title,
        string artist,
        string? isrc,
        double? durationSeconds,
        CancellationToken cancellationToken)
    {
        string url =
            "https://api.amll.dev/v1/lrclib/search" +
            $"?track_name={Escape(title)}" +
            $"&artist_name={Escape(artist)}";

        if (!string.IsNullOrWhiteSpace(isrc))
            url += $"&isrc={Escape(isrc)}";

        if (durationSeconds is > 0)
            url += $"&duration={Math.Round(durationSeconds.Value)}";

        try
        {
            using JsonDocument? document = await GetJsonAsync(
                url,
                cancellationToken
            );

            if (document is null)
                return null;

            JsonElement root = document.RootElement;

            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in root.EnumerateArray())
                {
                    if (!ItemMatchesTrack(item, title, artist, durationSeconds))
                        continue;

                    LyricsCandidate? candidate = CandidateFromLrcLib(
                        item,
                        "AMLL LRCLIB",
                        85
                    );

                    if (candidate is not null)
                        return candidate;
                }

                return null;
            }

            return CandidateFromLrcLib(
                root,
                "AMLL LRCLIB",
                85
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogProviderFailure("AMLL LRCLIB", ex);
            return null;
        }
    }

    // ================================================================
    // 11. LRC.RED, LOOKED UP BY ISRC
    // ================================================================

    private async Task<LyricsCandidate?> TryLrcRedAsync(
        string? isrc,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(isrc))
            return null;

        try
        {
            string url =
                "https://api.lrc.red/api/getLrcByIsrc" +
                $"?isrc={Escape(isrc)}";

            using JsonDocument? document = await GetJsonAsync(
                url,
                cancellationToken
            );

            if (document is null)
                return null;

            string lyrics = ExtractLyricsText(document.RootElement);

            return ParseLrcCandidate(
                lyrics,
                "lrc.red",
                "lrc.red",
                90
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogProviderFailure("lrc.red", ex);
            return null;
        }
    }

    // ================================================================
    // 12. NETEASE CLOUD MUSIC
    // ================================================================

    private async Task<LyricsCandidate?> TryNetEaseAsync( // This guy is a problem child, help me
        string title,
        string artist,
        double? durationSeconds,
        CancellationToken cancellationToken)
    {
        try
        {
            string keyword = $"{title} {artist}";
            
            string searchUrl =
                "https://music.163.com/api/search/get/" +
                $"?s={Escape(keyword)}" +
                "&type=1&limit=5&offset=0";

            using JsonDocument? search = await GetJsonAsync(
                searchUrl,
                cancellationToken
            );

            if (search is null ||
                !TryGetPropertyIgnoreCase(
                    search.RootElement, "result", out var result) ||
                !TryGetPropertyIgnoreCase(
                    result, "songs", out var songs) ||
                songs.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (JsonElement song in songs.EnumerateArray())
            {
                string? id = GetString(song, "id");

                // Search hits are often other songs; only fetch lyrics for this one.
                if (string.IsNullOrWhiteSpace(id) || !ItemMatchesTrack(song, title, artist, durationSeconds))
                    continue;

                string lyricUrl =
                    "https://music.163.com/api/song/lyric" +
                    $"?id={Escape(id)}&lv=-1&kv=-1&tv=-1";

                using JsonDocument? lyricDocument = await GetJsonAsync(
                    lyricUrl,
                    cancellationToken
                );

                if (lyricDocument is null)
                    continue;

                if (!TryGetPropertyIgnoreCase(
                        lyricDocument.RootElement, "lrc", out var lrc))
                {
                    continue;
                }

                string lyricText = GetString(lrc, "lyric") ?? "";

                LyricsCandidate? candidate = ParseLrcCandidate(
                    lyricText,
                    "NetEase Cloud Music",
                    "NetEase Cloud Music",
                    1
                );

                if (candidate is not null)
                    return candidate;
            }

            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogProviderFailure("NetEase Cloud Music", ex);
            return null;
        }
    }

    // ================================================================
    // 13. LYRICS.OVH
    // ================================================================

    private async Task<LyricsCandidate?> TryLyricsOvhAsync(
        string title,
        string artist,
        CancellationToken cancellationToken)
    {
        string url =
            "https://api.lyrics.ovh/v1/" +
            $"{Escape(artist)}/{Escape(title)}";

        try
        {
            using JsonDocument? document = await GetJsonAsync(
                url,
                cancellationToken
            );

            if (document is null)
                return null;

            string lyrics =
                GetString(document.RootElement, "lyrics") ?? "";

            if (string.IsNullOrWhiteSpace(lyrics))
                return null;

            // lyrics.ovh supplies unsynchronized text. Use a synthetic
            // sequential timeline so it can still be displayed. This is
            // NOT real karaoke timing.
            List<MusicPlayerWindow.KaraokeWord> words =
                ParseUnsynchronizedLyrics(lyrics);

            if (words.Count == 0)
                return null;

            return new LyricsCandidate
            {
                Provider = "Lyrics.ovh",
                Source = "Lyrics.ovh",
                SyncType = "Static",
                Words = words,
                IsWordSynced = false,
                IsUnsynchronized = true,
                ProviderPriority = 20,
                Attribution = "Lyrics.ovh"
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogProviderFailure("Lyrics.ovh", ex);
            return null;
        }
    }

    // ================================================================
    // SHARED PARSERS
    // ================================================================

    private static LyricsCandidate? CandidateFromLrcLib(
        JsonElement item,
        string provider,
        int priority)
    {
        string synced =
            GetString(item, "syncedLyrics") ??
            GetString(item, "synced_lyrics") ??
            "";

        string plain =
            GetString(item, "plainLyrics") ??
            GetString(item, "plain_lyrics") ??
            "";

        if (!string.IsNullOrWhiteSpace(synced))
        {
            LyricsCandidate? candidate = ParseLrcCandidate(
                synced,
                provider,
                provider,
                priority
            );

            if (candidate is not null)
                return candidate;
        }

        if (!string.IsNullOrWhiteSpace(plain))
        {
            List<MusicPlayerWindow.KaraokeWord> words =
                ParseUnsynchronizedLyrics(plain);

            if (words.Count > 0)
            {
                return new LyricsCandidate
                {
                    Provider = provider,
                    Source = provider,
                    SyncType = "Static",
                    Words = words,
                    IsUnsynchronized = true,
                    ProviderPriority = priority - 20,
                    Attribution = provider
                };
            }
        }

        return null;
    }

    private static LyricsCandidate? ParseLrcCandidate(
        string? lrc,
        string provider,
        string source,
        int priority)
    {
        if (string.IsNullOrWhiteSpace(lrc))
            return null;

        List<LrcLine> parsed = ParseLrcLines(lrc);

        if (parsed.Count == 0)
            return null;

        parsed = parsed
            .OrderBy(line => line.Start)
            .ToList();

        var words = new List<MusicPlayerWindow.KaraokeWord>();

        for (int i = 0; i < parsed.Count; i++)
        {
            LrcLine line = parsed[i];

            // Empty-text timestamps mark instrumental gaps: they end the previous
            // line but are not shown themselves.
            if (line.Text.Length == 0)
                continue;

            double end = i + 1 < parsed.Count
                ? parsed[i + 1].Start
                : line.Start + 4.0;

            if (end <= line.Start)
                end = line.Start + 1.0;

            words.Add(
                new MusicPlayerWindow.KaraokeWord
                {
                    Text = line.Text,
                    StartTime = line.Start,
                    EndTime = end,
                    LineIndex = words.Count
                }
            );
        }

        if (words.Count == 0)
            return null;

        return new LyricsCandidate
        {
            Provider = provider,
            Source = source,
            SyncType = "Line",
            Words = words,
            IsWordSynced = false,
            ProviderPriority = priority,
            Attribution = source
        };
    }

    // Supports [mm:ss.xx], [mm:ss.xxx] and multiple timestamps on the same line.
    // [0-9], not \d: \d also matches non-ASCII digits that int parsing rejects.
    private static readonly Regex LrcTimestamp = new(
        @"\[([0-9]{1,3}):([0-9]{2})(?:[.:]([0-9]{1,3}))?\]",
        RegexOptions.Compiled);

    private static readonly Regex LrcOffsetTag = new(
        @"^\s*\[offset:\s*([+-]?[0-9]+)\s*\]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.Multiline);

    private static List<LrcLine> ParseLrcLines(string input)
    {
        var lines = new List<LrcLine>();

        // [offset:+500] means lyrics should show 500 ms earlier.
        double offsetSeconds = 0;
        Match offsetMatch = LrcOffsetTag.Match(input);
        if (offsetMatch.Success &&
            int.TryParse(offsetMatch.Groups[1].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int offsetMs))
        {
            offsetSeconds = offsetMs / 1000.0;
        }

        foreach (string rawLine in input.Split(
                     new[] { "\r\n", "\n", "\r" },
                     StringSplitOptions.None))
        {
            MatchCollection matches = LrcTimestamp.Matches(rawLine);

            if (matches.Count == 0)
                continue;

            // Empty text is kept: it marks where the previous line ends.
            string text = LrcTimestamp.Replace(rawLine, "").Trim();

            foreach (Match match in matches)
            {
                if (!int.TryParse(
                        match.Groups[1].Value,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out int minutes))
                {
                    continue;
                }

                if (!int.TryParse(
                        match.Groups[2].Value,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out int seconds))
                {
                    continue;
                }

                string fractionText = match.Groups[3].Value;
                double fraction = 0;

                if (fractionText.Length > 0)
                {
                    int fractionValue = int.Parse(fractionText, CultureInfo.InvariantCulture);
                    fraction = fractionValue / Math.Pow(10, fractionText.Length);
                }

                double timestamp =
                    Math.Max(0, minutes * 60.0 + seconds + fraction - offsetSeconds);

                lines.Add(new LrcLine(timestamp, text));
            }
        }

        return lines;
    }

    private static readonly Regex QrcLine = new(@"\[([0-9]+),([0-9]+)\](.*)", RegexOptions.Compiled);
    private static readonly Regex QrcWord = new(@"\(([0-9]+),([0-9]+)\)([^()]*)", RegexOptions.Compiled);

    private static LyricsCandidate? ParseQrcCandidate(
        string? qrc,
        string provider,
        string source,
        int priority)
    {
        if (string.IsNullOrWhiteSpace(qrc))
            return null;

        var words = new List<MusicPlayerWindow.KaraokeWord>();

        // QQ QRC commonly uses:
        // [lineStart,lineDuration](wordStart,wordDuration)word...
        // Times in this format are milliseconds.
        Regex lineRegex = QrcLine;
        Regex wordRegex = QrcWord;

        int lineIndex = 0;

        foreach (string rawLine in qrc.Split(
                     new[] { "\r\n", "\n", "\r" },
                     StringSplitOptions.None))
        {
            Match lineMatch = lineRegex.Match(rawLine);

            if (!lineMatch.Success)
                continue;

            string lineBody = lineMatch.Groups[3].Value;
            MatchCollection wordMatches = wordRegex.Matches(lineBody);

            if (wordMatches.Count == 0)
            {
                lineIndex++;
                continue;
            }

            foreach (Match wordMatch in wordMatches)
            {
                if (!long.TryParse(
                        wordMatch.Groups[1].Value,
                        out long startMs) ||
                    !long.TryParse(
                        wordMatch.Groups[2].Value,
                        out long durationMs))
                {
                    continue;
                }

                string text = wordMatch.Groups[3].Value;

                if (string.IsNullOrEmpty(text) || durationMs <= 0)
                    continue;

                words.Add(
                    new MusicPlayerWindow.KaraokeWord
                    {
                        Text = text,
                        StartTime = startMs / 1000.0,
                        EndTime = (startMs + durationMs) / 1000.0,
                        LineIndex = lineIndex
                    }
                );
            }

            lineIndex++;
        }

        if (words.Count == 0)
            return null;

        return new LyricsCandidate
        {
            Provider = provider,
            Source = source,
            SyncType = "Word",
            Words = words,
            IsWordSynced = true,
            ProviderPriority = priority,
            Attribution = source
        };
    }

    private static List<MusicPlayerWindow.KaraokeWord> ParseTtml(
        string ttml,
        out bool fromSpans)
    {
        var words = new List<MusicPlayerWindow.KaraokeWord>();
        fromSpans = false;

        try
        {
            // Network text: no DTDs (entity-expansion bombs).
            using var reader = System.Xml.XmlReader.Create(
                new StringReader(ttml),
                new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit });
            XDocument xml = XDocument.Load(reader);

            int lineIndex = 0;

            // ttm:agent -> singer number in order of first appearance
            // (1 = left, 2 = right, 3+ = centre).
            var singerOrder = new Dictionary<string, int>();

            foreach (XElement paragraph in xml
                         .Descendants()
                         .Where(element =>
                             element.Name.LocalName == "p"))
            {
                double? paragraphStart = ParseTtmlTime(
                    GetXmlAttribute(paragraph, "begin")
                );

                string? agent = GetXmlAttribute(paragraph, "agent");
                int singer = 0;
                if (!string.IsNullOrEmpty(agent))
                {
                    if (!singerOrder.TryGetValue(agent, out singer))
                    {
                        singer = singerOrder.Count + 1;
                        singerOrder[agent] = singer;
                    }
                    singer = Math.Min(3, singer);
                }

                double? paragraphEnd = ParseTtmlTime(
                    GetXmlAttribute(paragraph, "end")
                );

                string paragraphText = string.Concat(
                    paragraph.DescendantNodes()
                        .OfType<XText>()
                        .Select(node => node.Value)
                ).Trim();

                // Some TTML responses have line timing but no timed spans.
                if (!paragraph.Elements().Any() &&
                    !string.IsNullOrWhiteSpace(paragraphText) &&
                    paragraphStart.HasValue)
                {
                    double end = paragraphEnd ??
                                 paragraphStart.Value + 4.0;

                    if (end > paragraphStart.Value)
                    {
                        words.Add(
                            new MusicPlayerWindow.KaraokeWord
                            {
                                Text = paragraphText,
                                StartTime = paragraphStart.Value,
                                EndTime = end,
                                LineIndex = lineIndex,
                                Singer = singer
                            }
                        );
                    }
                }
                else
                {
                    // Leaf spans only: a timed wrapper (e.g. background vocals) around word
                    // spans would otherwise repeat every word inside it.
                    foreach (XElement span in paragraph
                                 .Descendants()
                                 .Where(element =>
                                     element.Name.LocalName == "span" &&
                                     !element.Elements().Any(child => child.Name.LocalName == "span")))
                    {
                        string text = string.Concat(
                            span.DescendantNodes()
                                .OfType<XText>()
                                .Select(node => node.Value)
                        );

                        double? start = ParseTtmlTime(
                            GetXmlAttribute(span, "begin")
                        );

                        double? end = ParseTtmlTime(
                            GetXmlAttribute(span, "end")
                        );

                        if (string.IsNullOrEmpty(text) ||
                            !start.HasValue ||
                            !end.HasValue ||
                            end.Value <= start.Value)
                        {
                            continue;
                        }

                        // Apple-style TTML separates words with whitespace text between spans;
                        // syllables of one word sit back to back ("<span>Hel</span><span>lo</span>").
                        bool joinsNext = span.NextNode is XElement next && next.Name.LocalName == "span" &&
                                         !char.IsWhiteSpace(text[^1]);

                        words.Add(
                            new MusicPlayerWindow.KaraokeWord
                            {
                                Text = text.TrimEnd(),
                                StartTime = start.Value,
                                EndTime = end.Value,
                                LineIndex = lineIndex,
                                IsPartOfWord = joinsNext,
                                Singer = singer,
                                IsBackground = span.AncestorsAndSelf()
                                    .TakeWhile(element => element != paragraph)
                                    .Any(element => GetXmlAttribute(element, "role") == "x-bg")
                            }
                        );
                        fromSpans = true;
                    }
                }

                lineIndex++;
            }

            // Only lay out by singer when there really is a second singer.
            if (!words.Any(w => w.Singer == 2))
            {
                foreach (var w in words)
                    w.Singer = 0;
            }
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or FormatException or InvalidOperationException)
        {
            // Not TTML, malformed XML, or an unexpected provider response.
            // Caller may still attempt to parse it as LRC.
        }

        return words
            .OrderBy(word => word.StartTime)
            .ToList();
    }

    private static double? ParseTtmlTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        value = value.Trim();

        // TTML clock-time forms: 12.345s, 00:01:12.345,
        // and 01:12.345.
        if (value.EndsWith("ms", StringComparison.OrdinalIgnoreCase) &&
            double.TryParse(
                value[..^2],
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out double milliseconds))
        {
            return milliseconds / 1000.0;
        }

        if (value.EndsWith("s", StringComparison.OrdinalIgnoreCase) &&
            double.TryParse(
                value[..^1],
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out double seconds))
        {
            return seconds;
        }

        string[] parts = value.Split(':');

        if (parts.Length is 2 or 3)
        {
            double total = 0;

            for (int i = 0; i < parts.Length; i++)
            {
                if (!double.TryParse(
                        parts[i],
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out double part))
                {
                    return null;
                }

                total = total * 60 + part;
            }

            return total;
        }

        return double.TryParse(
            value,
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out double plain)
            ? plain
            : null;
    }

    private static List<MusicPlayerWindow.KaraokeWord>
        ParseUnsynchronizedLyrics(string lyrics)
    {
        var words = new List<MusicPlayerWindow.KaraokeWord>();

        string[] lines = lyrics.Split(
            new[] { "\r\n", "\n", "\r" },
            StringSplitOptions.RemoveEmptyEntries
        );

        // These timestamps are only a display fallback. They are not
        // genuine synchronization data and are marked accordingly.
        double time = 0;
        int lineIndex = 0;

        foreach (string raw in lines)
        {
            string line = raw.Trim();

            if (string.IsNullOrWhiteSpace(line))
                continue;

            words.Add(
                new MusicPlayerWindow.KaraokeWord
                {
                    Text = line,
                    StartTime = time,
                    EndTime = time + 3.0,
                    LineIndex = lineIndex
                }
            );

            time += 3.0;
            lineIndex++;
        }

        return words;
    }

    // ================================================================
    // KUGOU KRC DECODER
    // ================================================================

    private static readonly byte[] KugouKrcKey =
    {
        0x40, 0x47, 0x61, 0x77,
        0x5e, 0x32, 0x74, 0x47,
        0x51, 0x36, 0x31, 0x2d,
        0xce, 0xd2, 0x6e, 0x69
    };

    private static string? DecodeKrc(string encoded)
    {
        try
        {
            byte[] raw = Convert.FromBase64String(encoded);

            // KRC has a four-byte header followed by XOR-encrypted data.
            if (raw.Length <= 4)
                return null;

            byte[] decrypted = new byte[raw.Length - 4];

            for (int i = 0; i < decrypted.Length; i++)
            {
                decrypted[i] = (byte)(
                    raw[i + 4] ^ KugouKrcKey[i % KugouKrcKey.Length]);
            }

            // The decrypted payload is zlib-compressed.
            using var input = new MemoryStream(decrypted);
            using var zlib = new ZLibStream(
                input,
                CompressionMode.Decompress);

            // Lyrics are a few KB; cap the output so a hostile payload cannot inflate without bound.
            const int MaxBytes = 2 * 1024 * 1024;
            using var output = new MemoryStream();
            byte[] buffer = new byte[16 * 1024];
            int read;
            while ((read = zlib.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (output.Length + read > MaxBytes)
                    return null;
                output.Write(buffer, 0, read);
            }

            return Encoding.UTF8.GetString(output.ToArray());
        }
        catch (Exception ex) when (
            ex is FormatException ||
            ex is IOException ||
            ex is InvalidDataException)
        {
            return null;
        }
    }

    private static readonly Regex KrcLine = new(@"^\[([0-9]+),([0-9]+)\](.*)$", RegexOptions.Compiled);
    private static readonly Regex KrcWord = new(@"<([0-9]+),([0-9]+)(?:,[0-9]+)?>((?:(?!<).)*)", RegexOptions.Compiled);

    private static List<MusicPlayerWindow.KaraokeWord> ParseKrcWords(
        string krc)
    {
        var words = new List<MusicPlayerWindow.KaraokeWord>();

        Regex lineRegex = KrcLine;
        Regex wordRegex = KrcWord;

        int lineIndex = 0;

        foreach (string rawLine in krc.Split(
            new[] { "\r\n", "\n", "\r" },
            StringSplitOptions.RemoveEmptyEntries))
        {
            Match lineMatch = lineRegex.Match(rawLine.Trim());

            if (!lineMatch.Success)
                continue;

            if (!long.TryParse(
                    lineMatch.Groups[1].Value,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out long lineStartMs) ||
                !long.TryParse(
                    lineMatch.Groups[2].Value,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out long lineDurationMs))
            {
                continue;
            }

            string body = lineMatch.Groups[3].Value;
            MatchCollection matches = wordRegex.Matches(body);

            bool addedWord = false;

            foreach (Match match in matches)
            {
                if (!long.TryParse(
                        match.Groups[1].Value,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out long wordOffsetMs) ||
                    !long.TryParse(
                        match.Groups[2].Value,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out long wordDurationMs))
                {
                    continue;
                }

                string text = match.Groups[3].Value;

                if (string.IsNullOrEmpty(text) || wordDurationMs <= 0)
                    continue;

                double start = (lineStartMs + wordOffsetMs) / 1000.0;
                double end =
                    (lineStartMs + wordOffsetMs + wordDurationMs) / 1000.0;

                if (end <= start)
                    continue;

                words.Add(new MusicPlayerWindow.KaraokeWord
                {
                    Text = text,
                    StartTime = start,
                    EndTime = end,
                    LineIndex = lineIndex
                });

                addedWord = true;
            }

            // Skip non-lyric metadata rows that contain no timed words.
            if (addedWord)
                lineIndex++;
        }

        return words
            .OrderBy(word => word.StartTime)
            .ToList();
    }

    // ================================================================
    // RESPONSE, JSON HELPERS AND NORMAL HELPERS
    // ================================================================

    private static bool IsKnownPlaceholder(LyricsCandidate candidate)
    {
        if (candidate.Words is not { Count: > 0 })
            return true;

        // Reconstruct lyric lines instead of treating every syllable
        // as a separate line.
        string[] lines = candidate.Words
            .GroupBy(word => word.LineIndex)
            .OrderBy(group => group.Key)
            .Select(group => string.Concat(group.Select(word => word.Text)).Trim())
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Where(line =>
                !ChineseCredit.IsMatch(line) &&
                !EnglishCredit.IsMatch(line) &&
                !QqCredit.IsMatch(line) &&
                !QrcEndMarker.IsMatch(line))
            .ToArray();

        // Match SpicyPlayer: at most three non-credit lines,
        // with at least one line identifying the track as lyric-free.
        return lines.Length is >= 1 and <= 3 &&
            NoWordsNote.IsMatch(string.Join(" ", lines));
    }

    /// <summary>
    /// Removes the "作曲: ..." / "Lyrics by: ..." credit lines Chinese providers put before the
    /// first sung line. Only leading lines: a credit-looking line mid-song is left alone.
    /// </summary>
    private static void StripLeadingCreditLines(LyricsCandidate candidate)
    {
        var creditLines = new HashSet<int>();
        foreach (var line in candidate.Words.GroupBy(word => word.LineIndex).OrderBy(group => group.Key))
        {
            string text = string.Concat(line.Select(word => word.Text)).Trim();
            if (text.Length > 0 &&
                !ChineseCredit.IsMatch(text) && !EnglishCredit.IsMatch(text) && !QqCredit.IsMatch(text))
                break;
            creditLines.Add(line.Key);
        }

        if (creditLines.Count > 0)
            candidate.Words.RemoveAll(word => creditLines.Contains(word.LineIndex));
    }
    private static async Task<JsonDocument?> GetJsonAsync(
        string url,
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await Http.GetAsync(
            url,
            cancellationToken
        );

        if (!response.IsSuccessStatusCode)
            return null;

        string json = await response.Content.ReadAsStringAsync(
            cancellationToken
        );

        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ExtractLyricsText(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.String)
            return root.GetString() ?? "";

        string[] commonNames =
        {
            "lyrics",
            "lyric",
            "lrc",
            "content",
            "text",
            "data"
        };

        foreach (string name in commonNames)
        {
            if (!TryGetPropertyIgnoreCase(root, name, out var value))
                continue;

            if (value.ValueKind == JsonValueKind.String)
                return value.GetString() ?? "";

            if (value.ValueKind == JsonValueKind.Object)
            {
                string nested = ExtractLyricsText(value);

                if (!string.IsNullOrWhiteSpace(nested))
                    return nested;
            }
        }

        if (TryGetPropertyIgnoreCase(root, "result", out var result) &&
            result.ValueKind == JsonValueKind.Object)
        {
            return ExtractLyricsText(result);
        }

        return "";
    }

    private static bool TryGetPropertyIgnoreCase(
        JsonElement element,
        string propertyName,
        out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (string.Equals(
                        property.Name,
                        propertyName,
                        StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? GetString(
        JsonElement element,
        string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(
                element, propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.ToString(),
            _ => null
        };
    }

    private static double GetDouble(
        JsonElement element,
        string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(
                element, propertyName, out var value))
        {
            return 0;
        }

        if (value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out double number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String &&
            double.TryParse(
                value.GetString(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out number))
        {
            return number;
        }

        return 0;
    }

    private static string? GetNestedString(
        JsonElement element,
        string parent,
        string property)
    {
        return TryGetPropertyIgnoreCase(
                   element, parent, out var nested) &&
               nested.ValueKind == JsonValueKind.Object
            ? GetString(nested, property)
            : null;
    }

    private static string? GetXmlAttribute(
        XElement element,
        string localName)
    {
        return element.Attributes()
            .FirstOrDefault(attribute =>
                attribute.Name.LocalName.Equals(
                    localName,
                    StringComparison.OrdinalIgnoreCase))
            ?.Value;
    }

    private static string Escape(string value) =>
        Uri.EscapeDataString(value);

    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    private static string CleanQuery(string value)
    {
        return Whitespace.Replace(value.Trim(), " ");
    }

    private static void LogProviderFailure(
        string provider,
        Exception exception)
    {
        Logger.Log(
            $"[Lyrics:{provider}] " +
            $"{exception.GetType().Name}: {exception.Message}"
        );
    }

    // ================================================================
    // CANDIDATE SCORING
    // ================================================================

    private static int ScoreCandidate(
        LyricsCandidate candidate,
        string requestedTitle,
        string requestedArtist,
        double? durationSeconds)
    {
        int score = candidate.ProviderPriority;

        if (candidate.Words.Count == 0)
            return int.MinValue;

        // Genuine word/syllable synchronization is substantially better
        // for karaoke highlighting than line timestamps.
        if (candidate.IsWordSynced)
            score += 100;
        else if (candidate.SyncType.Equals(
                     "Line",
                     StringComparison.OrdinalIgnoreCase))
            score += 40;

        if (candidate.IsUnsynchronized)
            score -= 100;

        if (candidate.Source.Equals(
                "spicy_lyrics",
                StringComparison.OrdinalIgnoreCase))
        {
            score += 20;
        }

        // Prefer candidates with a reasonable amount of actual text.
        int characterCount = candidate.Words.Sum(
            word => word.Text?.Length ?? 0
        );

        if (characterCount > 100)
            score += 10;

        if (characterCount > 500)
            score += 10;

        if (durationSeconds is > 0)
        {
            double latestEnd = candidate.Words.Max(
                word => word.EndTime
            );

            double ratio = latestEnd / durationSeconds.Value;

            // Reject obviously nonsensical synthetic or mismatched timelines.
            if (ratio > 1.5)
                score -= 20;

            if (ratio < 0.15 && durationSeconds.Value > 60)
                score -= 10;
        }

        return score;
    }

    // ================================================================
    // RESULT TYPES
    // ================================================================

    private sealed record LrcLine(double Start, string Text);
}

/// <summary>
/// Normalized result shared by the lyric providers.
/// Words contains line-level or word/syllable-level timed entries.
/// Also might as well say pissfish.
/// </summary>

public enum LyricsSyncLevel
{
Static,
Line,
Word
}


public sealed class LyricsCandidate
{
    public string Provider { get; set; } = "";

    /// <summary>
    /// Actual source reported by the provider.
    /// For Spicy Lyrics this can be spicy_lyrics, apple_music, or spotify.
    /// </summary>
    public string Source { get; set; } = "";

    public string SyncType { get; set; } = "Unknown";

    public string TrackId { get; set; } = "";

    public List<MusicPlayerWindow.KaraokeWord> Words { get; set; } = new();

    public bool IsWordSynced { get; set; }

    /// <summary>
    /// True when only plain text was available and display timestamps
    /// were synthesized. These are not genuine lyric synchronization.
    /// </summary>
    public bool IsUnsynchronized { get; set; }

    public int ProviderPriority { get; set; }

    public int Score { get; set; }

    public string Attribution { get; set; } = "";

    public string? UploaderName { get; set; }

    public string? UploaderUrl { get; set; }

    public string? MakerName { get; set; }

    public string? MakerUrl { get; set; }
    public bool IsUsable => Words is { Count: > 0 };

    public LyricsSyncLevel SyncLevel
    {
        get
        {
            if (IsUnsynchronized ||
                string.Equals(SyncType, "Static",
                    StringComparison.OrdinalIgnoreCase))
            {
                return LyricsSyncLevel.Static;
            }

            // Spicy and TTML report "Syllable"; it is word-level timing.
            if (string.Equals(SyncType, "Syllable", StringComparison.OrdinalIgnoreCase))
                return LyricsSyncLevel.Word;

            if (Enum.TryParse<LyricsSyncLevel>(
                    SyncType, true, out var level))
            {
                return level;
            }

            if (Enum.TryParse<LyricsSyncLevel>(
                    "Line", true, out level))
            {
                return level;
            }

            return LyricsSyncLevel.Static;
        }
    }
}
