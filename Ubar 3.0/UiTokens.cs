using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using UbarShared.Configuration;
using Windows.UI;

namespace Ubar3;

/// <summary>
/// Single source of the bar's look. Modules take sizes, radii and brushes from here
/// instead of literals; <see cref="Apply"/> re-styles every live element when
/// general_settings.json changes, so no restart is needed.
/// </summary>
internal static class UiTokens
{
    // Fixed semantic colours: they signal state (danger, fault), not style.
    public static readonly Color DangerColor = Color.FromArgb(255, 232, 17, 35);
    public static readonly Color ExitHoverColor = Color.FromArgb(255, 255, 77, 77);
    public static readonly Color FaultColor = Color.FromArgb(60, 255, 60, 60);
    private static readonly Color FallbackAccent = Color.FromArgb(255, 0, 120, 212); // Windows default blue

    // Shared brushes: changing .Color repaints every element that uses them.
    public static readonly SolidColorBrush CardBackground = new(Color.FromArgb(255, 32, 32, 32));
    public static readonly SolidColorBrush CardForeground = new(Color.FromArgb(255, 255, 255, 255));
    private static readonly SolidColorBrush s_accentOverride = new(FallbackAccent);
    // Start, middle, end stops; all the same colour = solid bar.
    public static readonly LinearGradientBrush BarBackground = new()
    {
        GradientStops = { new GradientStop { Offset = 0 }, new GradientStop { Offset = 0.5 }, new GradientStop { Offset = 1 } },
    };

    public static GeneralSettings General { get; private set; } = new();
    public static AppearanceSettings Current => General.Appearance;
    public static int BarHeight => Math.Clamp(General.BarHeightDip, 24, 200);

    /// <summary>Raised on the UI thread after new settings are applied.</summary>
    public static event Action? Changed;

    private static event Action? s_restyle;
    private static DispatcherQueueTimer? s_reloadTimer;
    private static FileSystemWatcher? s_watcher;
    /// <summary>Loads settings and starts watching the file. Call once on the UI thread, before modules build their views.</summary>
    public static void Initialize()
    {
        General = SettingsStore.LoadGeneralSettings();
        UpdateBrushes();

        var dq = DispatcherQueue.GetForCurrentThread();
        var timer = dq.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(250); // editors write in bursts
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            // A half-typed or invalid file keeps the current look; the next valid save applies.
            if (SettingsStore.TryLoadGeneralSettings(out var s, out bool invalid)) Apply(s);
            else Logger.Log($"[UiTokens] general_settings.json {(invalid ? "is not valid JSON" : "is locked")}; keeping current appearance.");
        };
        s_reloadTimer = timer;

