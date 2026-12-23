using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Management;
using System.Net.NetworkInformation;
using UbarShared;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Threading;
using Microsoft.UI.Dispatching;
using Windows.Devices.Power;
using Windows.System.Power;

namespace Ubar3;

/// <summary>
/// Extended system metrics including battery, CPU/GPU temperatures, and GPU usage.
/// </summary>
public readonly record struct ExtendedSystemMetrics(
    double CpuUsage,
    double RamUsage,
    double? BatteryPercent,
    BatteryStatus? BatteryStatus,
    double? CpuTemperatureCelsius,
    double? GpuTemperatureCelsius,
    double? GpuUsagePercent,
    double? GpuMemoryUsagePercent,
    string? GpuName,
    double NetDownBytesPerSec,
    double NetUpBytesPerSec
);

/// <summary>
/// Battery status enum matching Windows.System.Power.BatteryStatus
/// </summary>
public enum BatteryStatus
{
    NotPresent = 0,
    Discharging = 1,
    Idle = 2,
    Charging = 3,
    Full = 4
}

/// <summary>
/// Collects extended system metrics: CPU, RAM, Battery, CPU/GPU temps, GPU usage.
/// Uses a single shared DispatcherQueueTimer. Subscribe/Unsubscribe from modules.
/// Implements IMetricsService for basic CPU/RAM metrics compatibility.
/// </summary>
public sealed class HardwareMonitoringService : IMetricsService
{
    // ---- Win32 imports for CPU usage ----
    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(
        out FILETIME lpIdleTime,
        out FILETIME lpKernelTime,
        out FILETIME lpUserTime);

    // ---- State ----
    private readonly DispatcherQueueTimer _timer;
    private int _basicSubscriberCount;
    private int _extendedSubscriberCount;
    private FILETIME _prevIdle, _prevKernel, _prevUser;
    private event Action<SystemMetrics>? _basicHandlers;
    private event Action<ExtendedSystemMetrics>? _extendedHandlers;

    // WMI queries cached
    private ManagementObjectSearcher? _cpuTempSearcher;
    private ManagementObjectSearcher? _gpuSearcher;
    private ManagementObjectSearcher? _gpuEngineSearcher;
    private ManagementObjectSearcher? _gpuAdapterMemorySearcher;
    private string? _cachedGpuName;
    // Primary GPU from DXGI (null if detection failed)
    private string? _gpuLuidTag;
    private ulong _gpuTotalMemoryBytes;
    private GpuVendor _gpuVendor = GpuVendor.Unknown;
    private bool _gpuUsageQueryBroken;
    private bool _gpuMemoryQueryBroken;
    private bool _acpiTempBroken;
    private bool _readingSensors; // UI thread only

    private enum GpuVendor
    {
        Unknown,
        Intel,
        Nvidia,
        Amd,
        Microsoft // Basic Render / RemoteFX
    }

    public HardwareMonitoringService()
    {
        // Seed initial CPU times
        GetSystemTimes(out _prevIdle, out _prevKernel, out _prevUser);

        _timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _timer.Interval = RefreshInterval();
        UiTokens.Changed += () => _timer.Interval = RefreshInterval();
        _timer.Tick += OnTick;

        // Initialize WMI queries
        InitializeWmi();
        InitializeGpuCounters();
    }

    private static TimeSpan RefreshInterval() => TimeSpan.FromSeconds(Math.Clamp(UiTokens.General.MetricsRefreshSeconds, 1, 10));

    private void InitializeWmi()
    {
        try
        {
            // CPU Temperature: MSAcpi_ThermalZoneTemperature (returns tenths of Kelvin)
            var scope = new ManagementScope(@"root\wmi");
            _cpuTempSearcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature"));
        }
        catch (Exception ex)
        {
            Logger.Log($"[HardwareMonitoringService] WMI CPU temp init failed: {ex.Message}");
        }

        try
        {
            // GPU info: Win32_VideoController
            _gpuSearcher = new ManagementObjectSearcher("SELECT Name, AdapterRAM, DriverVersion FROM Win32_VideoController");
        }
        catch (Exception ex)
        {
            Logger.Log($"[HardwareMonitoringService] WMI GPU init failed: {ex.Message}");
        }
    }

