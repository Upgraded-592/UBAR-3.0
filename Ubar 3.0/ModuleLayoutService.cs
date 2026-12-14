using System;
using System.Collections.Generic;
using System.Linq;
using UbarShared.Configuration;

namespace Ubar3;

/// <summary>
/// Persists the bar module layout (order, slot, visibility) to a JSON file
/// in the app's LocalState folder so it survives restarts.
/// Entries are keyed by the module's own string Id, so any registered module
/// round-trips without a central enum.
/// </summary>
internal static class ModuleLayoutService
{
    /// <summary>Saves the given entries to disk.</summary>
    public static void SaveLayout(IEnumerable<ModuleLayoutEntry> entries) =>
        SettingsStore.SaveModuleLayout(entries);

    /// <summary>Finds the saved entry for a given module id, or null.</summary>
    public static ModuleLayoutEntry? GetEntry(string moduleId) =>
        // Case-insensitive: layouts saved by older builds used enum names ("CpuTemp" for "cputemp").
        SettingsStore.LoadModuleLayout()?
            .FirstOrDefault(e => e.Id.Equals(moduleId, StringComparison.OrdinalIgnoreCase));
}
