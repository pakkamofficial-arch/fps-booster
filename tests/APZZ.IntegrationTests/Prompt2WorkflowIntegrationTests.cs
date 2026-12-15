using APZZ.Core.Enums;
using APZZ.Data;
using APZZ.Data.Repositories;
using APZZ.Infrastructure.Services;
using APZZ.Monitoring;
using APZZ.Optimization;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace APZZ.IntegrationTests;

public sealed class Prompt2WorkflowIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AppPathProvider _pathProvider;
    private readonly LocalJsonStore _store;

    public Prompt2WorkflowIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"apzz-p2-test-{Guid.NewGuid():N}");
        _pathProvider = new AppPathProvider(_tempDir);
        _store = new LocalJsonStore(_pathProvider);
    }

    [Fact]
    public async Task HardwareTelemetry_CapturesAllPrompt2MetricsWithUnitsAndTimestamps()
    {
        var sysInfo = new SystemInfoService();
        var fpsProvider = new FpsTelemetryProvider(NullLogger<FpsTelemetryProvider>.Instance);
        using var telemetry = new WindowsHardwareTelemetryService(sysInfo, fpsProvider, NullLogger<WindowsHardwareTelemetryService>.Instance);

        var snap = await telemetry.CaptureSnapshotAsync();

        Assert.Equal("%", snap.CpuUsageMetric.Unit);
        Assert.Equal(SensorAvailability.Available, snap.CpuUsageMetric.Availability);
        Assert.Equal("MHz", snap.CpuClockMetric.Unit);
        Assert.Equal("GB", snap.AvailableMemoryMetric.Unit);
        Assert.Equal("hrs", snap.UptimeMetric.Unit);
        Assert.True(snap.SystemUptime.TotalSeconds > 0);
        Assert.True(snap.CapturedAtUtc <= DateTime.UtcNow.AddSeconds(1));
    }

    [Fact]
    public async Task StartBoostTenStepWorkflow_AndEmergencyStop_WorkEndToEnd()
    {
        var initializer = new LocalDataInitializer(_store, NullLogger<LocalDataInitializer>.Instance);
        await initializer.InitializeAsync();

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

        // Steps 1-7: Prepare Boost Plan in Balanced mode
        var plan = await optSvc.PrepareBoostPlanAsync(PerformanceMode.Balanced, "IntegrationTest");
        Assert.True(plan.SystemCompatible);
        Assert.NotNull(plan.BackupSnapshot);
        Assert.NotEmpty(plan.ProposedActions);

        // Unapprove all actions to test explicit user skip behavior
        foreach (var act in plan.ProposedActions)
        {
            act.IsApproved = false;
        }

        // Steps 8-10: Execute and compare
        var report = await optSvc.ExecuteApprovedBoostAsync(plan, "IntegrationTest");
        Assert.False(report.WasCancelled);
        Assert.Empty(report.ChangesApplied);
        Assert.NotEmpty(report.ChangesSkipped);
        Assert.True(report.RunRecord.Id > 0);

        // Emergency Stop safely restores and logs
        var stopRecord = await optSvc.EmergencyStopAsync("IntegrationTest");
        Assert.Equal(OptimizationStatus.Restored, stopRecord.Status);
        Assert.False(optSvc.IsBoostActive);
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