        try
        {
            string path = SettingsStore.GeneralSettingsPath;
            s_watcher = new FileSystemWatcher(Path.GetDirectoryName(path)!, Path.GetFileName(path))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            };
            void Kick() => dq.TryEnqueue(() => { timer.Stop(); timer.Start(); });
            s_watcher.Changed += (_, _) => Kick();
            s_watcher.Created += (_, _) => Kick();
            s_watcher.Renamed += (_, _) => Kick(); // atomic saves arrive as a rename
            s_watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            Logger.Log($"[UiTokens] Settings watcher unavailable, live reload off: {ex.Message}");
        }
    }

    /// <summary>Applies new settings to every live bound element. UI thread only.</summary>
    public static void Apply(GeneralSettings settings)
    {
        General = settings;
        UpdateBrushes();
        s_restyle?.Invoke();
        Changed?.Invoke();
    }

    /// <summary>
    /// Applies <paramref name="apply"/> now, on every load, and on every settings change while loaded.
    /// Subscribed only while in the tree: a weak reference would hold just the C# wrapper, which can be
    /// collected while the XAML element is still on screen; detached elements stay collectable.
    /// </summary>
    public static T Bind<T>(T element, Action<T> apply) where T : FrameworkElement
    {
        void Restyle()
        {
            try { apply(element); }
            catch (Exception ex) { Logger.Log($"[UiTokens] Re-style failed for {element.GetType().Name}: {ex.Message}"); }
        }
        bool subscribed = false;
        void Subscribe() { if (!subscribed) { s_restyle += Restyle; subscribed = true; } }

        apply(element);
        element.Loaded += (_, _) => { Restyle(); Subscribe(); }; // catches changes made while hidden
        element.Unloaded += (_, _) => { if (subscribed) { s_restyle -= Restyle; subscribed = false; } };
        if (element.IsLoaded) Subscribe();
        return element;
    }

    /// <summary>
    /// Bar text: base size + <paramref name="offset"/>, user font family. A fixed
    /// <paramref name="width"/> (designed at size 12) grows with the text so readouts never clip.
    /// </summary>
    public static TextBlock Text(TextBlock t, double offset = 0, double width = double.NaN) => Bind(t, x =>
    {
        x.FontSize = Current.TextSize + offset;
        if (!double.IsNaN(width)) x.Width = Math.Ceiling(width * Current.TextSize / 12);
        if (string.IsNullOrEmpty(Current.FontFamily)) x.ClearValue(TextBlock.FontFamilyProperty);
        else x.FontFamily = new FontFamily(Current.FontFamily);
    });

    /// <summary>Icon glyph: base size + <paramref name="offset"/> (original design: 13 = +1 ... 16 = +4).</summary>
    public static FontIcon Icon(FontIcon i, double offset = 1, bool dim = false)
    {
        double applied = double.NaN;
        return Bind(i, x =>
        {
            x.FontSize = Current.TextSize + offset;
            // Some modules set opacity to show state (disk busy, timer paused): only re-dim icons still at the value we last set.
            if (dim && (double.IsNaN(applied) || Math.Abs(x.Opacity - applied) < 0.001))
            {
                x.Opacity = Current.IconOpacity;
                applied = Current.IconOpacity;
            }
        });
    }

    /// <summary>Corner radius scaled by the Roundness token.</summary>
    public static T Round<T>(T element, double radius) where T : FrameworkElement => Bind(element, x =>
    {
        var r = new CornerRadius(radius * Current.Roundness);
        switch (x)
        {
            case Border b: b.CornerRadius = r; break;
            case Control c: c.CornerRadius = r; break;
            case Grid g: g.CornerRadius = r; break;
            case StackPanel s: s.CornerRadius = r; break;
        }
    });

    private static void UpdateBrushes()
    {
        var a = Current;
        CardBackground.Color = ToColor(a.CardBackground, Color.FromArgb(255, 32, 32, 32));
        CardForeground.Color = ToColor(a.CardForeground, Color.FromArgb(255, 255, 255, 255));
        var barStart = ToColor(a.BarBackground, Color.FromArgb(0, 0, 0, 0));
        var barEnd = ToColor(a.BarGradientEnd, barStart);
        // No middle colour: the midpoint of start and end, which looks the same as a two-stop gradient.
        var barMid = ToColor(a.BarGradientEnd.Length > 0 ? a.BarGradientMiddle : "", Color.FromArgb((byte)((barStart.A + barEnd.A) / 2), (byte)((barStart.R + barEnd.R) / 2),
            (byte)((barStart.G + barEnd.G) / 2), (byte)((barStart.B + barEnd.B) / 2)));
        BarBackground.GradientStops[0].Color = barStart;
        BarBackground.GradientStops[1].Color = barMid;
        BarBackground.GradientStops[2].Color = barEnd;
        BarBackground.StartPoint = new Windows.Foundation.Point(0, a.BarGradientDirection == "Horizontal" ? 0.5 : 0);
        BarBackground.EndPoint = a.BarGradientDirection switch
        {
            "Vertical" => new Windows.Foundation.Point(0, 1),
            "Diagonal" => new Windows.Foundation.Point(1, 1),
            _ => new Windows.Foundation.Point(1, 0.5),
        };
        s_accentOverride.Color = ToColor(a.AccentColor, FallbackAccent);
    }

    /// <summary>User accent, or the Windows theme accent brush when none is set. Re-read it inside a Bind.</summary>
    public static Brush AccentBrush
    {
        get
        {
            if (!string.IsNullOrEmpty(Current.AccentColor)) return s_accentOverride;
            try
            {
                if (Application.Current?.Resources.TryGetValue("AccentFillColorDefaultBrush", out var v) == true && v is Brush b) return b;
            }
            catch { }
            return s_accentOverride; // holds FallbackAccent when no override is set
        }
    }

    private static Color ToColor(string text, Color fallback) =>
        AppearanceSettings.TryParseColor(text, out var c) ? Color.FromArgb(c.A, c.R, c.G, c.B) : fallback;
}
