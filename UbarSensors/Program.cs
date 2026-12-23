using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using LibreHardwareMonitor.Hardware;
using UbarShared;

namespace UbarSensors;

/// <summary>
/// Serves the CPU temperature to the (non-elevated) bar over a read-only named pipe.
/// One line per connection, see <see cref="SensorsPipe"/>. Accepts no input.
/// </summary>
internal static class Program
{
    private static readonly string LogPath = Path.Combine(Path.GetTempPath(), "UBAR", "sensors.log");

    private static void Main()
    {
        using var single = new Mutex(true, @"Local\UBAR.Sensors.Single", out bool first);
        if (!first) return;

        var computer = new Computer { IsCpuEnabled = true };
        computer.Open();
        var cpu = computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
        Log($"Started. CPU: {cpu?.Name ?? "none"}. Admin: {IsAdmin()}");

        // Only the user who started the helper may connect. The bar runs as the same
        // user at medium integrity; reading from a high-integrity pipe is allowed.
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.ReadWrite, AccessControlType.Allow));

        bool? lastHadReading = null; // log only when availability changes
        while (true)
        {
            try
            {
                using var server = NamedPipeServerStreamAcl.Create(SensorsPipe.Name, PipeDirection.Out, 1,
                    PipeTransmissionMode.Byte, PipeOptions.None, 0, 0, security);
                server.WaitForConnection();

                double? temp = ReadCpuTemp(cpu);
                if (lastHadReading != temp.HasValue)
                {
                    Log(temp.HasValue ? $"Reading OK ({temp:F1} C)" : "No CPU temperature sensor. Is the PawnIO driver installed?");
                    lastHadReading = temp.HasValue;
                }

                using var writer = new StreamWriter(server) { AutoFlush = true };
                writer.WriteLine(SensorsPipe.FormatCpuTemp(temp));
            }
            catch (IOException) { /* client went away mid-write: serve the next one */ }
            catch (Exception ex)
            {
                Log($"Pipe error: {ex.Message}");
                Thread.Sleep(1000); // don't spin if the pipe can't be created
            }
        }
    }

    private static double? ReadCpuTemp(IHardware? cpu)
    {
        if (cpu == null) return null;
        cpu.Update();
        var temps = cpu.Sensors.Where(s => s.SensorType == SensorType.Temperature && s.Value.HasValue).ToList();
        // AMD: "Core (Tctl/Tdie)", Intel: "CPU Package". Fall back to the hottest sensor.
        var preferred = temps.FirstOrDefault(s => s.Name.Contains("Tctl") || s.Name.Contains("Package"));
        return (preferred ?? temps.MaxBy(s => s.Value))?.Value;
    }

    private static bool IsAdmin() =>
        new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    private static void Log(string msg)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}{Environment.NewLine}");
        }
        catch (IOException) { }
    }
}
