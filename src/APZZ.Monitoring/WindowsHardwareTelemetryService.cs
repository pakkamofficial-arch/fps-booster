using System.Diagnostics;
using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using APZZ.Infrastructure.Services;
using LibreHardwareMonitor.Hardware;
using Microsoft.Extensions.Logging;

namespace APZZ.Monitoring;

public sealed class WindowsHardwareTelemetryService : IHardwareTelemetryService, IDisposable
{
    private readonly ISystemInfoService _systemInfoService;
    private readonly IFpsTelemetryProvider _fpsTelemetryProvider;
    private readonly ILogger<WindowsHardwareTelemetryService> _logger;
    private readonly object _syncLock = new();

    private ulong _prevIdleTime;
    private ulong _prevKernelTime;
    private ulong _prevUserTime;
    private bool _hasPrevCpuSample;

    private long _prevNetRxBytes;
    private long _prevNetTxBytes;
    private DateTime _prevNetSampleUtc;
    private bool _hasPrevNetSample;

    private PerformanceCounter? _diskTimeCounter;
    private PerformanceCounter? _diskReadCounter;
    private PerformanceCounter? _diskWriteCounter;
    private bool _diskCountersInitAttempted;

    private List<PerformanceCounter> _gpuCounters = new();
    private DateTime _lastGpuCounterRefreshUtc = DateTime.MinValue;
    private bool _gpuCountersSupported = true;

    private List<PerformanceCounter> _gpuMemCounters = new();
    private DateTime _lastGpuMemRefreshUtc = DateTime.MinValue;
    private bool _gpuMemSupported = true;

    private Computer? _lhmComputer;
    private bool _lhmInitAttempted;

    private bool _nvmlChecked;
    private IntPtr _nvmlHandle = IntPtr.Zero;
    private bool _nvmlInitialized;
    private NvmlGetHandleByIndex? _nvmlGetHandleByIndex;
    private NvmlGetTemperature? _nvmlGetTemperature;
    private NvmlGetUtilizationRates? _nvmlGetUtilizationRates;
    private NvmlGetMemoryInfo? _nvmlGetMemoryInfo;
    private NvmlShutdown? _nvmlShutdown;

    private double? _cachedWmiGpuTotalMb;
    private double? _cachedWmiCpuBaseClockMhz;

    public WindowsHardwareTelemetryService(
        ISystemInfoService systemInfoService,
        IFpsTelemetryProvider fpsTelemetryProvider,
        ILogger<WindowsHardwareTelemetryService> logger)
    {
        _systemInfoService = systemInfoService;
        _fpsTelemetryProvider = fpsTelemetryProvider;
        _logger = logger;

        SampleCpuUsagePercent();
        SampleNetworkKbPerSec();
    }

