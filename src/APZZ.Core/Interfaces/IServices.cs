using APZZ.Core.Enums;
using APZZ.Core.Models;

namespace APZZ.Core.Interfaces;

public interface IAppPathProvider
{
    string AppDataDirectory { get; }
    string DatabasePath { get; }
    string LogsDirectory { get; }
    string BackupsDirectory { get; }
    string ExportsDirectory { get; }
}

public interface IDatabaseInitializer
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<(bool IsValid, IReadOnlyList<string> MissingTables)> ValidateSchemaAsync(CancellationToken cancellationToken = default);
}

public interface ISettingsRepository
{
    Task<AppSettingsModel> GetSettingsAsync(CancellationToken cancellationToken = default);
    Task SaveSettingsAsync(AppSettingsModel settings, CancellationToken cancellationToken = default);
    Task<OptimizationProfileConfig> GetOptimizationProfileAsync(PerformanceMode mode, CancellationToken cancellationToken = default);
    Task SaveOptimizationProfileAsync(OptimizationProfileConfig config, CancellationToken cancellationToken = default);
}

public interface ILicenseRepository
{
    Task<LicenseRecord?> GetActiveLicenseAsync(CancellationToken cancellationToken = default);
    Task SaveLicenseAsync(LicenseRecord record, CancellationToken cancellationToken = default);
    Task ClearLicenseAsync(CancellationToken cancellationToken = default);
}

public interface IUserRepository
{
    Task<IReadOnlyList<UserAccount>> GetAllUsersAsync(CancellationToken cancellationToken = default);
    Task<UserAccount?> GetByUsernameAsync(string username, CancellationToken cancellationToken = default);
    Task<UserAccount?> GetByIdAsync(long userId, CancellationToken cancellationToken = default);
    Task<bool> AnyAdminExistsAsync(CancellationToken cancellationToken = default);
    Task<bool> UsernameExistsAnywhereAsync(string username, CancellationToken cancellationToken = default);
    Task<long> CreateUserAsync(UserAccount user, CancellationToken cancellationToken = default);
    Task UpdateUserAsync(UserAccount user, CancellationToken cancellationToken = default);
    Task UpdateLastLoginAsync(long userId, DateTime timestampUtc, CancellationToken cancellationToken = default);
    Task RecordFailedLoginAsync(long userId, int newFailedCount, DateTime? lockedUntilUtc, CancellationToken cancellationToken = default);
    Task<string?> GetSettingValueAsync(string key, CancellationToken cancellationToken = default);
    Task SetSettingValueAsync(string key, string value, CancellationToken cancellationToken = default);
    Task DeleteUserAsync(long userId, CancellationToken cancellationToken = default);
}

public interface IDeviceActivationRepository
{
    Task UpsertActivationAsync(DeviceActivationRecord record, CancellationToken cancellationToken = default);
    Task<DeviceActivationRecord?> GetLatestActivationAsync(CancellationToken cancellationToken = default);
    Task<DateTime?> GetMonotonicClockWatermarkUtcAsync(CancellationToken cancellationToken = default);
    Task AdvanceMonotonicClockWatermarkUtcAsync(DateTime utcNow, CancellationToken cancellationToken = default);
}

