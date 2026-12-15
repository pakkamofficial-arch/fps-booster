using System.Text;
using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using APZZ.Data;
using APZZ.Data.Repositories;
using APZZ.Infrastructure.Services;
using APZZ.Licensing;
using APZZ.Licensing.Admin;
using APZZ.Optimization;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace APZZ.IntegrationTests;

public sealed class FinalRequirementsIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AppPathProvider _pathProvider;
    private readonly LocalJsonStore _store;

    public FinalRequirementsIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"apzz-finalreq-{Guid.NewGuid():N}");
        _pathProvider = new AppPathProvider(_tempDir);
        _store = new LocalJsonStore(_pathProvider);
    }

    [Fact]
    public async Task DpapiAdminCredentialStore_SessionToken_AutoLogin_Expiry_AndLogout_WorkEndToEnd()
    {
        var init = new LocalDataInitializer(_store, NullLogger<LocalDataInitializer>.Instance);
        await init.InitializeAsync();

        var userRepo = new UserRepository(_store);
        var auditRepo = new AuditRepository(_store);
        var signingSvc = new AdminSigningService(_pathProvider, NullLogger<AdminSigningService>.Instance);
        var authSvc = new LocalAuthenticationService(userRepo, auditRepo, signingSvc, NullLogger<LocalAuthenticationService>.Instance);
        await authSvc.EnsureDefaultFiveAdminsProvisionedAsync();

        var (ok, _, admin1) = await authSvc.LoginAsync("APZZ-ADMIN-01", "Apzz@101");
        Assert.True(ok);
        Assert.NotNull(admin1);

        var store = new DpapiAdminCredentialStore(_pathProvider);

        Assert.Null(store.LoadCredentials());

        store.SaveCredentials("APZZ-ADMIN-01", "Apzz@101", autoLoginEnabled: true);

        var dpapiFile = Path.Combine(_pathProvider.AppDataDirectory, "AdminVault", "remembered-admin.dpapi");
        Assert.True(File.Exists(dpapiFile));

        // Verify zero plaintext password or username in stored file
        var rawContent = Encoding.UTF8.GetString(File.ReadAllBytes(dpapiFile));
        Assert.DoesNotContain("Apzz@101", rawContent, StringComparison.Ordinal);
        Assert.DoesNotContain("APZZ-ADMIN-01", rawContent, StringComparison.Ordinal);

        var loaded = store.LoadCredentials();
        Assert.NotNull(loaded);
        Assert.Equal("APZZ-ADMIN-01", loaded!.Username);
        Assert.Equal("Apzz@101", loaded.Password);
        Assert.True(loaded.AutoLoginEnabled);

        // Create and verify encrypted DPAPI Auto-Login Session Token
        var session = store.CreateAndSaveSession(admin1!, lifetimeDays: 7);
        var loadedSession = store.LoadSession();
        Assert.NotNull(loadedSession);
        Assert.True(store.ValidateSessionToken(loadedSession!));

        // Authenticate via valid session token cleanly
        var (sessAuthOk, _, sessUser) = await authSvc.AuthenticateSessionAsync(loadedSession!, store);
        Assert.True(sessAuthOk);
        Assert.Equal("APZZ-ADMIN-01", sessUser!.Username);

        // Reject tampered HMAC token
        var tamperedSession = loadedSession! with { HmacHex = new string('0', 64) };
        Assert.False(store.ValidateSessionToken(tamperedSession));

        // Reject expired session token and clear session automatically
        var (expiredOk, _, _) = await authSvc.AuthenticateSessionAsync(loadedSession!, store, loadedSession.ExpiresAtUtc.AddMinutes(1));
        Assert.False(expiredOk);
        Assert.Null(store.LoadSession());

        // Logout clears Auto-Login session while keeping Remember Me credentials until explicitly cleared
        store.CreateAndSaveSession(admin1!, lifetimeDays: 7);
        store.ClearAutoLoginSession();
        Assert.Null(store.LoadSession());
        Assert.NotNull(store.LoadCredentials());

        // Clear Saved Credentials / Uncheck Remember Me deletes everything
        store.ClearCredentials();
        Assert.False(File.Exists(dpapiFile));
        Assert.Null(store.LoadCredentials());
        Assert.Null(store.LoadSession());
    }

    [Fact]
    public void CentralErrorNotificationService_RateLimitsDuplicates_AndRedactsSensitiveTokens()
    {
        var handler = new CentralErrorNotificationService(
            NullLogger<CentralErrorNotificationService>.Instance,
            TimeSpan.FromSeconds(30));

        var secretErr = new InvalidOperationException("Login failed for password=SuperSecret#2026 token=abc123xyz");
        var redacted = handler.RedactSensitiveDetails(secretErr.Message);
        Assert.DoesNotContain("SuperSecret#2026", redacted);
        Assert.DoesNotContain("abc123xyz", redacted);
        Assert.Contains("password=[REDACTED]", redacted);
        Assert.Contains("token=[REDACTED]", redacted);

        int dialogsShown = 0;
        for (int i = 0; i < 10; i++)
        {
            handler.HandleException(secretErr, "TestDispatcher", isFatal: false, notifyUser: (_, _) => dialogsShown++);
        }

        Assert.Equal(1, dialogsShown);
        Assert.Equal(1, handler.ShownDialogCount);
        Assert.Equal(9, handler.SuppressedDuplicateCount);
    }

    [Fact]
    public async Task DpapiLicenseKeyStore_ProtectsKey_AndNeverBypassesStartupValidation()
    {
        var init = new LocalDataInitializer(_store, NullLogger<LocalDataInitializer>.Instance);
        await init.InitializeAsync();

        var userRepo = new UserRepository(_store);
        var auditRepo = new AuditRepository(_store);
        var issuedRepo = new IssuedLicenseRepository(_store);
        var licenseRepo = new LicenseRepository(_store);
        var devRepo = new DeviceActivationRepository(_store);
        var signingSvc = new AdminSigningService(_pathProvider, NullLogger<AdminSigningService>.Instance);
        var authSvc = new LocalAuthenticationService(userRepo, auditRepo, signingSvc, NullLogger<LocalAuthenticationService>.Instance);
        var adminLicSvc = new AdminLicensingService(signingSvc, issuedRepo, auditRepo, NullLogger<AdminLicensingService>.Instance);

        await authSvc.EnsureDefaultFiveAdminsProvisionedAsync();
        var (_, _, admin1) = await authSvc.LoginAsync("APZZ-ADMIN-01", "Apzz@101");
        Assert.NotNull(admin1);

        var (genOk, _, issued) = await adminLicSvc.GenerateFiveLetterLicenseAsync(admin1!, SubscriptionType.Days30);
        Assert.True(genOk);
        Assert.NotNull(issued);

        var verifier = new CustomerLicenseVerifier(_pathProvider);
        verifier.TryLoadPublicKeyPem(signingSvc.PublicKeyPem);

        var customerSvc = new OfflineLicenseService(
            licenseRepo, issuedRepo, devRepo, auditRepo,
            new FakeSystemInfo("FINGERPRINT-REMEMBER-PC1"),
            verifier,
            NullLogger<OfflineLicenseService>.Instance);

        var actRes = await customerSvc.ActivateByKeyAsync(issued!.LicenseKey);
        Assert.True(actRes.IsValid);

        // Remember Key via DPAPI store
        var keyStore = new DpapiLicenseKeyStore(_pathProvider);
        keyStore.SaveLicenseKey(issued.LicenseKey.ToLowerInvariant());

        var dpapiFile = Path.Combine(_pathProvider.AppDataDirectory, "remembered-license.dpapi");
        Assert.True(File.Exists(dpapiFile));
        var rawText = Encoding.UTF8.GetString(File.ReadAllBytes(dpapiFile));
        Assert.DoesNotContain(issued.LicenseKey, rawText, StringComparison.OrdinalIgnoreCase);

        var savedKey = keyStore.LoadSavedLicenseKey();
        Assert.Equal(issued.LicenseKey, savedKey);

        // Revoking license still invalidates startup validation even when key is remembered
        await adminLicSvc.RevokeLicenseAsync(admin1!, issued.LicenseId, "Test revocation");
        var postRevokeValidation = await customerSvc.ValidateCurrentLicenseAsync();
        Assert.False(postRevokeValidation.IsValid);
        Assert.Equal("License Revoked", postRevokeValidation.Message);

        // Clear saved license removes DPAPI file
        keyStore.ClearSavedLicenseKey();
        Assert.Null(keyStore.LoadSavedLicenseKey());
        Assert.False(File.Exists(dpapiFile));
    }

    [Fact]
    public async Task PrimaryAdmin_CanManageSecondaryAdminPermissions_AndNonPrimaryIsBlocked()
    {
        var init = new LocalDataInitializer(_store, NullLogger<LocalDataInitializer>.Instance);
        await init.InitializeAsync();

        var userRepo = new UserRepository(_store);
        var auditRepo = new AuditRepository(_store);
        var signingSvc = new AdminSigningService(_pathProvider, NullLogger<AdminSigningService>.Instance);
        var authSvc = new LocalAuthenticationService(userRepo, auditRepo, signingSvc, NullLogger<LocalAuthenticationService>.Instance);

        await authSvc.EnsureDefaultFiveAdminsProvisionedAsync();
        var (_, _, admin1) = await authSvc.LoginAsync("APZZ-ADMIN-01", "Apzz@101");
        var (_, _, admin2) = await authSvc.LoginAsync("APZZ-ADMIN-02", "Apzz@102");
        Assert.NotNull(admin1);
        Assert.NotNull(admin2);

        // Non-primary admin cannot modify permissions
        var (unauthOk, _) = await authSvc.UpdateAdminPermissionsAsync(
            admin2!.Id, UserRole.Administrator, AdminPermission.All, admin2);
        Assert.False(unauthOk);

        // Primary admin updates secondary admin permissions (ManageAdmins stripped safely)
        var (updOk, _) = await authSvc.UpdateAdminPermissionsAsync(
            admin2.Id,
            UserRole.Operator,
            AdminPermission.ViewLicenses | AdminPermission.IssueLicense | AdminPermission.ManageAdmins,
            admin1!);
        Assert.True(updOk);

        var refreshed2 = await userRepo.GetByIdAsync(admin2.Id);
        Assert.NotNull(refreshed2);
        Assert.True(refreshed2!.Permissions.HasFlag(AdminPermission.IssueLicense));
        Assert.False(refreshed2.Permissions.HasFlag(AdminPermission.ManageAdmins));
        Assert.False(refreshed2.Permissions.HasFlag(AdminPermission.SuspendOrRevokeLicense));

        // Primary admin cannot be altered/demoted
        var (selfDemoteOk, _) = await authSvc.UpdateAdminPermissionsAsync(
            admin1.Id, UserRole.Operator, AdminPermission.ViewLicenses, admin1);
        Assert.False(selfDemoteOk);
    }

    [Fact]
    public async Task ThemePreference_OptimizationProgress_Restore_AndStreamingAppProtection_WorkCorrectly()
    {
        var init = new LocalDataInitializer(_store, NullLogger<LocalDataInitializer>.Instance);
        await init.InitializeAsync();

        var settingsRepo = new SettingsRepository(_store);
        var optRepo = new OptimizationRepository(_store);
        var backupRepo = new BackupRepository(_store);
        var auditRepo = new AuditRepository(_store);

        // Verify ThemePreference persists cleanly across reads
        var initialSettings = await settingsRepo.GetSettingsAsync();
        Assert.Equal("Dark", initialSettings.ThemePreference);
        await settingsRepo.SaveSettingsAsync(initialSettings with { ThemePreference = "Light" });
        Assert.Equal("Light", (await settingsRepo.GetSettingsAsync()).ThemePreference);

        // Verify streaming/recording/communication/emulator/defender processes are protected
        Assert.True(SafeSystemHygiene.IsProtectedProcess("obs64"));
        Assert.True(SafeSystemHygiene.IsProtectedProcess("Discord"));
        Assert.True(SafeSystemHygiene.IsProtectedProcess("Zoom"));
        Assert.True(SafeSystemHygiene.IsProtectedProcess("Teams"));
        Assert.True(SafeSystemHygiene.IsProtectedProcess("HD-Player"));
        Assert.True(SafeSystemHygiene.IsProtectedProcess("MsMpEng"));
        Assert.False(SafeSystemHygiene.IsProtectedProcess("notepad"));

        // Verify OptimizationService fires live progress and cleanly executes + stops/restores
        var powerPlan = new FakePowerPlanService();
        var backupSvc = new BackupRestoreService(backupRepo, settingsRepo, auditRepo, powerPlan, _pathProvider, NullLogger<BackupRestoreService>.Instance);
        var telemetrySvc = new FakeTelemetryService();
        var optSvc = new OptimizationService(
            settingsRepo, optRepo, auditRepo,
            new FakeMsiService(),
            telemetrySvc,
            new FakeFpsProvider(),
            backupSvc,
            powerPlan,
            new FakeSystemInfo("OPT-TEST-PC"),
            NullLogger<OptimizationService>.Instance);

        var progressUpdates = new List<int>();
        optSvc.ProgressChanged += (_, _) => progressUpdates.Add(optSvc.OptimizationProgressPercent);

        int stateTransitions = 0;
        optSvc.OptimizationStateChanged += (_, _) => stateTransitions++;

        // Verify SoundEffectsEnabled persists cleanly in SettingsRepository
        await settingsRepo.SaveSettingsAsync((await settingsRepo.GetSettingsAsync()) with { SoundEffectsEnabled = false });
        Assert.False((await settingsRepo.GetSettingsAsync()).SoundEffectsEnabled);
        await settingsRepo.SaveSettingsAsync((await settingsRepo.GetSettingsAsync()) with { SoundEffectsEnabled = true });
        Assert.True((await settingsRepo.GetSettingsAsync()).SoundEffectsEnabled);

        var plan = await optSvc.PrepareBoostPlanAsync(PerformanceMode.GodMode, "testuser");
        Assert.NotNull(plan.BackupSnapshot);
        Assert.Contains(55, progressUpdates);
        Assert.Contains(100, progressUpdates);
        Assert.NotEmpty(plan.BottleneckSummary);
        Assert.NotEmpty(plan.Recommendations);

        var report = await optSvc.ExecuteApprovedBoostAsync(plan, "testuser");
        Assert.True(optSvc.IsBoostActive);
        Assert.True(optSvc.IsGodModeActive);
        Assert.Equal(1, stateTransitions);
        Assert.Equal(100, optSvc.OptimizationProgressPercent);
        Assert.NotEmpty(report.HonestSummary);

        var stopRecord = await optSvc.StopAndRestoreAsync("testuser");
        Assert.False(optSvc.IsBoostActive);
        Assert.False(optSvc.IsGodModeActive);
        Assert.Equal(2, stateTransitions);
        Assert.Equal(OptimizationStatus.Restored, stopRecord.Status);
        Assert.Equal(100, optSvc.OptimizationProgressPercent);

        // Verify unsupported power scheme & thermal warning are honestly reported and skipped in GodMode
        powerPlan.AvailableSchemes.Clear();
        telemetrySvc.NextCpuTemp = 91.0;
        var hotPlan = await optSvc.PrepareBoostPlanAsync(PerformanceMode.GodMode, "testuser");
        Assert.True(hotPlan.HighThermalWarning);
        Assert.Contains("Thermal Warning", hotPlan.BottleneckSummary);
        Assert.Contains(hotPlan.ProposedActions, a => a.Id == "godmode_power_plan" && a.IsSkippedUnnecessary);
    }

    [Fact]
    public async Task OneDayLicense_GeneratesFiveLetters_Enforces24HourExpiry_AndSinglePcBinding()
    {
        var init = new LocalDataInitializer(_store, NullLogger<LocalDataInitializer>.Instance);
        await init.InitializeAsync();

        var userRepo = new UserRepository(_store);
        var auditRepo = new AuditRepository(_store);
        var issuedRepo = new IssuedLicenseRepository(_store);
        var licenseRepo = new LicenseRepository(_store);
        var devRepo = new DeviceActivationRepository(_store);
        var signingSvc = new AdminSigningService(_pathProvider, NullLogger<AdminSigningService>.Instance);
        var authSvc = new LocalAuthenticationService(userRepo, auditRepo, signingSvc, NullLogger<LocalAuthenticationService>.Instance);
        var adminLicSvc = new AdminLicensingService(signingSvc, issuedRepo, auditRepo, NullLogger<AdminLicensingService>.Instance);

        await authSvc.EnsureDefaultFiveAdminsProvisionedAsync();
        var (_, _, admin2) = await authSvc.LoginAsync("APZZ-ADMIN-02", "Apzz@102");
        Assert.NotNull(admin2);

        var (ok, _, rec) = await adminLicSvc.GenerateFiveLetterLicenseAsync(admin2!, SubscriptionType.Days1);
        Assert.True(ok);
        Assert.NotNull(rec);
        Assert.Equal("1 Day", rec!.ValidityDisplay);
        Assert.True(LicenseKeyGenerator.IsValidFiveLetterFormat(rec.LicenseKey));
        Assert.NotNull(rec.ExpiresAtUtc);
        Assert.InRange((rec.ExpiresAtUtc!.Value - rec.IssuedAtUtc).TotalHours, 23.99, 24.01);

        var verifier = new CustomerLicenseVerifier(_pathProvider);
        verifier.TryLoadPublicKeyPem(signingSvc.PublicKeyPem);

        var pc1 = new OfflineLicenseService(licenseRepo, issuedRepo, devRepo, auditRepo, new FakeSystemInfo("PC-1-ONEDAY"), verifier, NullLogger<OfflineLicenseService>.Instance);
        var pc2 = new OfflineLicenseService(licenseRepo, issuedRepo, devRepo, auditRepo, new FakeSystemInfo("PC-2-ONEDAY"), verifier, NullLogger<OfflineLicenseService>.Instance);

        var actOk = await pc1.ActivateByKeyAsync(rec.LicenseKey, rec.IssuedAtUtc.AddHours(1));
        Assert.True(actOk.IsValid);

        var rejectPc2 = await pc2.ActivateByKeyAsync(rec.LicenseKey, rec.IssuedAtUtc.AddHours(2));
        Assert.False(rejectPc2.IsValid);
        Assert.Equal("License Already Used on Another PC", rejectPc2.Message);

        var expiredAfter24h = await pc1.ValidateCurrentLicenseAsync(rec.IssuedAtUtc.AddHours(25));
        Assert.False(expiredAfter24h.IsValid);
        Assert.Equal(LicenseStatus.Expired, expiredAfter24h.Status);
    }

    private sealed class FakeSystemInfo(string fingerprint) : ISystemInfoService
    {
        public HardwareStaticInfo GetStaticInfo() => new();
        public bool IsAdministrator() => false;
        public string GetMachineFingerprint() => fingerprint;
    }

    private sealed class FakePowerPlanService : IPowerPlanService
    {
        public HashSet<string> AvailableSchemes { get; } = new(StringComparer.OrdinalIgnoreCase)
        {
            PowerPlanService.BalancedGuid,
            PowerPlanService.HighPerformanceGuid,
            PowerPlanService.UltimatePerformanceGuid
        };
        public string ActiveGuid { get; private set; } = PowerPlanService.BalancedGuid;
        public string GetActivePowerPlanGuid() => ActiveGuid;
        public string GetActivePowerPlanName() => "Balanced";
        public bool IsSchemeAvailable(string schemeGuid) => AvailableSchemes.Contains(schemeGuid);
        public Task<(bool Success, string Message)> SetPowerPlanAsync(string schemeGuid, CancellationToken cancellationToken = default)
        {
            ActiveGuid = schemeGuid;
            return Task.FromResult((true, $"Switched to {schemeGuid}"));
        }
    }

    private sealed class FakeMsiService : IMsiDetectionService
    {
        public Task<MsiDetectionResult> DetectAsync(string? configuredInstallPath = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new MsiDetectionResult { IsRunning = false });
        public Task<string?> AutoDiscoverInstallPathAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public bool ValidateInstallPath(string? path) => false;
    }

    private sealed class FakeTelemetryService : IHardwareTelemetryService
    {
        public double? NextCpuTemp { get; set; } = 52.0;
        public Task<SystemTelemetrySnapshot> CaptureSnapshotAsync(MsiDetectionResult? msiState = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new SystemTelemetrySnapshot { CpuUsagePercent = 25, RamUsagePercent = 40, AvailableMemoryMb = 8192, CpuTemperatureCelsius = NextCpuTemp });
        public Task<IReadOnlyList<ProcessTelemetryItem>> GetTopProcessesAsync(int limit = 15, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ProcessTelemetryItem>>(Array.Empty<ProcessTelemetryItem>());
    }

    private sealed class FakeFpsProvider : IFpsTelemetryProvider
    {
        public bool IsCapturing => false;
        public string DiscoverPresentMonPath(string? configuredPath = null) => string.Empty;
        public Task StartCaptureAsync(int targetPid, string processName, string? configuredPresentMonPath = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopCaptureAsync() => Task.CompletedTask;
        public FpsTelemetrySnapshot GetCurrentSnapshot(MsiDetectionResult? msiState = null, string? configuredPresentMonPath = null) => new();
        public Task<(double? Fps, string SourceNote)> TrySampleFpsAsync(MsiDetectionResult? msiState, CancellationToken cancellationToken = default)
            => Task.FromResult<(double?, string)>((null, "Unavailable in test"));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }
}
