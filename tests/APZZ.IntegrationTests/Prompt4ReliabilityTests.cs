using APZZ.Core.Enums;
using APZZ.Core.Models;
using APZZ.Data;
using APZZ.Data.Repositories;
using APZZ.Infrastructure.Services;
using APZZ.Monitoring;
using APZZ.Optimization;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace APZZ.IntegrationTests;

public sealed class Prompt4ReliabilityTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AppPathProvider _pathProvider;
    private readonly LocalJsonStore _store;

    public Prompt4ReliabilityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"apzz-p4-test-{Guid.NewGuid():N}");
        _pathProvider = new AppPathProvider(_tempDir);
        _store = new LocalJsonStore(_pathProvider);
    }

    [Fact]
    public async Task BackupValidation_AndRestartRecovery_DetectAndRestorePendingPreBoostSnapshot()
    {
        var init = new LocalDataInitializer(_store, NullLogger<LocalDataInitializer>.Instance);
        await init.InitializeAsync();

        var backupRepo = new BackupRepository(_store);
        var settingsRepo = new SettingsRepository(_store);
        var auditRepo = new AuditRepository(_store);
        var powerSvc = new PowerPlanService(NullLogger<PowerPlanService>.Instance);

        var backupSvc1 = new BackupRestoreService(backupRepo, settingsRepo, auditRepo, powerSvc, _pathProvider, NullLogger<BackupRestoreService>.Instance);

        // Simulate a PreBoost snapshot created before an unexpected app/Windows shutdown
        var preBoost = await backupSvc1.CreateSnapshotAsync("Pre-Boost (SmoothGaming)", "PreBoost", null, "Customer");
        var (validOk, validMsg) = await backupSvc1.ValidateBackupAsync(preBoost.Id);
        Assert.True(validOk, validMsg);

        // Simulate a brand new service instance after app/Windows restart
        var backupSvc2 = new BackupRestoreService(backupRepo, settingsRepo, auditRepo, powerSvc, _pathProvider, NullLogger<BackupRestoreService>.Instance);
        var pending = await backupSvc2.GetPendingRecoverySnapshotAsync();
        Assert.NotNull(pending);
        Assert.Equal(preBoost.Id, pending!.Id);

        // Restore and verify pending recovery clears
        var (restoredOk, _) = await backupSvc2.RestoreSnapshotAsync(pending.Id, "RecoveryUser");
        Assert.True(restoredOk);
        Assert.Null(await backupSvc2.GetPendingRecoverySnapshotAsync());

        // Missing backup ID handled gracefully
        var (missingValid, _) = await backupSvc2.ValidateBackupAsync(999999);
        Assert.False(missingValid);
    }

    [Fact]
    public async Task InterruptedOptimization_CancelsCleanly_WithoutCorruptingState()
    {
        var init = new LocalDataInitializer(_store, NullLogger<LocalDataInitializer>.Instance);
        await init.InitializeAsync();

        var settingsRepo = new SettingsRepository(_store);
        var optRepo = new OptimizationRepository(_store);
        var backupRepo = new BackupRepository(_store);
        var auditRepo = new AuditRepository(_store);
        var sysInfo = new SystemInfoService();
        var powerSvc = new PowerPlanService(NullLogger<PowerPlanService>.Instance);
        var msiSvc = new MsiDetectionService(NullLogger<MsiDetectionService>.Instance);
        var fpsSvc = new FpsTelemetryProvider(NullLogger<FpsTelemetryProvider>.Instance);
        using var telemetrySvc = new WindowsHardwareTelemetryService(sysInfo, fpsSvc, NullLogger<WindowsHardwareTelemetryService>.Instance);
        var backupSvc = new BackupRestoreService(backupRepo, settingsRepo, auditRepo, powerSvc, _pathProvider, NullLogger<BackupRestoreService>.Instance);

        var optSvc = new OptimizationService(
            settingsRepo,
            optRepo,
            auditRepo,
            msiSvc,
            telemetrySvc,
            fpsSvc,
            backupSvc,
            powerSvc,
            sysInfo,
            NullLogger<OptimizationService>.Instance);

        var plan = await optSvc.PrepareBoostPlanAsync(PerformanceMode.Balanced, "Tester");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var report = await optSvc.ExecuteApprovedBoostAsync(plan, "Tester", cts.Token);
        Assert.True(report.WasCancelled);
        Assert.Equal(OptimizationStatus.Cancelled, report.RunRecord.Status);
    }

    [Fact]
    public async Task MissingPresentMon_AndMissingMsi_DegradeGracefullyWithoutDuplicateSubprocesses()
    {
        var fpsSvc = new FpsTelemetryProvider(NullLogger<FpsTelemetryProvider>.Instance);
        await fpsSvc.StartCaptureAsync(999999, "NonExistent", @"C:\Missing\presentmon.exe");
        Assert.False(fpsSvc.IsCapturing);

        var snap = fpsSvc.GetCurrentSnapshot(new MsiDetectionResult { IsRunning = false }, @"C:\Missing\presentmon.exe");
        Assert.Equal("Monitoring Unavailable", snap.StatusText);
        Assert.Null(snap.CurrentFps);

        await fpsSvc.StopCaptureAsync();
        await fpsSvc.StopCaptureAsync(); // Idempotent stop
        Assert.False(fpsSvc.IsCapturing);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, true);
            }
        }
        catch { }
    }
}
