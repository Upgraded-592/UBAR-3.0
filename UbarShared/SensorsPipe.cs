using System.Globalization;

namespace UbarShared;

/// <summary>
/// Wire format between the elevated UbarSensors helper and the bar.
/// The helper writes one line per connection, "cpu=&lt;celsius&gt;" (invariant culture),
/// or "cpu=" when it has no reading. The bar only reads; the pipe accepts no commands.
/// </summary>
public static class SensorsPipe
{
    public const string Name = "UBAR.Sensors";

    public static string FormatCpuTemp(double? celsius) =>
        "cpu=" + (celsius.HasValue ? celsius.Value.ToString("F1", CultureInfo.InvariantCulture) : "");

    public static double? ParseCpuTemp(string? line)
    {
        if (line == null || !line.StartsWith("cpu=", StringComparison.Ordinal)) return null;
        if (!double.TryParse(line.AsSpan(4), NumberStyles.Float, CultureInfo.InvariantCulture, out double c)) return null;
        return c is > -50 and < 150 ? c : null; // reject sensor garbage
    }
}