    private void InitializeGpuCounters()
    {
        // 1) DXGI gives us the real primary adapter: name, LUID (to match perf
        //    counter instances) and the actual memory pools.
        var gpu = DxgiInterop.TryGetPrimaryGpu();
        if (gpu != null)
        {
            _cachedGpuName = gpu.Name;
            _gpuLuidTag = gpu.LuidTag;
            _gpuTotalMemoryBytes = gpu.DedicatedVideoBytes + gpu.SharedSystemBytes;
            _gpuVendor = gpu.VendorId switch
            {
                0x8086 => GpuVendor.Intel,
                0x10DE => GpuVendor.Nvidia,
                0x1002 or 0x1022 => GpuVendor.Amd,
                _ => GpuVendor.Unknown
            };
            Logger.Log($"[HardwareMonitoringService] DXGI primary GPU: {gpu.Name} ({gpu.LuidTag}), vendor={_gpuVendor}, dedicated={gpu.DedicatedVideoBytes / 1048576}MB, shared={gpu.SharedSystemBytes / 1048576}MB");
        }
        else
        {
            Logger.Log("[HardwareMonitoringService] DXGI GPU detection failed; falling back to WMI name lookup.");
        }

        // 2) The Win32_PerfFormattedData_GPUPerformanceCounters classes are what
        //    Task Manager reads. Unlike PerformanceCounterCategory names, WMI
        //    class names are not localized, so they work on every locale.
        //    ("GPU Engine" / "GPU Adapter Memory" are multi-instance categories,
        //    so PerformanceCounterCategory.GetCounters() without an instance
        //    name throws — that approach cannot work here.)
        try
        {
            _gpuEngineSearcher = new ManagementObjectSearcher(
                "SELECT Name, UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine");
        }
        catch (Exception ex)
        {
            Logger.Log($"[HardwareMonitoringService] GPUEngine searcher init failed: {ex.Message}");
        }

        try
        {
            _gpuAdapterMemorySearcher = new ManagementObjectSearcher(
                "SELECT Name, DedicatedUsage, SharedUsage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUAdapterMemory");
        }
        catch (Exception ex)
        {
            Logger.Log($"[HardwareMonitoringService] GPUAdapterMemory searcher init failed: {ex.Message}");
        }
    }

    // ---- IMetricsService implementation (basic CPU/RAM) ----
    public void Subscribe(Action<SystemMetrics> handler)
    {
        _basicHandlers += handler;
        _basicSubscriberCount++;
        if (_basicSubscriberCount == 1 && _extendedSubscriberCount == 0) _timer.Start();
    }

    public void Unsubscribe(Action<SystemMetrics> handler)
    {
        _basicHandlers -= handler;
        _basicSubscriberCount = Math.Max(0, _basicSubscriberCount - 1);
        if (_basicSubscriberCount == 0 && _extendedSubscriberCount == 0) _timer.Stop();
    }

    // ---- Extended metrics subscription ----
    /// <summary>Subscribe to extended metrics (battery, temps, GPU).</summary>
    public void SubscribeExtended(Action<ExtendedSystemMetrics> handler)
    {
        _extendedHandlers += handler;
        _extendedSubscriberCount++;
        if (_extendedSubscriberCount == 1 && _basicSubscriberCount == 0) _timer.Start();
    }

    /// <summary>Unsubscribe from extended metrics.</summary>
    public void UnsubscribeExtended(Action<ExtendedSystemMetrics> handler)
    {
        _extendedHandlers -= handler;
        _extendedSubscriberCount = Math.Max(0, _extendedSubscriberCount - 1);
        if (_extendedSubscriberCount == 0 && _basicSubscriberCount == 0) _timer.Stop();
    }