    public async Task<SystemTelemetrySnapshot> CaptureSnapshotAsync(
        MsiDetectionResult? msiState = null,
        CancellationToken cancellationToken = default)
    {
        var staticInfo = _systemInfoService.GetStaticInfo();
        var isAdmin = staticInfo.IsAdministrator;

        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = DateTime.UtcNow;

            var cpuPercent = Math.Round(SampleCpuUsagePercent(), 1);
            var (totalMb, availMb) = SystemInfoService.GetMemoryStatusMb();
            var ramPercent = totalMb > 0 ? Math.Round(Math.Clamp(((totalMb - availMb) / totalMb) * 100.0, 0, 100), 1) : 0;

            var lhm = ReadLhmSensors();
            var (nvmlTemp, nvmlUtil, nvmlMemUsedMb, nvmlMemTotalMb) = TryReadNvmlMetrics();

            var cpuClockMhz = lhm.CpuClockMhz ?? ReadWmiCpuClockMhz();
            var cpuTemp = lhm.CpuTempC ?? TryReadAcpiCpuTemperatureCelsius();
            var gpuPercent = SampleGpuUsagePercent() ?? nvmlUtil ?? lhm.GpuLoadPercent;
            var gpuTemp = nvmlTemp ?? lhm.GpuTempC;
            var gpuMemUsedMb = nvmlMemUsedMb ?? lhm.GpuMemUsedMb ?? SampleGpuDedicatedMemoryMb();
            var gpuMemTotalMb = nvmlMemTotalMb ?? lhm.GpuMemTotalMb ?? ReadWmiGpuTotalMemoryMb();

            var (diskPct, diskReadKb, diskWriteKb) = SampleDiskMetrics();
            var (netRxKb, netTxKb) = SampleNetworkKbPerSec();
            var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
            var fpsSnapshot = _fpsTelemetryProvider.GetCurrentSnapshot(msiState);

            int procCount = 0;
            try { procCount = Process.GetProcesses().Length; } catch { }

            return new SystemTelemetrySnapshot
            {
                CpuUsagePercent = cpuPercent,
                CpuUsageMetric = new TelemetryMetric
                {
                    Name = "CPU Utilization",
                    Value = cpuPercent,
                    Unit = "%",
                    LastUpdatedUtc = now,
                    Availability = SensorAvailability.Available,
                    Note = "Win32 GetSystemTimes"
                },
                CpuClockMetric = new TelemetryMetric
                {
                    Name = "CPU Clock Speed",
                    Value = cpuClockMhz.HasValue ? Math.Round(cpuClockMhz.Value, 0) : null,
                    Unit = "MHz",
                    LastUpdatedUtc = now,
                    Availability = cpuClockMhz.HasValue ? SensorAvailability.Available : SensorAvailability.Unsupported,
                    Note = lhm.CpuClockMhz.HasValue ? "LibreHardwareMonitor" : (cpuClockMhz.HasValue ? "WMI Win32_Processor" : "Sensor unavailable")
                },
                RamUsagePercent = ramPercent,
                TotalMemoryMb = Math.Round(totalMb, 0),
                AvailableMemoryMb = Math.Round(availMb, 0),
                RamUsageMetric = new TelemetryMetric
                {
                    Name = "RAM Usage",
                    Value = ramPercent,
                    Unit = "%",
                    LastUpdatedUtc = now,
                    Availability = SensorAvailability.Available,
                    Note = "GlobalMemoryStatusEx"
                },
                AvailableMemoryMetric = new TelemetryMetric
                {
                    Name = "Available Memory",
                    Value = Math.Round(availMb / 1024.0, 2),
                    Unit = "GB",
                    LastUpdatedUtc = now,
                    Availability = SensorAvailability.Available,
                    Note = "GlobalMemoryStatusEx"
                },
                GpuUsagePercent = gpuPercent.HasValue ? Math.Round(gpuPercent.Value, 1) : null,
                GpuUsageMetric = new TelemetryMetric
                {
                    Name = "GPU Utilization",
                    Value = gpuPercent.HasValue ? Math.Round(gpuPercent.Value, 1) : null,
                    Unit = "%",
                    LastUpdatedUtc = now,
                    Availability = gpuPercent.HasValue ? SensorAvailability.Available : SensorAvailability.Unsupported,
                    Note = gpuPercent.HasValue ? "WDDM / Driver Counter" : "GPU counter unavailable"
                },
                GpuTemperatureCelsius = gpuTemp.HasValue ? Math.Round(gpuTemp.Value, 1) : null,
                GpuTemperatureMetric = new TelemetryMetric
                {
                    Name = "GPU Temperature",
                    Value = gpuTemp.HasValue ? Math.Round(gpuTemp.Value, 1) : null,
                    Unit = "°C",
                    LastUpdatedUtc = now,
                    Availability = gpuTemp.HasValue ? SensorAvailability.Available : SensorAvailability.Unsupported,
                    Note = gpuTemp.HasValue ? "Hardware thermal sensor" : "Unsupported by current GPU driver"
                },
                CpuTemperatureCelsius = cpuTemp.HasValue ? Math.Round(cpuTemp.Value, 1) : null,
                CpuTemperatureMetric = new TelemetryMetric
                {
                    Name = "CPU Temperature",
                    Value = cpuTemp.HasValue ? Math.Round(cpuTemp.Value, 1) : null,
                    Unit = "°C",
                    LastUpdatedUtc = now,
                    Availability = cpuTemp.HasValue
                        ? SensorAvailability.Available
                        : (isAdmin ? SensorAvailability.Unsupported : SensorAvailability.RequiresElevation),
                    Note = cpuTemp.HasValue ? "Thermal sensor" : (isAdmin ? "Sensor unsupported by firmware" : "Requires Administrator elevation")
                },
                GpuMemoryUsedMb = gpuMemUsedMb.HasValue ? Math.Round(gpuMemUsedMb.Value, 0) : null,
                GpuMemoryTotalMb = gpuMemTotalMb.HasValue ? Math.Round(gpuMemTotalMb.Value, 0) : null,
                GpuMemoryMetric = new TelemetryMetric
                {
                    Name = "GPU Memory Used",
                    Value = gpuMemUsedMb.HasValue ? Math.Round(gpuMemUsedMb.Value, 0) : null,
                    Unit = "MB",
                    LastUpdatedUtc = now,
                    Availability = gpuMemUsedMb.HasValue ? SensorAvailability.Available : SensorAvailability.Unsupported,
                    Note = gpuMemTotalMb.HasValue ? $"Dedicated VRAM total: {gpuMemTotalMb.Value:0} MB" : "VRAM counter"
                },
                DiskUsagePercent = diskPct.HasValue ? Math.Round(diskPct.Value, 1) : null,
                DiskReadKbPerSec = diskReadKb.HasValue ? Math.Round(diskReadKb.Value, 1) : null,
                DiskWriteKbPerSec = diskWriteKb.HasValue ? Math.Round(diskWriteKb.Value, 1) : null,
                DiskUsageMetric = new TelemetryMetric
                {
                    Name = "Disk Usage",
                    Value = diskPct.HasValue ? Math.Round(diskPct.Value, 1) : null,
                    Unit = "%",
                    LastUpdatedUtc = now,
                    Availability = diskPct.HasValue ? SensorAvailability.Available : SensorAvailability.Unsupported,
                    Note = diskReadKb.HasValue ? $"R: {diskReadKb:0} KB/s | W: {diskWriteKb:0} KB/s" : "PhysicalDisk counter"
                },
                NetworkDownloadKbPerSec = netRxKb.HasValue ? Math.Round(netRxKb.Value, 1) : null,
                NetworkUploadKbPerSec = netTxKb.HasValue ? Math.Round(netTxKb.Value, 1) : null,
                NetworkActivityMetric = new TelemetryMetric
                {
                    Name = "Network Activity",
                    Value = netRxKb.HasValue && netTxKb.HasValue ? Math.Round(netRxKb.Value + netTxKb.Value, 1) : null,
                    Unit = "KB/s",
                    LastUpdatedUtc = now,
                    Availability = netRxKb.HasValue ? SensorAvailability.Available : SensorAvailability.Unavailable,
                    Note = netRxKb.HasValue ? $"Down: {netRxKb:0.0} KB/s | Up: {netTxKb:0.0} KB/s" : "No active network adapter"
                },
                SystemUptime = uptime,
                UptimeMetric = new TelemetryMetric
                {
                    Name = "System Uptime",
                    Value = Math.Round(uptime.TotalHours, 1),
                    Unit = "hrs",
                    LastUpdatedUtc = now,
                    Availability = SensorAvailability.Available,
                    Note = $"{(int)uptime.TotalDays}d {uptime.Hours:D2}h {uptime.Minutes:D2}m"
                },
                FpsTelemetry = fpsSnapshot,
                CpuName = staticInfo.CpuName,
                GpuName = staticInfo.GpuName,
                ProcessCount = procCount,
                CapturedAtUtc = now
            };
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ProcessTelemetryItem>> GetTopProcessesAsync(
        int limit = 15,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            var items = new List<ProcessTelemetryItem>();
            foreach (var proc in Process.GetProcesses())
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (proc.Id == 0) continue;

                    double cpuSec = 0;
                    bool responding = true;
                    string priority = "Normal";
                    try { cpuSec = proc.TotalProcessorTime.TotalSeconds; } catch { }
                    try { responding = proc.Responding; } catch { }
                    try { priority = proc.PriorityClass.ToString(); } catch { }

                    items.Add(new ProcessTelemetryItem
                    {
                        Pid = proc.Id,
                        Name = proc.ProcessName,
                        WorkingSetMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1),
                        PrivateMemoryMb = Math.Round(proc.PrivateMemorySize64 / (1024.0 * 1024.0), 1),
                        Threads = proc.Threads.Count,
                        Handles = proc.HandleCount,
                        CpuTimeSeconds = Math.Round(cpuSec, 1),
                        Responding = responding,
                        PriorityClass = priority
                    });
                }
                catch
                {
                    // Skip protected or exited processes.
                }
                finally
                {
                    proc.Dispose();
                }
            }

            return (IReadOnlyList<ProcessTelemetryItem>)items
                .OrderByDescending(p => p.WorkingSetMb)
                .Take(Math.Clamp(limit, 1, 100))
                .ToList();
        }, cancellationToken).ConfigureAwait(false);
    }

    private (double? CpuClockMhz, double? CpuTempC, double? GpuLoadPercent, double? GpuTempC, double? GpuMemUsedMb, double? GpuMemTotalMb) ReadLhmSensors()
    {
        lock (_syncLock)
        {
            if (!_lhmInitAttempted)
            {
                _lhmInitAttempted = true;
                try
                {
                    var comp = new Computer
                    {
                        IsCpuEnabled = true,
                        IsGpuEnabled = true,
                        IsMemoryEnabled = false,
                        IsMotherboardEnabled = false,
                        IsControllerEnabled = false,
                        IsNetworkEnabled = false,
                        IsStorageEnabled = false
                    };
                    comp.Open();
                    _lhmComputer = comp;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "LibreHardwareMonitor initialization partial or unavailable.");
                    _lhmComputer = null;
                }
            }

            if (_lhmComputer is null)
            {
                return (null, null, null, null, null, null);
            }

            double? cpuClock = null;
            double? cpuTemp = null;
            double? gpuLoad = null;
            double? gpuTemp = null;
            double? gpuMemUsed = null;
            double? gpuMemTotal = null;

            try
            {
                var coreClocks = new List<double>();
                foreach (var hw in _lhmComputer.Hardware)
                {
                    hw.Update();
                    foreach (var sensor in hw.Sensors)
                    {
                        if (!sensor.Value.HasValue) continue;
                        double val = sensor.Value.Value;

                        if (hw.HardwareType == HardwareType.Cpu)
                        {
                            if (sensor.SensorType == SensorType.Clock &&
                                sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) &&
                                val > 100 && val < 10000)
                            {
                                coreClocks.Add(val);
                            }
                            else if (sensor.SensorType == SensorType.Temperature &&
                                     (sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase) ||
                                      sensor.Name.Contains("Average", StringComparison.OrdinalIgnoreCase) ||
                                      sensor.Name.Contains("Tctl", StringComparison.OrdinalIgnoreCase)) &&
                                     val > 5 && val < 130)
                            {
                                cpuTemp ??= val;
                            }
                        }
                        else if (hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel)
                        {
                            if (sensor.SensorType == SensorType.Load && sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase))
                            {
                                gpuLoad ??= Math.Clamp(val, 0, 100);
                            }
                            else if (sensor.SensorType == SensorType.Temperature && sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) && val > 5 && val < 130)
                            {
                                gpuTemp ??= val;
                            }
                            else if (sensor.SensorType == SensorType.SmallData && sensor.Name.Contains("Memory Used", StringComparison.OrdinalIgnoreCase))
                            {
                                gpuMemUsed ??= val;
                            }
                            else if (sensor.SensorType == SensorType.SmallData && sensor.Name.Contains("Memory Total", StringComparison.OrdinalIgnoreCase))
                            {
                                gpuMemTotal ??= val;
                            }
                        }
                    }
                }

                if (coreClocks.Count > 0)
                {
                    cpuClock = coreClocks.Average();
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error polling LibreHardwareMonitor sensors.");
            }

            return (cpuClock, cpuTemp, gpuLoad, gpuTemp, gpuMemUsed, gpuMemTotal);
        }
    }

    private double SampleCpuUsagePercent()
    {
        lock (_syncLock)
        {
            if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
            {
                return 0;
            }

            var idle = FileTimeToUInt64(idleFt);
            var kernel = FileTimeToUInt64(kernelFt);
            var user = FileTimeToUInt64(userFt);

            if (!_hasPrevCpuSample)
            {
                _prevIdleTime = idle;
                _prevKernelTime = kernel;
                _prevUserTime = user;
                _hasPrevCpuSample = true;
                return 0;
            }

            var idleDelta = idle - _prevIdleTime;
            var kernelDelta = kernel - _prevKernelTime;
            var userDelta = user - _prevUserTime;

            _prevIdleTime = idle;
            _prevKernelTime = kernel;
            _prevUserTime = user;

            var total = kernelDelta + userDelta;
            if (total == 0) return 0;
            var busy = total > idleDelta ? total - idleDelta : 0;
            return Math.Clamp((busy * 100.0) / total, 0, 100);
        }
    }

    private (double? DiskPercent, double? ReadKbPerSec, double? WriteKbPerSec) SampleDiskMetrics()
    {
        lock (_syncLock)
        {
            if (!_diskCountersInitAttempted)
            {
                _diskCountersInitAttempted = true;
                try
                {
                    if (PerformanceCounterCategory.Exists("PhysicalDisk"))
                    {
                        _diskTimeCounter = new PerformanceCounter("PhysicalDisk", "% Disk Time", "_Total", true);
                        _diskReadCounter = new PerformanceCounter("PhysicalDisk", "Disk Read Bytes/sec", "_Total", true);
                        _diskWriteCounter = new PerformanceCounter("PhysicalDisk", "Disk Write Bytes/sec", "_Total", true);
                        _ = _diskTimeCounter.NextValue();
                        _ = _diskReadCounter.NextValue();
                        _ = _diskWriteCounter.NextValue();
                    }
                }
                catch
                {
                    _diskTimeCounter = null;
                }
            }

            if (_diskTimeCounter is null)
            {
                return (null, null, null);
            }

            try
            {
                var pct = Math.Clamp(_diskTimeCounter.NextValue(), 0, 100);
                var readKb = (_diskReadCounter?.NextValue() ?? 0) / 1024.0;
                var writeKb = (_diskWriteCounter?.NextValue() ?? 0) / 1024.0;
                return (pct, readKb, writeKb);
            }
            catch
            {
                return (null, null, null);
            }
        }
    }

    private (double? DownloadKbPerSec, double? UploadKbPerSec) SampleNetworkKbPerSec()
    {
        lock (_syncLock)
        {
            try
            {
                long rx = 0;
                long tx = 0;
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                    {
                        continue;
                    }

                    var stats = nic.GetIPStatistics();
                    rx += stats.BytesReceived;
                    tx += stats.BytesSent;
                }

                var now = DateTime.UtcNow;
                if (!_hasPrevNetSample)
                {
                    _prevNetRxBytes = rx;
                    _prevNetTxBytes = tx;
                    _prevNetSampleUtc = now;
                    _hasPrevNetSample = true;
                    return (0, 0);
                }

                var elapsed = (now - _prevNetSampleUtc).TotalSeconds;
                if (elapsed <= 0.05) return (0, 0);

                var rxKb = Math.Max(0, rx - _prevNetRxBytes) / 1024.0 / elapsed;
                var txKb = Math.Max(0, tx - _prevNetTxBytes) / 1024.0 / elapsed;

                _prevNetRxBytes = rx;
                _prevNetTxBytes = tx;
                _prevNetSampleUtc = now;
                return (rxKb, txKb);
            }
            catch
            {
                return (null, null);
            }
        }
    }

    private double? SampleGpuUsagePercent()
    {
        if (!_gpuCountersSupported) return null;

        lock (_syncLock)
        {
            try
            {
                if ((DateTime.UtcNow - _lastGpuCounterRefreshUtc).TotalSeconds > 15 || _gpuCounters.Count == 0)
                {
                    RefreshCounters("GPU Engine", "Utilization Percentage",
                        n => n.Contains("engtype_3D", StringComparison.OrdinalIgnoreCase)
                          || n.Contains("engtype_Copy", StringComparison.OrdinalIgnoreCase)
                          || n.Contains("engtype_Compute", StringComparison.OrdinalIgnoreCase),
                        _gpuCounters, ref _gpuCountersSupported, ref _lastGpuCounterRefreshUtc);
                }

                if (_gpuCounters.Count == 0) return null;

                double sum = 0;
                int valid = 0;
                foreach (var c in _gpuCounters)
                {
                    try { sum += c.NextValue(); valid++; } catch { }
                }
                return valid > 0 ? Math.Clamp(sum, 0, 100) : null;
            }
            catch
            {
                _gpuCountersSupported = false;
                return null;
            }
        }
    }

    private double? SampleGpuDedicatedMemoryMb()
    {
        if (!_gpuMemSupported) return null;

        lock (_syncLock)
        {
            try
            {
                if ((DateTime.UtcNow - _lastGpuMemRefreshUtc).TotalSeconds > 20 || _gpuMemCounters.Count == 0)
                {
                    RefreshCounters("GPU Adapter Memory", "Dedicated Usage", _ => true,
                        _gpuMemCounters, ref _gpuMemSupported, ref _lastGpuMemRefreshUtc);
                }

                if (_gpuMemCounters.Count == 0) return null;

                double totalBytes = 0;
                foreach (var c in _gpuMemCounters)
                {
                    try { totalBytes += c.NextValue(); } catch { }
                }
                return totalBytes > 0 ? totalBytes / (1024.0 * 1024.0) : null;
            }
            catch
            {
                _gpuMemSupported = false;
                return null;
            }
        }
    }

    private static void RefreshCounters(
        string categoryName,
        string counterName,
        Func<string, bool> filter,
        List<PerformanceCounter> target,
        ref bool supportedFlag,
        ref DateTime lastRefreshUtc)
    {
        foreach (var c in target) c.Dispose();
        target.Clear();
        lastRefreshUtc = DateTime.UtcNow;

        if (!PerformanceCounterCategory.Exists(categoryName))
        {
            supportedFlag = false;
            return;
        }

        var category = new PerformanceCounterCategory(categoryName);
        foreach (var name in category.GetInstanceNames().Where(filter).Take(32))
        {
            try
            {
                var pc = new PerformanceCounter(categoryName, counterName, name, true);
                _ = pc.NextValue();
                target.Add(pc);
            }
            catch { }
        }
    }

    private double? ReadWmiCpuClockMhz()
    {
        if (_cachedWmiCpuBaseClockMhz.HasValue) return _cachedWmiCpuBaseClockMhz;
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT CurrentClockSpeed FROM Win32_Processor");
            foreach (var obj in searcher.Get())
            {
                if (obj["CurrentClockSpeed"] is not null)
                {
                    _cachedWmiCpuBaseClockMhz = Convert.ToDouble(obj["CurrentClockSpeed"]);
                    return _cachedWmiCpuBaseClockMhz;
                }
            }
        }
        catch { }
        return null;
    }

    private double? ReadWmiGpuTotalMemoryMb()
    {
        if (_cachedWmiGpuTotalMb.HasValue) return _cachedWmiGpuTotalMb;
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT AdapterRAM FROM Win32_VideoController");
            foreach (var obj in searcher.Get())
            {
                if (obj["AdapterRAM"] is not null)
                {
                    var bytes = Convert.ToDouble(obj["AdapterRAM"]);
                    if (bytes > 0)
                    {
                        _cachedWmiGpuTotalMb = bytes / (1024.0 * 1024.0);
                        return _cachedWmiGpuTotalMb;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    private static double? TryReadAcpiCpuTemperatureCelsius()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
            foreach (var obj in searcher.Get())
            {
                if (obj["CurrentTemperature"] is not null)
                {
                    var celsius = (Convert.ToDouble(obj["CurrentTemperature"]) / 10.0) - 273.15;
                    if (celsius > 5 && celsius < 130) return celsius;
                }
            }
        }
        catch { }
        return null;
    }

    private (double? TemperatureC, double? UtilizationPercent, double? MemUsedMb, double? MemTotalMb) TryReadNvmlMetrics()
    {
        EnsureNvmlInitialized();
        if (!_nvmlInitialized || _nvmlGetHandleByIndex is null) return (null, null, null, null);

        try
        {
            if (_nvmlGetHandleByIndex(0, out var device) != 0) return (null, null, null, null);

            double? temp = null;
            if (_nvmlGetTemperature is not null && _nvmlGetTemperature(device, 0, out var tempVal) == 0 && tempVal > 0 && tempVal < 130)
                temp = tempVal;

            double? util = null;
            if (_nvmlGetUtilizationRates is not null && _nvmlGetUtilizationRates(device, out var rates) == 0)
                util = Math.Clamp(rates.Gpu, 0, 100);

            double? memUsed = null, memTotal = null;
            if (_nvmlGetMemoryInfo is not null && _nvmlGetMemoryInfo(device, out var mem) == 0 && mem.Total > 0)
            {
                memUsed = mem.Used / (1024.0 * 1024.0);
                memTotal = mem.Total / (1024.0 * 1024.0);
            }

            return (temp, util, memUsed, memTotal);
        }
        catch
        {
            return (null, null, null, null);
        }
    }

    private void EnsureNvmlInitialized()
    {
        if (_nvmlChecked) return;
        _nvmlChecked = true;

        foreach (var path in new[]
        {
            "nvml.dll",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvml.dll")
        })
        {
            if (NativeLibrary.TryLoad(path, out var handle))
            {
                _nvmlHandle = handle;
                break;
            }
        }

        if (_nvmlHandle == IntPtr.Zero) return;

        try
        {
            if (NativeLibrary.TryGetExport(_nvmlHandle, "nvmlInit_v2", out var initPtr) &&
                NativeLibrary.TryGetExport(_nvmlHandle, "nvmlDeviceGetHandleByIndex_v2", out var handlePtr))
            {
                if (Marshal.GetDelegateForFunctionPointer<NvmlInit>(initPtr)() == 0)
                {
                    _nvmlInitialized = true;
                    _nvmlGetHandleByIndex = Marshal.GetDelegateForFunctionPointer<NvmlGetHandleByIndex>(handlePtr);
                    if (NativeLibrary.TryGetExport(_nvmlHandle, "nvmlDeviceGetTemperature", out var tPtr))
                        _nvmlGetTemperature = Marshal.GetDelegateForFunctionPointer<NvmlGetTemperature>(tPtr);
                    if (NativeLibrary.TryGetExport(_nvmlHandle, "nvmlDeviceGetUtilizationRates", out var uPtr))
                        _nvmlGetUtilizationRates = Marshal.GetDelegateForFunctionPointer<NvmlGetUtilizationRates>(uPtr);
                    if (NativeLibrary.TryGetExport(_nvmlHandle, "nvmlDeviceGetMemoryInfo", out var mPtr))
                        _nvmlGetMemoryInfo = Marshal.GetDelegateForFunctionPointer<NvmlGetMemoryInfo>(mPtr);
                    if (NativeLibrary.TryGetExport(_nvmlHandle, "nvmlShutdown", out var sPtr))
                        _nvmlShutdown = Marshal.GetDelegateForFunctionPointer<NvmlShutdown>(sPtr);
                }
            }
        }
        catch
        {
            _nvmlInitialized = false;
        }
    }

    public void Dispose()
    {
        lock (_syncLock)
        {
            foreach (var c in _gpuCounters) c.Dispose();
            _gpuCounters.Clear();
            foreach (var c in _gpuMemCounters) c.Dispose();
            _gpuMemCounters.Clear();
            _diskTimeCounter?.Dispose();
            _diskReadCounter?.Dispose();
            _diskWriteCounter?.Dispose();
            try { _lhmComputer?.Close(); } catch { }
            _lhmComputer = null;
        }

        if (_nvmlInitialized)
        {
            try { _nvmlShutdown?.Invoke(); } catch { }
            _nvmlInitialized = false;
        }

        if (_nvmlHandle != IntPtr.Zero)
        {
            NativeLibrary.Free(_nvmlHandle);
            _nvmlHandle = IntPtr.Zero;
        }
    }

    private static ulong FileTimeToUInt64(FILETIME ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME { public uint dwLowDateTime; public uint dwHighDateTime; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization { public uint Gpu; public uint Memory; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory { public ulong Total; public ulong Free; public ulong Used; }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlInit();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlShutdown();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlGetHandleByIndex(uint index, out IntPtr device);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlGetTemperature(IntPtr device, uint sensorType, out uint temp);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlGetMemoryInfo(IntPtr device, out NvmlMemory memory);
}
