namespace APZZ.Core.Enums;

public enum AppPage
{
    LicenseActivation,
    HomeDashboard,
    OptimizationCenter,
    PerformanceMonitor,
    MsiIntegration,
    SafetyCenter,
    Settings
}

public enum PerformanceMode
{
    Balanced = 0,
    SmoothGaming = 1,
    LiveGaming = 2,
    GodMode = 3
}

public enum SensorAvailability
{
    Available,
    Unsupported,
    RequiresElevation,
    Unavailable
}

public enum FpsMonitorState
{
    Unavailable,
    Initializing,
    Active,
    AccessDenied,
    NoTargetProcess
}

public enum LicenseStatus
{
    Unlicensed,
    Unused,
    Trial,
    Activated,
    Suspended,
    Revoked,
    Expired,
    DeviceMismatch,
    ClockRollbackDetected,
    InvalidSignature,
    Tampered,
    Invalid
}

public enum LicenseDiagnosticCode
{
    NONE,
    LICENSE_NOT_FOUND,
    INVALID_KEY_FORMAT,
    INVALID_SIGNATURE,
    LICENSE_EXPIRED,
    LICENSE_REVOKED,
    DEVICE_ALREADY_BOUND,
    DEVICE_FINGERPRINT_MISMATCH,
    SERVER_UNAVAILABLE,
    DATABASE_ERROR,
    ACTIVATION_SUCCESS
}

public enum SubscriptionType
{
    Days30 = 0,
    Days90 = 1,
    Days180 = 2,
    Days365 = 3,
    Lifetime = 4,
    Custom = 5,
    Days1 = 6
}

[Flags]
public enum AdminPermission
{
    None = 0,
    ViewLicenses = 1 << 0,
    IssueLicense = 1 << 1,
    SuspendOrRevokeLicense = 1 << 2,
    ExportImportLicense = 1 << 3,
    ViewAuditLogs = 1 << 4,
    ManageAdmins = 1 << 5,
    ControlledRecovery = 1 << 6,
    ManageExpiry = 1 << 7,
    All = ViewLicenses | IssueLicense | SuspendOrRevokeLicense | ExportImportLicense | ViewAuditLogs | ManageAdmins | ControlledRecovery | ManageExpiry
}

public enum UserRole
{
    Administrator,
    Operator
}

public enum MsiHealthStatus
{
    NotRunning,
    Healthy,
    NotResponding,
    MultipleInstances
}

public enum FreeFireDetectionStatus
{
    NotDetected,
    Detected,
    Checking
}

public enum OptimizationStatus
{
    Idle,
    Active,
    Restored,
    Cancelled,
    Failed
}
