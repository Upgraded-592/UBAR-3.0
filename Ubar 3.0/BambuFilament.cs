using System.Globalization;
using System.Text.Json;

namespace Ubar3;

/// <summary>One loaded AMS slot. Remain is the printer's whole-percent estimate, -1 when it cannot tell (spool without a Bambu tag).</summary>
public sealed record FilamentSlot(string Name, string Type, string Color, int Remain, int SpoolGrams, bool Active)
{
    public int? GramsLeft => Remain is >= 0 and <= 100 && SpoolGrams > 0 ? SpoolGrams * Remain / 100 : null;
    public int? GramsUsed => SpoolGrams - GramsLeft;
}

/// <summary>Collects AMS slots from "print.ams" reports. Reports can be partial, so fields merge per slot.</summary>
public sealed class BambuFilament
{
    private readonly SortedDictionary<int, FilamentSlot> _slots = new(); // key = the printer's global tray number
    private string? _now;

    public FilamentSlot[] Slots => _slots.Select(s => s.Value with { Active = s.Key.ToString() == _now }).ToArray();

    public void Merge(JsonElement report)
    {
        if (report.ValueKind != JsonValueKind.Object) return;
        _now = Text(report, "tray_now") ?? _now;

        if (report.TryGetProperty("ams", out var units) && units.ValueKind == JsonValueKind.Array)
            foreach (var unit in units.EnumerateArray())
            {
                if (!int.TryParse(Text(unit, "id"), out int ams) || !unit.TryGetProperty("tray", out var trays) || trays.ValueKind != JsonValueKind.Array) continue;
                foreach (var t in trays.EnumerateArray())
                {
                    if (!int.TryParse(Text(t, "id"), out int tray)) continue;
                    bool single = ams >= 128; // AMS HT: one slot, numbered from 128
                    int key = single ? ams : ams * 4 + tray;
                    var old = _slots.GetValueOrDefault(key)
                        ?? new FilamentSlot(single ? $"HT-{(char)('A' + ams - 128)}" : $"{(char)('A' + ams)}{tray + 1}", "", "", -1, 0, false);
                    string? type = Text(t, "tray_sub_brands") is { Length: > 0 } brand ? brand : Text(t, "tray_type");
                    _slots[key] = old with
                    {
                        Type = type ?? old.Type,
                        Color = Text(t, "tray_color") ?? old.Color,
                        Remain = int.TryParse(Text(t, "remain"), out int r) ? r : old.Remain,
                        SpoolGrams = int.TryParse(Text(t, "tray_weight"), out int w) ? w : old.SpoolGrams,
                    };
                }
            }

        // Hex bit mask of slots that hold a spool; drops the ones taken out.
        if (long.TryParse(Text(report, "tray_exist_bits"), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long bits))
            foreach (int key in _slots.Keys.Where(k => k < 16 && (bits >> k & 1) == 0).ToArray()) _slots.Remove(key);
    }

    // The printer sends numbers as strings in some fields and as numbers in others.
    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.String or JsonValueKind.Number ? v.ToString() : null;
}
