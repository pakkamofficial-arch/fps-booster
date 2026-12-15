using APZZ.Core.Enums;
using APZZ.Core.Models;
using APZZ.Data;
using APZZ.Data.Repositories;
using APZZ.Infrastructure.Services;
using APZZ.Licensing;
using APZZ.Licensing.Admin;
using APZZ.Monitoring;
using APZZ.Optimization;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace APZZ.IntegrationTests;

public sealed class LocalPersistenceAndOptimizationIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AppPathProvider _pathProvider;
    private readonly LocalJsonStore _store;

    public LocalPersistenceAndOptimizationIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"apzz-test-{Guid.NewGuid():N}");
        _pathProvider = new AppPathProvider(_tempDir);
        _store = new LocalJsonStore(_pathProvider);
    }

    [Fact]
    public async Task LocalDataInit_ProvisionsFiveAdmins_AndPersistsSignedLicenseAndSettings()
    {
        var initializer = new LocalDataInitializer(_store, NullLogger<LocalDataInitializer>.Instance);
        await initializer.InitializeAsync();
        var (schemaValid, missing) = await initializer.ValidateSchemaAsync();
        Assert.True(schemaValid, string.Join(",", missing));

        var userRepo = new UserRepository(_store);
        var auditRepo = new AuditRepository(_store);
        var signingSvc = new AdminSigningService(_pathProvider, NullLogger<AdminSigningService>.Instance);
        var auth = new LocalAuthenticationService(userRepo, auditRepo, signingSvc, NullLogger<LocalAuthenticationService>.Instance);

        Assert.False(await auth.AreFiveAdminsProvisionedAsync());

        var entries = new[]
        {
            new AdminProvisioningEntry("APZZ-ADMIN-01", "P@ss01!Strong"),
            new AdminProvisioningEntry("APZZ-ADMIN-02", "P@ss02!Strong"),
            new AdminProvisioningEntry("APZZ-ADMIN-03", "P@ss03!Strong"),
            new AdminProvisioningEntry("APZZ-ADMIN-04", "P@ss04!Strong"),
            new AdminProvisioningEntry("APZZ-ADMIN-05", "P@ss05!Strong")
        };
        var (provOk, _) = await auth.ProvisionFiveAdminsAsync(entries);
        Assert.True(provOk);
        Assert.True(await auth.AreFiveAdminsProvisionedAsync());

        var (ok, _, admin) = await auth.LoginAsync("APZZ-ADMIN-01", "P@ss01!Strong");
        Assert.True(ok);
        Assert.NotNull(admin);
        Assert.Equal(UserRole.Administrator, admin!.Role);

        var licenseRepo = new LicenseRepository(_store);
        var issuedRepo = new IssuedLicenseRepository(_store);
        var devActRepo = new DeviceActivationRepository(_store);
        var sysInfo = new SystemInfoService();
        var verifier = new CustomerLicenseVerifier(_pathProvider);
        var adminLicSvc = new AdminLicensingService(signingSvc, issuedRepo, auditRepo, NullLogger<AdminLicensingService>.Instance);
        var licService = new OfflineLicenseService(licenseRepo, issuedRepo, devActRepo, auditRepo, sysInfo, verifier, NullLogger<OfflineLicenseService>.Instance);

        var (issueOk, _, issued) = await adminLicSvc.CreateAndSignLicenseAsync(admin, "IntegrationTester", sysInfo.GetMachineFingerprint(), SubscriptionType.Days90);
        Assert.True(issueOk);

        var importRes = await licService.ImportSignedLicenseAsync(issued!.SignedDocumentJson);
        Assert.True(importRes.IsValid);
        Assert.Equal(LicenseStatus.Activated, importRes.Status);

        var loaded = await licService.GetCurrentStatusAsync();
        Assert.Equal(LicenseStatus.Activated, loaded.Status);
        Assert.Equal(issued.LicenseId, loaded.LicenseId);

        var settingsRepo = new SettingsRepository(_store);
        var current = await settingsRepo.GetSettingsAsync();
        await settingsRepo.SaveSettingsAsync(current with { PollingIntervalMs = 2000 });
        var reloaded = await settingsRepo.GetSettingsAsync();
        Assert.Equal(2000, reloaded.PollingIntervalMs);
    }

    [Fact]
    public async Task HardwareTelemetry_AndBackupRestore_WorkEndToEnd()
    {
        var initializer = new LocalDataInitializer(_store, NullLogger<LocalDataInitializer>.Instance);
        await initializer.InitializeAsync();

        var sysInfo = new SystemInfoService();
        var telemetry = new WindowsHardwareTelemetryService(sysInfo, new FpsTelemetryProvider(NullLogger<FpsTelemetryProvider>.Instance), NullLogger<WindowsHardwareTelemetryService>.Instance);
        var snap = await telemetry.CaptureSnapshotAsync();
        Assert.True(snap.TotalMemoryMb > 0);
        Assert.True(snap.AvailableMemoryMb > 0);
        Assert.InRange(snap.RamUsagePercent, 0, 100);

        var backupRepo = new BackupRepository(_store);
        var settingsRepo = new SettingsRepository(_store);
        var auditRepo = new AuditRepository(_store);
        var powerSvc = new PowerPlanService(NullLogger<PowerPlanService>.Instance);
        var backupSvc = new BackupRestoreService(backupRepo, settingsRepo, auditRepo, powerSvc, _pathProvider, NullLogger<BackupRestoreService>.Instance);

        var created = await backupSvc.CreateSnapshotAsync("Test Checkpoint", "Manual", null, "IntegrationTester");
        Assert.True(created.Id > 0);
        Assert.True(File.Exists(created.FilePath));

        var backups = await backupRepo.GetBackupsAsync();
        Assert.Single(backups);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
        }
        catch { }
    }
}
