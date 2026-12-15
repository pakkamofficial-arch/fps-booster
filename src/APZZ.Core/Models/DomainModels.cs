using APZZ.Core.Enums;

namespace APZZ.Core.Models;

public sealed record LicenseRecord
{
    public long Id { get; init; }
    public string LicenseId { get; init; } = string.Empty;
    public string LicenseKey { get; init; } = string.Empty;
    public LicenseStatus Status { get; init; } = LicenseStatus.Unlicensed;
    public SubscriptionType SubscriptionType { get; init; } = SubscriptionType.Days30;
    public string Edition { get; init; } = "None";
    public string MachineFingerprint { get; init; } = string.Empty;
    public string LicenseeName { get; init; } = "Local Workstation";
    public string IssuedByAdminId { get; init; } = string.Empty;
    public string SignedDocumentJson { get; init; } = string.Empty;
    public DateTime ActivatedAtUtc { get; init; }
    public DateTime? ExpiresAtUtc { get; init; }
}

public sealed record UserAccount
{
    public long Id { get; init; }
    public string Username { get; init; } = string.Empty;
    public string PasswordHash { get; init; } = string.Empty;
    public string Salt { get; init; } = string.Empty;
    public UserRole Role { get; init; } = UserRole.Operator;
    public AdminPermission Permissions { get; init; } = AdminPermission.None;
    public bool IsPrimaryAdmin { get; init; }
    public bool MustChangePassword { get; init; }
    public bool IsActive { get; init; } = true;
    public int FailedLoginCount { get; init; }
    public DateTime? LockedUntilUtc { get; init; }
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime? LastLoginAtUtc { get; init; }
}

public sealed record OptimizationProfileConfig
{
    public PerformanceMode Mode { get; init; } = PerformanceMode.Balanced;
    public bool PrioritizeMsiProcess { get; init; } = true;
    public bool SetHighPerformancePowerPlan { get; init; } = true;
    public bool TrimBackgroundWorkingSets { get; init; }
    public bool DisableBackgroundThrottling { get; init; } = true;
    public bool OptimizeNetworkLatency { get; init; }
    public string PowerPlanPreference { get; init; } = "HighPerformance";
    public DateTime UpdatedAtUtc { get; init; } = DateTime.UtcNow;
}

public sealed record OptimizationRunRecord
{
    public long Id { get; init; }
    public PerformanceMode Mode { get; init; }
    public string ActionType { get; init; } = string.Empty;
    public OptimizationStatus Status { get; init; }
    public string Summary { get; init; } = string.Empty;
    public string DetailsJson { get; init; } = "{}";
    public DateTime StartedAtUtc { get; init; }
    public DateTime? CompletedAtUtc { get; init; }
}

public sealed record RestoreBackupRecord
{
    public long Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string TriggerType { get; init; } = "Manual";
    public string SnapshotJson { get; init; } = "{}";
    public string FilePath { get; init; } = string.Empty;
    public DateTime CreatedAtUtc { get; init; }
    public bool IsRestored { get; init; }
    public DateTime? RestoredAtUtc { get; init; }
}

public sealed record AuditLogEntry
{
    public long Id { get; init; }
    public string Category { get; init; } = "System";
    public string Actor { get; init; } = "System";
    public string Action { get; init; } = string.Empty;
    public string Severity { get; init; } = "Info";
    public string Details { get; init; } = string.Empty;
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
}

public sealed record AppSettingsModel
{
    public int PollingIntervalMs { get; init; } = 1500;
    public bool AutoDetectMsiOnStartup { get; init; } = true;
    public string ConfiguredMsiPath { get; init; } = string.Empty;
    public string ConfiguredPresentMonPath { get; init; } = string.Empty;
    public PerformanceMode ActivePerformanceMode { get; init; } = PerformanceMode.SmoothGaming;
    public bool RememberLocalSession { get; init; }
    public bool StartWithWindows { get; init; }
    public bool MinimizeToTray { get; init; }
    public int LogRetentionDays { get; init; } = 14;
    public string LogLevel { get; init; } = "Information";
    public string ThemePreference { get; init; } = "Dark";
    public bool SoundEffectsEnabled { get; init; } = true;
}

public sealed record SystemSafetyCheck
{
    public string Name { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;
    public bool IsPassed { get; init; }
    public bool IsWarning { get; init; }
}

public sealed record HardwareStaticInfo
{
    public string CpuName { get; init; } = "Unknown";
    public int LogicalCores { get; init; }
    public string GpuName { get; init; } = "Unknown";
    public double TotalMemoryMb { get; init; }
    public string OsVersion { get; init; } = Environment.OSVersion.VersionString;
    public string MachineName { get; init; } = Environment.MachineName;
    public bool IsAdministrator { get; init; }
}
