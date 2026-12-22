using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Windows.Storage;

namespace UbarShared.Configuration;

/// <summary>
/// Centralized configuration store for UBAR and UBAR Settings.
/// Both applications read/write the same JSON files in the app's LocalState folder.
/// </summary>
public static class SettingsStore
{
    private static readonly JsonSerializerOptions s_jsonOpts = new()
    {
        WriteIndented = true,
    };

    private const string ModuleLayoutFileName = "module_layout.json";
    private const string LauncherAppsFileName = "launcher_apps.json";
    private const string GeneralSettingsFileName = "general_settings.json";

    private static readonly Lazy<string> s_statePath = new(ResolveStatePath);

    /// <summary>
    /// Gets the LocalState folder path for the packaged app.
    /// Unpackaged: %LOCALAPPDATA%\UBAR.
    /// </summary>
    public static string GetLocalStatePath() => s_statePath.Value;

    private static string ResolveStatePath()
    {
        // Dev/test override: lets a dev build run with its own settings, apart from an installed UBAR.
        if (Environment.GetEnvironmentVariable("UBAR_STATE_DIR") is { Length: > 0 } overrideDir)
        {
            Directory.CreateDirectory(overrideDir);
            return overrideDir;
        }
        try
        {
            return ApplicationData.Current.LocalFolder.Path;
        }
        catch
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UBAR");
            CopySettingsFromTemp(dir);
            return dir;
        }
    }

    /// <summary>
    /// Older builds kept settings in %TEMP%\UBAR, which Disk Cleanup and Storage Sense can empty.
    /// Copies them once (copy, not move: the old files stay as a backup); never overwrites.
    /// </summary>
    private static void CopySettingsFromTemp(string dir)
    {
        try
        {
            string old = Path.Combine(Path.GetTempPath(), "UBAR");
            Directory.CreateDirectory(dir);
            foreach (string name in new[] { GeneralSettingsFileName, ModuleLayoutFileName, LauncherAppsFileName })
            {
                string src = Path.Combine(old, name);
                string dst = Path.Combine(dir, name);
                if (File.Exists(src) && !File.Exists(dst))
                    File.Copy(src, dst);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: defaults are used for anything that could not be copied.
        }
    }

    private static string GetFilePath(string fileName)
    {
        string dir = GetLocalStatePath();
        if (!Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }
        return Path.Combine(dir, fileName);
    }

    // ============================================================
    // General Settings
    // ============================================================

    /// <summary>Full path of general_settings.json (UBAR watches it to apply edits live).</summary>
    public static string GeneralSettingsPath => GetFilePath(GeneralSettingsFileName);

    /// <summary>Loads settings; on a missing, locked or invalid file returns defaults (an invalid file is backed up first).</summary>
    public static GeneralSettings LoadGeneralSettings()
    {
        if (TryLoadGeneralSettings(out var settings, out bool invalid)) return settings;
        if (invalid)
        {
            // Keep the broken file so a later save cannot destroy the user's edits.
            string path = GeneralSettingsPath;
            try { File.Copy(path, path + $".corrupt-{DateTime.Now:yyyyMMdd-HHmmss}", overwrite: true); } catch { }
        }
        return settings;
    }

    /// <summary>
    /// False when the file is locked or not valid JSON (<paramref name="invalid"/> tells which), so a live
    /// reload can keep the last good settings instead of jumping to defaults mid-edit. A missing file is valid (defaults).
    /// </summary>
    public static bool TryLoadGeneralSettings(out GeneralSettings settings, out bool invalid)
    {
        settings = new GeneralSettings();
        invalid = false;
        string path = GeneralSettingsPath;
        string json;
        try
        {
            if (!File.Exists(path)) return true;
            json = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // locked mid-write by an editor
        }

        invalid = !TryParseGeneralSettings(json, out settings, out _);
        return !invalid;
    }

    /// <summary>Parses settings JSON (a settings file or an imported profile) and normalizes it; never throws.</summary>
    public static bool TryParseGeneralSettings(string json, out GeneralSettings settings, out string error)
    {
        error = string.Empty;
        try
        {
            settings = JsonSerializer.Deserialize<GeneralSettings>(json, s_jsonOpts) ?? new GeneralSettings();
            settings.Appearance ??= new AppearanceSettings();
            settings.Appearance.Normalize();
            settings.WorldClockZones ??= new List<string>();
            settings.Alerts ??= new MetricAlerts();
            return true;
        }
        catch (JsonException ex)
        {
            settings = new GeneralSettings();
            error = ex.Message;
            return false;
        }
    }

    public static string SerializeGeneralSettings(GeneralSettings settings) => JsonSerializer.Serialize(settings, s_jsonOpts);

    /// <summary>Writes the settings file atomically; false when it could not be written.</summary>
    public static bool SaveGeneralSettings(GeneralSettings settings)
    {
        try
        {
            string path = GeneralSettingsPath;
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, SerializeGeneralSettings(settings));
            File.Move(tmp, path, overwrite: true); // atomic: a crash never leaves half a file
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // ============================================================
    // Module Layout
    // ============================================================

    public static List<ModuleLayoutEntry>? LoadModuleLayout()
    {
        try
        {
            string path = GetFilePath(ModuleLayoutFileName);
            if (!File.Exists(path)) return null;

            string json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<List<ModuleLayoutEntry>>(json, s_jsonOpts);
        }
        catch
        {
            return null;
        }
    }

    public static void SaveModuleLayout(IEnumerable<ModuleLayoutEntry> entries)
    {
        try
        {
            string path = GetFilePath(ModuleLayoutFileName);
            var ordered = entries
                .OrderBy(e => (int)e.Slot)
                .ThenBy(e => e.Order)
                .ToList();

            string json = JsonSerializer.Serialize(ordered, s_jsonOpts);
            File.WriteAllText(path, json);
        }
        catch
        {
            // Best effort
        }
    }

    // ============================================================
    // Launcher Apps
    // ============================================================

    public static List<LauncherAppEntry>? LoadLauncherApps()
    {
        try
        {
            string path = GetFilePath(LauncherAppsFileName);
            if (!File.Exists(path)) return null;

            string json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<List<LauncherAppEntry>>(json, s_jsonOpts);
        }
        catch
        {
            return null;
        }
    }

    public static void SaveLauncherApps(IEnumerable<LauncherAppEntry> apps)
    {
        try
        {
            string path = GetFilePath(LauncherAppsFileName);
            string json = JsonSerializer.Serialize(apps.ToList(), s_jsonOpts);
            File.WriteAllText(path, json);
        }
        catch
        {
            // Best effort
        }
    }
}

/// <summary>
/// General UBAR settings that apply to the bar itself.
/// </summary>
public sealed class GeneralSettings
{
    public bool AutoHideOnFullscreen { get; set; } = true;
    public int BarHeightDip { get; set; } = 60;
    public bool ShowClockSeconds { get; set; } = true;
    public int MetricsRefreshSeconds { get; set; } = 2; // CPU, RAM, GPU, network and temperature polling
    public string Theme { get; set; } = "System"; // System, Light, Dark

    // Weather module settings
    public string WeatherApiKey { get; set; } = string.Empty; // Tomorrow.io API key (or set TOMORROW_API_KEY env var)
    public string WeatherLocationMode { get; set; } = "auto"; // "auto" or "manual"
    public string WeatherCityName { get; set; } = string.Empty;
    public double WeatherLatitude { get; set; } = 0;
    public double WeatherLongitude { get; set; } = 0;
    public string WeatherUnits { get; set; } = "metric"; // "metric" or "imperial"
    public int WeatherRefreshInterval { get; set; } = 15; // minutes
    public bool WeatherShowForecast { get; set; } = true;

    // Clock tooltip: extra time zones, as Windows ids ("India Standard Time") or IANA ids ("Asia/Kolkata").
    public List<string> WorldClockZones { get; set; } = new() { "UTC" };

    // Bambu printer module (LAN MQTT). The access code is NOT stored here: it lives in
    // Windows Credential Manager under the generic target "UBAR:Bambu".
    public string BambuPrinterIp { get; set; } = string.Empty;
    public string BambuSerial { get; set; } = string.Empty;

    // Look of the bar. Defaults reproduce the original hardcoded values exactly.
    public AppearanceSettings Appearance { get; set; } = new();

    public MetricAlerts Alerts { get; set; } = new();
}

/// <summary>
/// Warning (orange) and critical (red) levels for the hardware readouts, in percent or °C.
/// Defaults match the colours the modules always used; CPU and RAM usage had none before.
/// </summary>
public sealed class MetricAlerts
{
    public double CpuUsageWarn { get; set; } = 80;
    public double CpuUsageCritical { get; set; } = 95;
    public double RamUsageWarn { get; set; } = 80;
    public double RamUsageCritical { get; set; } = 95;
    public double GpuUsageWarn { get; set; } = 70;
    public double GpuUsageCritical { get; set; } = 90;
    public double VramUsageWarn { get; set; } = 70;
    public double VramUsageCritical { get; set; } = 90;
    public double CpuTempWarn { get; set; } = 75;
    public double CpuTempCritical { get; set; } = 85;
    public double GpuTempWarn { get; set; } = 75;
    public double GpuTempCritical { get; set; } = 85;
}

/// <summary>
/// Appearance tokens for the bar and its modules. Sizes are relative so one
/// knob scales every module the way the original design did.
/// </summary>
public sealed class AppearanceSettings
{
    // Base text size; icons keep their original offsets above it (13, 14, 15, 16 at 12).
    public double TextSize { get; set; } = 12;
    // Empty = system UI font. Icon fonts never change.
    public string FontFamily { get; set; } = string.Empty;
    // Multiplies every corner radius (1 = original, 0 = square).
    public double Roundness { get; set; } = 1;
    public double IconOpacity { get; set; } = 0.8;

    // #AARRGGBB or #RRGGBB. Empty accent = Windows accent colour.
    public string AccentColor { get; set; } = string.Empty;
    public string CardBackground { get; set; } = "#FF202020";
    public string CardForeground { get; set; } = "#FFFFFFFF";
    public string BarBackground { get; set; } = "#00000000";
    public string BarGradientEnd { get; set; } = string.Empty; // empty = solid bar, else a gradient to this colour
    public string BarGradientMiddle { get; set; } = string.Empty; // empty = no middle colour
    public string BarGradientDirection { get; set; } = "Horizontal"; // Horizontal, Vertical or Diagonal
    public bool BarGradientBeat { get; set; } = false; // gradient middle moves with the beat of whatever is playing
    public bool ShowBarBorder { get; set; } = true;

    public double BarPaddingX { get; set; } = 20;
    public double ZoneSpacing { get; set; } = 16;
    public double CenterSpacing { get; set; } = 8;
    public bool GroupSeparators { get; set; } = false;     // thin line between system, status, time and other module groups
    public bool LauncherRunningDots { get; set; } = false; // dot under a launcher whose program is running

    /// <summary>Clamps out-of-range numbers and resets unparsable colours, so a bad edit never breaks the bar.</summary>
    public void Normalize()
    {
        var d = new AppearanceSettings();
        TextSize = Clamp(TextSize, 8, 32, d.TextSize);
        Roundness = Clamp(Roundness, 0, 4, d.Roundness);
        IconOpacity = Clamp(IconOpacity, 0.1, 1, d.IconOpacity);
        BarPaddingX = Clamp(BarPaddingX, 0, 200, d.BarPaddingX);
        ZoneSpacing = Clamp(ZoneSpacing, 0, 100, d.ZoneSpacing);
        CenterSpacing = Clamp(CenterSpacing, 0, 100, d.CenterSpacing);
        FontFamily = (FontFamily ?? string.Empty).Trim();
        AccentColor = string.IsNullOrWhiteSpace(AccentColor) ? string.Empty : (TryParseColor(AccentColor, out _) ? AccentColor.Trim() : string.Empty);
        CardBackground = TryParseColor(CardBackground, out _) ? CardBackground.Trim() : d.CardBackground;
        CardForeground = TryParseColor(CardForeground, out _) ? CardForeground.Trim() : d.CardForeground;
        BarBackground = TryParseColor(BarBackground, out _) ? BarBackground.Trim() : d.BarBackground;
        BarGradientEnd = TryParseColor(BarGradientEnd, out _) ? BarGradientEnd.Trim() : string.Empty;
        BarGradientMiddle = TryParseColor(BarGradientMiddle, out _) ? BarGradientMiddle.Trim() : string.Empty;
        BarGradientDirection = BarGradientDirection is "Vertical" or "Diagonal" ? BarGradientDirection : d.BarGradientDirection;
    }

    private static double Clamp(double v, double min, double max, double fallback) =>
        double.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;

    /// <summary>Parses #RRGGBB or #AARRGGBB into (a, r, g, b).</summary>
    public static bool TryParseColor(string? text, out (byte A, byte R, byte G, byte B) argb)
    {
        argb = default;
        string s = (text ?? string.Empty).Trim().TrimStart('#');
        if (s.Length == 6) s = "FF" + s;
        if (s.Length != 8 || !uint.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out uint v)) return false;
        argb = ((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);
        return true;
    }
}

/// <summary>
/// Persisted module layout entry (shared between UBAR and Settings).
/// </summary>
public sealed class ModuleLayoutEntry
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Glyph { get; set; } = string.Empty;
    public ModuleSlot Slot { get; set; }
    public int Order { get; set; }
    public bool IsVisible { get; set; } = true;
}

/// <summary>
/// Module slot alignment (matches UBAR's ModuleAlignment).
/// </summary>
public enum ModuleSlot
{
    Left = 0,
    Center = 1,
    Right = 2,
}

/// <summary>
/// Launcher app entry (shared between UBAR and Settings).
/// </summary>
public sealed class LauncherAppEntry
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Glyph { get; set; } = "\uE8B7";
    public string ImagePath { get; set; } = string.Empty;
    public string Command { get; set; } = string.Empty;
    public string Arguments { get; set; } = string.Empty;
    public bool IsVisible { get; set; } = true;
}