    public void Dispose()
    {
        _timer.Stop();
        _gpuEngineSearcher?.Dispose();
        _gpuAdapterMemorySearcher?.Dispose();
        _cpuTempSearcher?.Dispose();
        _gpuSearcher?.Dispose();
    }

    private async void OnTick(object? sender, object e)
    {
        try
        {
            double cpuUsage = GetCpuUsage();
            double ramUsage = GetRamUsage();

            var basicMetrics = new SystemMetrics(cpuUsage, ramUsage);
            _basicHandlers?.Invoke(basicMetrics);

            // Skip while the previous slow read is still running, so reads never pile up at short intervals.
            if (_extendedHandlers != null && !_readingSensors)
            {
                _readingSensors = true;
                try
                {
                    UpdateNetworkRates();
                    // The GPU engine WMI query alone takes ~0.4 s: read every slow sensor off the UI thread.
                    var (cpuTemp, gpuTemp, gpuUsage, gpuMemory) = await Task.Run(() =>
                        (GetCpuTemperature(), GetGpuTemperature(), GetGpuUsage(), GetGpuMemoryUsage()));
                    var extendedMetrics = new ExtendedSystemMetrics(
                        CpuUsage: cpuUsage,
                        RamUsage: ramUsage,
                        BatteryPercent: await GetBatteryPercentAsync(),
                        BatteryStatus: await GetBatteryStatusAsync(),
                        CpuTemperatureCelsius: cpuTemp,
                        GpuTemperatureCelsius: gpuTemp,
                        GpuUsagePercent: gpuUsage,
                        GpuMemoryUsagePercent: gpuMemory,
                        GpuName: GetGpuName(),
                        NetDownBytesPerSec: _netDown,
                        NetUpBytesPerSec: _netUp
                    );
                    _extendedHandlers?.Invoke(extendedMetrics); // the last subscriber may leave during the awaits above
                }
                finally { _readingSensors = false; }
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"[HardwareMonitoringService] Tick error: {ex.Message}");
        }
    }

    private double GetCpuUsage()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return 0;

        ulong i = ToUlong(idle), pi = ToUlong(_prevIdle);
        ulong k = ToUlong(kernel), pk = ToUlong(_prevKernel);
        ulong u = ToUlong(user), pu = ToUlong(_prevUser);

        _prevIdle = idle; _prevKernel = kernel; _prevUser = user;

