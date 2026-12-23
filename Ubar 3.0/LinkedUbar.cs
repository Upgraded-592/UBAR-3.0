using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Ubar3
{
    /// <summary>
    /// Resolves a Spotify track id (needed only by Spicy Lyrics) through the Linked search service.
    /// Called only when a Spicy Lyrics key is configured, so the track is not sent anywhere otherwise.
    /// </summary>
    public static class LinkedUbar
    {
        private static readonly HttpClient _httpClient = CreateClient();

        private const string BaseUrl = "https://linkedapp.ddns.net";

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("UBAR-Lyrics/1.0");
            return client;
        }

        public static async Task<string?> GetLinkedSpotifyTrackIdAsync(
            string title,
            string artist,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(title) ||
                string.IsNullOrWhiteSpace(artist))
            {
                return null;
            }

            try
            {
                string query = Uri.EscapeDataString(
                    $"{title} {artist}");

                string url =
                    $"{BaseUrl}/api/search?q={query}&type=track&limit=10&sources=spotify";

                using HttpResponseMessage response =
                    await _httpClient.GetAsync(url, cancellationToken);

                if (!response.IsSuccessStatusCode)
                    return null;

                string json = await response.Content.ReadAsStringAsync(cancellationToken);

                using JsonDocument document = JsonDocument.Parse(json);

                return FindLinkedSpotifyTrackId(
                    document.RootElement,
                    title,
                    artist
                );
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Log($"[LinkedUbar] Search failed: {ex.Message}");

                return null;
            }
        }

        private static string? FindLinkedSpotifyTrackId(
            JsonElement element,
            string title,
            string artist
        )
        {
            if (!element.TryGetProperty("results", out JsonElement results) ||
                results.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (JsonElement result in results.EnumerateArray())
            {
                // One malformed entry (a number where a string belongs) must not discard the rest.
                string? platform = StringOf(result, "platform");
                string? returnedTitle = StringOf(result, "title");
                string? returnedArtist = StringOf(result, "artist");
                string? id = StringOf(result, "platformId");

                if (platform != "spotify" || returnedTitle == null || returnedArtist == null)
                    continue;

                // Normalized match: "Song (feat. X)" vs "Song", "A & B" vs "A, B".
                if (LyricsProviderManager.SameTrackText(returnedTitle, title) &&
                    LyricsProviderManager.SameTrackText(returnedArtist, artist) &&
                    IsValidSpotifyTrackId(id))
                {
                    return id;
                }
            }

            return null;
        }

        private static string? StringOf(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(name, out JsonElement value) &&
            value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        private static bool IsValidSpotifyTrackId(string? id)
        {
            return id is { Length: 22 } &&
                id.All(char.IsLetterOrDigit);
        }
    }
}