public interface IIssuedLicenseRepository
{
    Task<long> UpsertAsync(IssuedLicenseRecord record, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<IssuedLicenseRecord>> GetAllAsync(int limit = 200, CancellationToken cancellationToken = default);
    Task<IssuedLicenseRecord?> GetByLicenseIdAsync(string licenseId, CancellationToken cancellationToken = default);
    Task<IssuedLicenseRecord?> GetByLicenseKeyAsync(string licenseKey, CancellationToken cancellationToken = default);
    Task<bool> KeyExistsOrWasRevokedAsync(string licenseKey, CancellationToken cancellationToken = default);
    Task<(bool Bound, string Message, IssuedLicenseRecord? Updated)> TryBindDeviceOnFirstActivationAsync(
        string licenseId, string deviceFingerprint, string customerIdentifier, DateTime utcNow, CancellationToken cancellationToken = default);
    Task RecordValidationTimestampAsync(string licenseId, DateTime utcNow, CancellationToken cancellationToken = default);
    Task<AdminDashboardMetrics> GetDashboardMetricsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<IssuedLicenseRecord>> GetRecentlyActivatedAsync(int limit = 10, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<IssuedLicenseRecord>> GetRecentlyRevokedAsync(int limit = 10, CancellationToken cancellationToken = default);
    Task<bool> IsRevokedLocallyAsync(string licenseId, CancellationToken cancellationToken = default);
    Task MarkRevokedLocallyAsync(string licenseId, string reason, string actor, CancellationToken cancellationToken = default);
}

public interface IOptimizationRepository
{
    Task<long> InsertRunAsync(OptimizationRunRecord run, CancellationToken cancellationToken = default);
    Task<OptimizationRunRecord?> GetLatestRunAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OptimizationRunRecord>> GetRecentRunsAsync(int limit = 25, CancellationToken cancellationToken = default);
}

public interface IBackupRepository
{
    Task<long> InsertBackupAsync(RestoreBackupRecord backup, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RestoreBackupRecord>> GetBackupsAsync(int limit = 50, CancellationToken cancellationToken = default);
    Task<RestoreBackupRecord?> GetLatestUnrestoredBackupAsync(CancellationToken cancellationToken = default);
    Task MarkRestoredAsync(long backupId, DateTime restoredAtUtc, CancellationToken cancellationToken = default);
    Task DeleteBackupAsync(long backupId, CancellationToken cancellationToken = default);
}

public interface IAuditRepository
{
    Task InsertAsync(AuditLogEntry entry, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AuditLogEntry>> GetRecentAsync(int limit = 100, CancellationToken cancellationToken = default);
}

public interface ISystemInfoService
{
    HardwareStaticInfo GetStaticInfo();
    bool IsAdministrator();
    string GetMachineFingerprint();
}

public interface IHardwareTelemetryService
{
    Task<SystemTelemetrySnapshot> CaptureSnapshotAsync(MsiDetectionResult? msiState = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ProcessTelemetryItem>> GetTopProcessesAsync(int limit = 15, CancellationToken cancellationToken = default);
}

public interface IFpsTelemetryProvider
{
    bool IsCapturing { get; }
    string DiscoverPresentMonPath(string? configuredPath = null);
    Task StartCaptureAsync(int targetPid, string processName, string? configuredPresentMonPath = null, CancellationToken cancellationToken = default);
    Task StopCaptureAsync();
    FpsTelemetrySnapshot GetCurrentSnapshot(MsiDetectionResult? msiState = null, string? configuredPresentMonPath = null);
    Task<(double? Fps, string SourceNote)> TrySampleFpsAsync(MsiDetectionResult? msiState, CancellationToken cancellationToken = default);
}

public interface IMsiDetectionService
{
    Task<MsiDetectionResult> DetectAsync(string? configuredInstallPath = null, CancellationToken cancellationToken = default);
    Task<string?> AutoDiscoverInstallPathAsync(CancellationToken cancellationToken = default);
    bool ValidateInstallPath(string? path);
}

public interface ILicenseService
{
    Task<LicenseRecord> GetCurrentStatusAsync(CancellationToken cancellationToken = default);
    Task<LicenseValidationResult> ValidateCurrentLicenseAsync(DateTime? utcNowOverride = null, CancellationToken cancellationToken = default);
    Task<LicenseValidationResult> ActivateByKeyAsync(string licenseKey, DateTime? utcNowOverride = null, CancellationToken cancellationToken = default);
    Task<LicenseValidationResult> ImportSignedLicenseAsync(string signedLicenseJson, DateTime? utcNowOverride = null, CancellationToken cancellationToken = default);
    Task<string> ExportLicenseRequestAsync(string customerIdentifier, SubscriptionType requestedType, DateTime? customExpiryUtc = null, bool isRecovery = false, string previousLicenseId = "", CancellationToken cancellationToken = default);
    Task DeactivateAsync(CancellationToken cancellationToken = default);
    Task<ServerConnectivityStatus> CheckServerHealthAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new ServerConnectivityStatus { IsConnected = false, StatusMessage = "Local validation only" });
}

public interface ICustomerLicenseVerifier
{
    string PublicKeyThumbprint { get; }
    bool TryLoadPublicKeyPem(string publicKeyPem);
    LicenseValidationResult VerifySignedDocument(string signedLicenseJson, string expectedDeviceFingerprint, DateTime? utcNow = null, DateTime? lastObservedUtc = null);
    LicenseValidationResult VerifySignedIssuance(string signedLicenseJson, DateTime? utcNow = null, DateTime? lastObservedUtc = null);
}

public interface IAdminSigningService
{
    bool IsSigningKeyProvisioned { get; }
    string PublicKeyPem { get; }
    string PublicKeyThumbprint { get; }
    Task InitializeSigningKeyVaultAsync(CancellationToken cancellationToken = default);
    SignedLicenseDocument SignLicensePayload(LicensePayload payload);
}

public interface IAdminLicensingService
{
    Task<(bool Success, string Message, IssuedLicenseRecord? Record)> GenerateFiveLetterLicenseAsync(
        UserAccount actor,
        SubscriptionType subscriptionType,
        CancellationToken cancellationToken = default);

    Task<(bool Success, string Message, IssuedLicenseRecord? Record)> RevokeLicenseAsync(
        UserAccount actor,
        string licenseId,
        string reason,
        CancellationToken cancellationToken = default);

    Task<(bool Success, string Message, IssuedLicenseRecord? Record)> ResetLicenseDeviceAsync(
        UserAccount actor,
        string licenseId,
        CancellationToken cancellationToken = default);

    Task<(bool Success, string Message, IssuedLicenseRecord? Record)> CreateAndSignLicenseAsync(
        UserAccount actor,
        string customerIdentifier,
        string deviceFingerprint,
        SubscriptionType subscriptionType,
        DateTime? customExpiryUtc = null,
        CancellationToken cancellationToken = default);

    Task<(bool Success, string Message, IssuedLicenseRecord? Record)> UpdateLicenseExpiryAsync(
        UserAccount actor,
        string licenseId,
        SubscriptionType newSubscriptionType,
        DateTime? newCustomExpiryUtc,
        CancellationToken cancellationToken = default);

    Task<(bool Success, string Message, IssuedLicenseRecord? Record)> UpdateLicenseStatusAsync(
        UserAccount actor,
        string licenseId,
        LicenseStatus newStatus,
        CancellationToken cancellationToken = default);

    Task<(bool Success, string Message, LicenseRequestDocument? Request)> ParseLicenseRequestAsync(
        UserAccount actor,
        string requestJson,
        CancellationToken cancellationToken = default);
}

public interface ISecureAdminCredentialStore
{
    void SaveCredentials(string username, string password, bool autoLoginEnabled);
    RememberedAdminCredentials? LoadCredentials();
    void ClearCredentials();

    AdminAutoLoginSession CreateAndSaveSession(UserAccount admin, int lifetimeDays = 7);
    AdminAutoLoginSession? LoadSession();
    bool ValidateSessionToken(AdminAutoLoginSession session, DateTime? utcNow = null);
    void ClearAutoLoginSession();
}

public interface ISecureLicenseKeyStore
{
    void SaveLicenseKey(string licenseKey);
    string? LoadSavedLicenseKey();
    void ClearSavedLicenseKey();
    void SaveActivationCache(SealedCustomerActivationCache cache) { }
    SealedCustomerActivationCache? LoadActivationCache() => null;
    void ClearActivationCache() { }
}

public interface IAuthenticationService
{
    Task<bool> IsFirstTimeSetupRequiredAsync(CancellationToken cancellationToken = default);
    Task<bool> AreFiveAdminsProvisionedAsync(CancellationToken cancellationToken = default);
    Task<(bool Success, int ProvisionedCount, string Message)> EnsureDefaultFiveAdminsProvisionedAsync(CancellationToken cancellationToken = default);
    Task<(bool Success, string Message, UserAccount? Admin)> CreatePrimaryAdminAsync(string username, string password, string confirmPassword, CancellationToken cancellationToken = default);
    Task<(bool Success, string Message)> ProvisionFiveAdminsAsync(IReadOnlyList<AdminProvisioningEntry> entries, CancellationToken cancellationToken = default);
    Task<(bool Success, string Message, UserAccount? User)> LoginAsync(string username, string password, CancellationToken cancellationToken = default);
    Task<(bool Success, string Message, UserAccount? User)> LoginAtAsync(string username, string password, DateTime utcNow, CancellationToken cancellationToken = default);
    Task<(bool Success, string Message, UserAccount? User)> AuthenticateSessionAsync(AdminAutoLoginSession session, ISecureAdminCredentialStore store, DateTime? utcNow = null, CancellationToken cancellationToken = default);
    Task<(bool Success, string Message, UserAccount? CreatedUser)> CreateAdditionalAdminAsync(string username, string password, string confirmPassword, UserRole role, AdminPermission permissions, UserAccount actor, CancellationToken cancellationToken = default);
    Task<(bool Success, string Message)> UpdateAdminPermissionsAsync(long userId, UserRole role, AdminPermission permissions, UserAccount actor, CancellationToken cancellationToken = default);
    Task<(bool Success, string Message)> ChangeOwnPasswordAsync(long userId, string currentPassword, string newPassword, string confirmPassword, CancellationToken cancellationToken = default);
    Task<(bool Success, string Message)> CreateUserAsync(string username, string password, UserRole role, string actor, CancellationToken cancellationToken = default);
    Task<(bool Success, string Message)> ResetPasswordAsync(long userId, string newPassword, UserAccount actor, CancellationToken cancellationToken = default);
    Task<(bool Success, string Message)> SetUserActiveAsync(long userId, bool isActive, UserAccount actor, CancellationToken cancellationToken = default);
    Task<(bool Success, string Message)> DeleteUserAsync(long userId, UserAccount actor, CancellationToken cancellationToken = default);
}

public interface IPowerPlanService
{
    string GetActivePowerPlanGuid();
    string GetActivePowerPlanName();
    Task<(bool Success, string Message)> SetPowerPlanAsync(string schemeGuid, CancellationToken cancellationToken = default);
    bool IsSchemeAvailable(string schemeGuid) => true;
}

public interface ISoundNotificationService
{
    void PlayGodModeActivated(bool soundEnabled);
    void PlayGodModeDeactivated(bool soundEnabled);
}

public interface ICentralErrorHandler
{
    void HandleException(Exception exception, string source, bool isFatal = false, Action<string, string>? notifyUser = null);
    string RedactSensitiveDetails(string input);
}

public interface IStartupService
{
    bool IsStartWithWindowsEnabled();
    void SetStartWithWindows(bool enabled, string executablePath);
}

public interface IBackupRestoreService
{
    Task<RestoreBackupRecord> CreateSnapshotAsync(string name, string triggerType, MsiDetectionResult? msiState, string actor, CancellationToken cancellationToken = default);
    Task<(bool Success, string Message)> RestoreSnapshotAsync(long backupId, string actor, CancellationToken cancellationToken = default);
    Task<(bool Success, string Message)> RestoreLatestAsync(string actor, CancellationToken cancellationToken = default);
    Task<(bool IsValid, string Message)> ValidateBackupAsync(long backupId, CancellationToken cancellationToken = default);
    Task<RestoreBackupRecord?> GetPendingRecoverySnapshotAsync(CancellationToken cancellationToken = default);
}

public interface IOptimizationService
{
    bool IsBoostActive { get; }
    bool IsGodModeActive { get; }
    bool IsLiveMonitoringActive { get; }
    int OptimizationProgressPercent { get; }
    string OptimizationProgressMessage { get; }
    OptimizationStatus CurrentStatus { get; }
    PerformanceMode ActiveMode { get; }
    PerformanceComparisonReport? LastComparisonReport { get; }
    event EventHandler? ProgressChanged;
    event EventHandler? OptimizationStateChanged;

    Task<StartBoostPlan> PrepareBoostPlanAsync(PerformanceMode mode, string actor, CancellationToken cancellationToken = default);
    Task<PerformanceComparisonReport> ExecuteApprovedBoostAsync(StartBoostPlan plan, string actor, CancellationToken cancellationToken = default);
    Task<OptimizationRunRecord> StartBoostAsync(PerformanceMode mode, string actor, CancellationToken cancellationToken = default);
    Task<OptimizationRunRecord> StopAndRestoreAsync(string actor, CancellationToken cancellationToken = default);
    Task<OptimizationRunRecord> EmergencyStopAsync(string actor, CancellationToken cancellationToken = default);
}

public interface ISafetyDiagnosticsService
{
    Task<IReadOnlyList<SystemSafetyCheck>> RunChecksAsync(MsiDetectionResult? msiState, CancellationToken cancellationToken = default);
}

public interface IAppSessionService
{
    LicenseRecord CurrentLicense { get; }
    UserAccount? CurrentUser { get; }
    bool IsLicenseValid { get; }
    bool IsAuthenticated { get; }
    event EventHandler? SessionChanged;
    void SetLicense(LicenseRecord license);
    void SetCurrentUser(UserAccount? user);
}

public interface INavigationService
{
    AppPage CurrentPage { get; }
    event EventHandler<AppPage>? CurrentPageChanged;
    void NavigateTo(AppPage page);
}
