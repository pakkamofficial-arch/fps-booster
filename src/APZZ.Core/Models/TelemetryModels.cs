using APZZ.Core.Enums;

namespace APZZ.Core.Models;

public sealed record TelemetryMetric
{
    public string Name { get; init; } = string.Empty;
    public double? Value { get; init; }
    public string Unit { get; init; } = string.Empty;
    public DateTime LastUpdatedUtc { get; init; } = DateTime.UtcNow;
    public SensorAvailability Availability { get; init; } = SensorAvailability.Unavailable;
    public string Note { get; init; } = string.Empty;

    public string FormattedValue => Value.HasValue
        ? (string.IsNullOrEmpty(Unit) ? $"{Value.Value:0.0}" : $"{Value.Value:0.0} {Unit}")
        : "N/A";
}

public sealed record FpsTelemetrySnapshot
{
    public FpsMonitorState State { get; init; } = FpsMonitorState.Unavailable;
    public int? TargetPid { get; init; }
    public string TargetProcessName { get; init; } = "None";
    public double? CurrentFps { get; init; }
    public double? AverageFps { get; init; }
    public double? OnePercentLowFps { get; init; }
    public double? CurrentFrameTimeMs { get; init; }
    public double? AverageFrameTimeMs { get; init; }
    public int SampleCount { get; init; }
    public TimeSpan MonitoringDuration { get; init; } = TimeSpan.Zero;
    public string StatusText { get; init; } = "Monitoring Unavailable";
    public string DiagnosticReason { get; init; } = "PresentMon is not actively capturing a target process.";
    public string PresentMonPath { get; init; } = string.Empty;
    public IReadOnlyList<double> RecentFrameTimesMs { get; init; } = Array.Empty<double>();
    public DateTime LastUpdatedUtc { get; init; } = DateTime.UtcNow;
}

public sealed record SystemTelemetrySnapshot
{
    public double CpuUsagePercent { get; init; }
    public TelemetryMetric CpuUsageMetric { get; init; } = new() { Name = "CPU Utilization", Unit = "%" };
    public TelemetryMetric CpuClockMetric { get; init; } = new() { Name = "CPU Clock Speed", Unit = "MHz" };

    public double RamUsagePercent { get; init; }
    public double TotalMemoryMb { get; init; }
    public double AvailableMemoryMb { get; init; }
    public double UsedMemoryMb => Math.Max(0, TotalMemoryMb - AvailableMemoryMb);
    public TelemetryMetric RamUsageMetric { get; init; } = new() { Name = "RAM Usage", Unit = "%" };
    public TelemetryMetric AvailableMemoryMetric { get; init; } = new() { Name = "Available Memory", Unit = "GB" };

    public double? GpuUsagePercent { get; init; }
    public double? GpuTemperatureCelsius { get; init; }
    public double? CpuTemperatureCelsius { get; init; }
    public double? GpuMemoryUsedMb { get; init; }
    public double? GpuMemoryTotalMb { get; init; }

    public TelemetryMetric GpuUsageMetric { get; init; } = new() { Name = "GPU Utilization", Unit = "%" };
    public TelemetryMetric GpuTemperatureMetric { get; init; } = new() { Name = "GPU Temperature", Unit = "°C" };
    public TelemetryMetric CpuTemperatureMetric { get; init; } = new() { Name = "CPU Temperature", Unit = "°C" };
    public TelemetryMetric GpuMemoryMetric { get; init; } = new() { Name = "GPU Memory Used", Unit = "MB" };

    public double? DiskUsagePercent { get; init; }
    public double? DiskReadKbPerSec { get; init; }
    public double? DiskWriteKbPerSec { get; init; }
    public TelemetryMetric DiskUsageMetric { get; init; } = new() { Name = "Disk Activity", Unit = "%" };

    public double? NetworkDownloadKbPerSec { get; init; }
    public double? NetworkUploadKbPerSec { get; init; }
    public TelemetryMetric NetworkActivityMetric { get; init; } = new() { Name = "Network Activity", Unit = "KB/s" };

    public TimeSpan SystemUptime { get; init; }
    public TelemetryMetric UptimeMetric { get; init; } = new() { Name = "System Uptime", Unit = "hrs" };

    public FpsTelemetrySnapshot FpsTelemetry { get; init; } = new();
    public double? ActualFps => FpsTelemetry.CurrentFps;
    public string FpsSourceNote => FpsTelemetry.StatusText == "Active"
        ? $"PresentMon ({FpsTelemetry.SampleCount} samples)"
        : FpsTelemetry.DiagnosticReason;

    public string CpuName { get; init; } = "Unknown CPU";
    public string GpuName { get; init; } = "Unknown GPU";
    public int ProcessCount { get; init; }
    public DateTime CapturedAtUtc { get; init; } = DateTime.UtcNow;
}

public sealed record ProcessTelemetryItem
{
    public int Pid { get; init; }
    public string Name { get; init; } = string.Empty;
    public double WorkingSetMb { get; init; }
    public double PrivateMemoryMb { get; init; }
    public int Threads { get; init; }
    public int Handles { get; init; }
    public double CpuTimeSeconds { get; init; }
    public bool Responding { get; init; }
    public string PriorityClass { get; init; } = "Normal";
}

public sealed record MsiDetectionResult
{
    public bool IsRunning { get; init; }
    public int? PrimaryPid { get; init; }
    public IReadOnlyList<int> AllPids { get; init; } = Array.Empty<int>();
    public string ProcessName { get; init; } = "None";
    public string ExecutablePath { get; init; } = "Not Running";
    public string ConfiguredInstallPath { get; init; } = string.Empty;
    public string DiscoveredInstallPath { get; init; } = string.Empty;
    public string WindowTitle { get; init; } = "—";
    public MsiHealthStatus HealthStatus { get; init; } = MsiHealthStatus.NotRunning;
    public FreeFireDetectionStatus FreeFireStatus { get; init; } = FreeFireDetectionStatus.NotDetected;
    public string FreeFireEvidence { get; init; } = "No Free Fire instance window or process detected";
    public double MemoryMb { get; init; }
    public double CpuTimeSeconds { get; init; }
    public int ThreadCount { get; init; }
    public string ProcessPriority { get; init; } = "—";
    public DateTime CheckedAtUtc { get; init; } = DateTime.UtcNow;
}
