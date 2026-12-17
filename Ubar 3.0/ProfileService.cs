using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using UbarShared.Configuration;

namespace Ubar3;

/// <summary>
/// Named workspace profiles (Gaming, Minimal, ...): the general settings plus the module layout, one JSON file
/// each in %LOCALAPPDATA%\UBAR\profiles. Profiles never store this PC's secrets or printer address; switching keeps
/// the current ones. Switching first saves the current state as "Before last switch", so it can be undone.
/// </summary>
internal static class ProfileService
{
    public const string UndoName = "Before last switch";
    private const long MaxBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static string Folder => Path.Combine(SettingsStore.GetLocalStatePath(), "profiles");

    private static string PathFor(string name) => Path.Combine(Folder, name.Trim() + ".json");

    public static List<string> List() => Directory.Exists(Folder)
        ? Directory.GetFiles(Folder, "*.json").Select(f => Path.GetFileNameWithoutExtension(f)!)
            .OrderBy(n => n == UndoName).ThenBy(n => n, StringComparer.OrdinalIgnoreCase).ToList()
        : new List<string>();

    /// <summary>Null when the name can be a profile file name; otherwise the reason it cannot.</summary>
    public static string? ValidateName(string name)
    {
        name = name.Trim();
        if (name.Length == 0) return "Enter a name.";
        if (name.Length > 40) return "Use 40 characters or fewer.";
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.StartsWith('.'))
            return "Names cannot contain \\ / : * ? \" < > | or start with a dot.";
        if (name.Equals(UndoName, StringComparison.OrdinalIgnoreCase))
            return $"\"{UndoName}\" is kept for undo. Choose another name.";
        if (System.Text.RegularExpressions.Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM\d|LPT\d)(\..*)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return "That name is reserved by Windows. Choose another name.";
        return null;
    }

    public static void Save(string name, GeneralSettings general)
    {
        SettingsStore.TryParseGeneralSettings(SettingsStore.SerializeGeneralSettings(general), out var copy, out _);
        copy.WeatherApiKey = string.Empty; // secrets and the printer address stay on this PC
        copy.BambuSerial = string.Empty;
        copy.BambuPrinterIp = string.Empty;
        var node = new JsonObject
        {
            ["General"] = JsonNode.Parse(SettingsStore.SerializeGeneralSettings(copy)),
            ["Layout"] = JsonSerializer.SerializeToNode(SettingsStore.LoadModuleLayout() ?? new List<ModuleLayoutEntry>()),
        };
        Directory.CreateDirectory(Folder);
        File.WriteAllText(PathFor(name), node.ToJsonString(Indented));
    }

    /// <summary>Returns an error message, or null on success.</summary>
    public static string? Delete(string name)
    {
        try { File.Delete(PathFor(name)); return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ex.Message; }
    }

    /// <summary>Raised before a switch reads the current settings, and after it saved the new ones.</summary>
    public static event Action? Applying, Applied;

    /// <summary>Switches to a profile: settings and layout apply live. Returns an error message, or null on success.</summary>
    public static string? Apply(string name)
    {
        Applying?.Invoke();
        string path = PathFor(name);
        if (!File.Exists(path)) return $"Profile \"{name}\" no longer exists.";
        if (new FileInfo(path).Length > MaxBytes) return "The profile file is larger than 1 MB.";

        GeneralSettings general;
        List<ModuleLayoutEntry>? layout;
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path));
            string? generalJson = node?["General"]?.ToJsonString();
            if (generalJson == null || !SettingsStore.TryParseGeneralSettings(generalJson, out general, out _))
                return "The profile file is damaged: no valid settings in it.";
            layout = node?["Layout"]?.Deserialize<List<ModuleLayoutEntry>>();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return $"The profile could not be read: {ex.Message}";
        }

        var current = SettingsStore.LoadGeneralSettings();
        general.WeatherApiKey = current.WeatherApiKey;
        general.BambuSerial = current.BambuSerial;
        general.BambuPrinterIp = current.BambuPrinterIp;

        if (!SettingsStore.SaveGeneralSettings(general)) // the settings file watcher applies it to the bar
            return $"{SettingsStore.GeneralSettingsPath} is locked or read-only.";
        Applied?.Invoke();
        // Undo snapshot only after the new settings saved, so a failed switch keeps the previous undo point.
        // The layout file still holds the old layout here; ApplyLayout below replaces it.
        if (!name.Trim().Equals(UndoName, StringComparison.OrdinalIgnoreCase))
        {
            try { Save(UndoName, current); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Log($"[ProfileService] Undo snapshot not saved: {ex.GetType().Name}");
            }
        }
        if (layout is { Count: > 0 }) App.Modules.ApplyLayout(layout);
        Logger.Log($"[ProfileService] Switched to profile '{name}'");
        return null;
    }
}
