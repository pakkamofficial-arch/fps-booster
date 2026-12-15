using APZZ.Core.Enums;

namespace APZZ.Core.Models;

public enum OptimizationActionKind
{
    PowerPlanSwitch,
    UserTempCleanup,
    MsiPriorityElevation,
    BackgroundAppCloseSuggestion,
    EnableLiveMonitoring
}

public sealed class ProposedOptimizationAction
{
    public string Id { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Category { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
    public OptimizationActionKind Kind { get; init; }
    public bool IsRecommended { get; init; }
    public bool IsSkippedUnnecessary { get; init; }
    public string SkipReason { get; init; } = string.Empty;
    public bool IsApproved { get; set; }
    public string TargetPayload { get; init; } = string.Empty;
}

public sealed class BackgroundProcessCandidate
{
    public int Pid { get; init; }
    public string ProcessName { get; init; } = string.Empty;
    public double WorkingSetMb { get; init; }
    public double CpuTimeSeconds { get; init; }
    public string Reason { get; init; } = string.Empty;
    public bool IsSelectedToClose { get; set; }
}

public sealed class StartBoostPlan
{
    public PerformanceMode Mode { get; init; }
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
    public bool SystemCompatible { get; init; } = true;
    public string CompatibilitySummary { get; init; } = string.Empty;
    public MsiDetectionResult MsiState { get; init; } = new();
    public SystemTelemetrySnapshot BaselineMetrics { get; init; } = new();
    public string ThermalAndResourceSummary { get; init; } = string.Empty;
    public bool HighThermalWarning { get; init; }
    public string BottleneckSummary { get; init; } = string.Empty;
    public IReadOnlyList<string> Recommendations { get; init; } = Array.Empty<string>();
    public RestoreBackupRecord? BackupSnapshot { get; set; }
    public List<ProposedOptimizationAction> ProposedActions { get; init; } = new();
    public List<BackgroundProcessCandidate> BackgroundCandidates { get; init; } = new();
}

public sealed record PerformanceComparisonReport
{
    public PerformanceMode Mode { get; init; }
    public DateTime StartedAtUtc { get; init; }
    public DateTime CompletedAtUtc { get; init; }
    public bool WasCancelled { get; init; }
    public SystemTelemetrySnapshot Before { get; init; } = new();
    public SystemTelemetrySnapshot After { get; init; } = new();
    public IReadOnlyList<string> ChangesApplied { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ActionsFailed { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ChangesSkipped { get; init; } = Array.Empty<string>();
    public string BottleneckSummary { get; init; } = string.Empty;
    public IReadOnlyList<string> Recommendations { get; init; } = Array.Empty<string>();
    public string HonestSummary { get; init; } = string.Empty;
    public OptimizationRunRecord RunRecord { get; init; } = new();
}