        ulong total = (k - pk) + (u - pu);
        if (total == 0) return 0;
        ulong active = total - (i - pi);
        return Math.Clamp(active * 100.0 / total, 0, 100);
    }

    private static double GetRamUsage()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        return GlobalMemoryStatusEx(ref m) ? m.dwMemoryLoad : 0;
    }

    private static async Task<double?> GetBatteryPercentAsync()
    {
        try
        {
            var battery = Battery.AggregateBattery;
            if (battery == null) return null;

            var report = battery.GetReport();
            if (report.FullChargeCapacityInMilliwattHours.HasValue &&
                report.RemainingCapacityInMilliwattHours.HasValue &&
                report.FullChargeCapacityInMilliwattHours.Value > 0)
            {
                return (double)report.RemainingCapacityInMilliwattHours.Value /
                       report.FullChargeCapacityInMilliwattHours.Value * 100.0;
            }
            return null;
        }
        catch (Exception ex)
        {
            Logger.Log($"[HardwareMonitoringService] Battery percent error: {ex.Message}");
            return null;
        }
    }

    private static async Task<BatteryStatus?> GetBatteryStatusAsync()
    {
        try
        {
            var battery = Battery.AggregateBattery;
            if (battery == null) return null;

            var status = battery.GetReport().Status;
            return status switch
            {
                Windows.System.Power.BatteryStatus.NotPresent => BatteryStatus.NotPresent,
                Windows.System.Power.BatteryStatus.Discharging => BatteryStatus.Discharging,
                Windows.System.Power.BatteryStatus.Idle => BatteryStatus.Idle,
                Windows.System.Power.BatteryStatus.Charging => BatteryStatus.Charging,
                _ => null
            };
        }
        catch (Exception ex)
        {
            Logger.Log($"[HardwareMonitoringService] Battery status error: {ex.Message}");
            return null;
        }
    }

    // Source 1: the elevated UbarSensors helper (LibreHardwareMonitor) over a named pipe.
    // It is the only source that works on desktop boards without ACPI thermal zones,
    // and it lets the bar itself run without admin.
    private static double? ReadSensorsPipe()
    {
        // Runs on the thread pool (see OnTick), so the connect timeout never blocks the UI.
        try
        {
            using var pipe = new NamedPipeClientStream(".", SensorsPipe.Name, PipeDirection.In);
            pipe.Connect(200);
            using var reader = new StreamReader(pipe);
            return SensorsPipe.ParseCpuTemp(reader.ReadLine());
        }
        catch (Exception) { return null; }
    }

    private double? GetCpuTemperature()
    {
        var fromHelper = ReadSensorsPipe();
        if (fromHelper.HasValue) return fromHelper;

        // Source 2: ACPI thermal zone (laptops / OEM boards). Disabled after its first
        // failure: firmware without a zone reports "Not supported" forever.
        if (_cpuTempSearcher == null || _acpiTempBroken) return null;
        try
        {
            foreach (ManagementObject obj in _cpuTempSearcher.Get())
            {
                // CurrentTemperature is in tenths of Kelvin
                if (obj["CurrentTemperature"] is uint tempKelvinTenths)
                {
                    double tempCelsius = tempKelvinTenths / 10.0 - 273.15;
                    if (tempCelsius > -50 && tempCelsius < 150) // Sanity check
                        return tempCelsius;
                }
            }
            return null;
        }
        catch (Exception ex)
        {
            _acpiTempBroken = true;
            Logger.Log($"[HardwareMonitoringService] ACPI CPU temp unavailable ({ex.Message}); using UbarSensors helper only.");
            return null;
        }
    }

    // ---- NVML (NVIDIA driver library, no admin needed) ----
    [DllImport("nvml.dll", EntryPoint = "nvmlInit_v2")] private static extern int NvmlInit();
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetHandleByIndex_v2")] private static extern int NvmlGetHandle(uint index, out IntPtr device);
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetTemperature")] private static extern int NvmlGetTemp(IntPtr device, int sensor, out uint temp);

    private IntPtr _nvmlDevice;
    private bool _nvmlTried;

    private double? GetGpuTemperature()
    {
        if (_gpuVendor != GpuVendor.Nvidia) return null; // AMD/Intel: no non-admin API (shortcut: add ADLX when needed)
        if (!_nvmlTried)
        {
            _nvmlTried = true;
            try
            {
                // Index 0 = the first NVIDIA GPU, which is the DXGI primary on single-GPU systems.
                if (NvmlInit() != 0 || NvmlGetHandle(0, out _nvmlDevice) != 0) _nvmlDevice = IntPtr.Zero;
            }
            catch (Exception ex)
            {
                _nvmlDevice = IntPtr.Zero;
                Logger.Log($"[HardwareMonitoringService] NVML unavailable: {ex.Message}");
            }
        }
        if (_nvmlDevice == IntPtr.Zero) return null;
        return NvmlGetTemp(_nvmlDevice, 0 /* NVML_TEMPERATURE_GPU */, out uint t) == 0 ? t : null;
    }

    // ---- Network throughput ----
    private long _prevRx = -1, _prevTx = -1;
    private long _prevNetTicks;
    private double _netDown, _netUp;

    private void UpdateNetworkRates()
    {
        long rx = 0, tx = 0;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var s = nic.GetIPStatistics();
                rx += s.BytesReceived;
                tx += s.BytesSent;
            }
        }
        catch (Exception) { return; }

        long now = Environment.TickCount64;
        if (_prevRx >= 0 && now > _prevNetTicks)
        {
            double secs = (now - _prevNetTicks) / 1000.0;
            // Clamp at 0: an adapter going down makes the totals drop.
            _netDown = Math.Max(0, (rx - _prevRx) / secs);
            _netUp = Math.Max(0, (tx - _prevTx) / secs);
        }
        _prevRx = rx; _prevTx = tx; _prevNetTicks = now;
    }

    private double? GetGpuUsage()
    {
        if (_gpuEngineSearcher == null || _gpuUsageQueryBroken) return null;
        try
        {
            // One row per (process, engine). Sum per engine across processes,
            // then report the busiest engine — the same semantics Task Manager
            // uses for its headline GPU percentage.
            var perEngine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

            foreach (ManagementObject obj in _gpuEngineSearcher.Get())
            {
                using (obj)
                {
                    var name = obj["Name"] as string;
                    if (string.IsNullOrEmpty(name)) continue;
                    if (_gpuLuidTag != null && !name.Contains(_gpuLuidTag, StringComparison.OrdinalIgnoreCase)) continue;

                    int eng = name.IndexOf("_eng_", StringComparison.Ordinal);
                    string key = eng >= 0 ? name[(eng + 1)..] : name;

                    double util = Convert.ToDouble(obj["UtilizationPercentage"]);
                    perEngine.TryGetValue(key, out double cur);
                    perEngine[key] = cur + util;
                }
            }

            if (perEngine.Count == 0) return null;

            double max = 0;
            foreach (var v in perEngine.Values) if (v > max) max = v;
            return Math.Clamp(max, 0, 100);
        }
        catch (Exception ex)
        {
            _gpuUsageQueryBroken = true; // don't spam the log every tick
            Logger.Log($"[HardwareMonitoringService] GPU usage error (giving up until restart): {ex.Message}");
            return null;
        }
    }

    private double? GetGpuMemoryUsage()
    {
        if (_gpuAdapterMemorySearcher == null || _gpuMemoryQueryBroken) return null;
        try
        {
            double usedBytes = -1;

            foreach (ManagementObject obj in _gpuAdapterMemorySearcher.Get())
            {
                using (obj)
                {
                    var name = obj["Name"] as string;
                    if (_gpuLuidTag != null)
                    {
                        if (string.IsNullOrEmpty(name) ||
                            !name.Contains(_gpuLuidTag, StringComparison.OrdinalIgnoreCase)) continue;
                    }

                    double dedicated = Convert.ToDouble(obj["DedicatedUsage"]);
                    double shared = Convert.ToDouble(obj["SharedUsage"]);
                    double used = dedicated + shared;
                    if (used > usedBytes) usedBytes = used;
                }
            }

            if (usedBytes < 0 || _gpuTotalMemoryBytes == 0) return null;
            return Math.Clamp(usedBytes / _gpuTotalMemoryBytes * 100.0, 0, 100);
        }
        catch (Exception ex)
        {
            _gpuMemoryQueryBroken = true; // don't spam the log every tick
            Logger.Log($"[HardwareMonitoringService] GPU memory error (giving up until restart): {ex.Message}");
            return null;
        }
    }

    private string? GetGpuName()
    {
        if (!string.IsNullOrEmpty(_cachedGpuName)) return _cachedGpuName;

        try
        {
            if (_gpuSearcher != null)
            {
                foreach (ManagementObject obj in _gpuSearcher.Get())
                {
                    var name = obj["Name"]?.ToString();
                    if (!string.IsNullOrEmpty(name) && !name.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase))
                    {
                        _cachedGpuName = name;
                        return name;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    private static ulong ToUlong(FILETIME ft) =>
        ((ulong)(uint)ft.dwHighDateTime << 32) | (uint)ft.dwLowDateTime;
}