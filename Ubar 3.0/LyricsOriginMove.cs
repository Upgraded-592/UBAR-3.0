using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace Ubar3;

/// <summary>
/// The lyrics player's page address was https://ubar.lyrics up to 3.0.7. The browser engine keeps saved data
/// (settings, per-song sync, own TTML files) per address, so it is copied to the new one, once. The old copy stays.
/// </summary>
internal static class LyricsOriginMove
{
    internal const string OldOrigin = "https://ubar.lyrics";

    /// <summary>
    /// Reads the old data and has the next page load fill in whatever the new address does not have yet.
    /// Call before the first real navigation; requests to OldOrigin must be answered by the caller, never by the network.
    /// </summary>
    internal static async Task PrepareAsync(CoreWebView2 core, string dataFolder, string newOrigin)
    {
        string done = Path.Combine(dataFolder, "moved-from-ubar.lyrics");
        if (File.Exists(done))
            return;

        var loaded = new TaskCompletionSource();
        void OnOldLoaded(CoreWebView2 s, CoreWebView2NavigationCompletedEventArgs e) => loaded.TrySetResult();
        core.NavigationCompleted += OnOldLoaded;
        core.Navigate(OldOrigin + "/");
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        core.NavigationCompleted -= OnOldLoaded;

        // A JSON string literal, so it can go into the script as it is. Never log it: it can hold an API key.
        string saved = await core.ExecuteScriptAsync(
            $"location.origin === '{OldOrigin}' ? JSON.stringify(localStorage) : null");
        if (saved == "null")
            throw new InvalidOperationException("the old address did not load");

        string script = await core.AddScriptToExecuteOnDocumentCreatedAsync(
            $"if (location.origin === '{newOrigin}') for (const [k, v] of Object.entries(JSON.parse({saved})))"
            + " if (localStorage.getItem(k) === null) localStorage.setItem(k, v);");

        async void OnNewLoaded(CoreWebView2 s, CoreWebView2NavigationCompletedEventArgs e)
        {
            core.NavigationCompleted -= OnNewLoaded;
            core.RemoveScriptToExecuteOnDocumentCreated(script);
            try
            {
                if (e.IsSuccess) await File.WriteAllTextAsync(done, "");
            }
            catch (Exception ex) { Logger.Log($"[LyricsWeb] Move marker not saved: {ex.Message}"); } // copies again next time, harmless
        }
        core.NavigationCompleted += OnNewLoaded;
    }
}
