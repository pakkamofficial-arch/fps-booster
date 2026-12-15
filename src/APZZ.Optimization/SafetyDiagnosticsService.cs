using APZZ.Core.Interfaces;
using APZZ.Core.Models;

namespace APZZ.Optimization;

public sealed class SafetyDiagnosticsService : ISafetyDiagnosticsService
{
    private readonly ISystemInfoService _systemInfoService;
    private readonly IAppPathProvider _pathProvider;
    private readonly IBackupRepository _backupRepository;
    private readonly IPowerPlanService _powerPlanService;

    public SafetyDiagnosticsService(
        ISystemInfoService systemInfoService,
        IAppPathProvider pathProvider,
        IBackupRepository backupRepository,
        IPowerPlanService powerPlanService)
    {
        _systemInfoService = systemInfoService;
        _pathProvider = pathProvider;
        _backupRepository = backupRepository;
        _powerPlanService = powerPlanService;
    }

    public async Task<IReadOnlyList<SystemSafetyCheck>> RunChecksAsync(
        MsiDetectionResult? msiState,
        CancellationToken cancellationToken = default)
    {
        var checks = new List<SystemSafetyCheck>();
        var isAdmin = _systemInfoService.IsAdministrator();

        checks.Add(new SystemSafetyCheck
        {
            Name = "Windows Privilege Context",
            Status = isAdmin ? "Elevated (Administrator)" : "Standard User",
            Detail = isAdmin
                ? "Full access to process priority, WMI thermal zones, and system power schemes."
                : "Running without Administrator elevation; some hardware thermal sensors or priority targets may be restricted.",
            IsPassed = isAdmin,
            IsWarning = !isAdmin
        });

        checks.Add(new SystemSafetyCheck
        {
            Name = "Non-Invasive MSI Policy",
            Status = "Enforced (Read-Only Detection)",
            Detail = msiState?.IsRunning == true
                ? $"Observing MSI PID {msiState.PrimaryPid} ({msiState.ProcessName}) without modifying or patching emulator binaries."
                : "MSI App Player binaries are never modified, patched, or replaced by APZZ ULTIMATE.",
            IsPassed = true,
            IsWarning = false
        });

        var planName = _powerPlanService.GetActivePowerPlanName();
        checks.Add(new SystemSafetyCheck
        {
            Name = "Active Windows Power Scheme",
            Status = planName,
            Detail = $"Power plan GUID {_powerPlanService.GetActivePowerPlanGuid()} is readable and reversible.",
            IsPassed = true,
            IsWarning = false
        });

        var backups = await _backupRepository.GetBackupsAsync(10, cancellationToken).ConfigureAwait(false);
        checks.Add(new SystemSafetyCheck
        {
            Name = "Rollback Snapshot Store",
            Status = backups.Count > 0 ? $"{backups.Count} Snapshot(s) Ready" : "No Snapshots Yet",
            Detail = $"Restore points stored at {_pathProvider.BackupsDirectory}",
            IsPassed = Directory.Exists(_pathProvider.BackupsDirectory),
            IsWarning = backups.Count == 0
        });

        var dbExists = File.Exists(_pathProvider.DatabasePath);
        checks.Add(new SystemSafetyCheck
        {
            Name = "Local Persistent Storage",
            Status = dbExists ? "Healthy" : "Missing",
            Detail = _pathProvider.DatabasePath,
            IsPassed = dbExists,
            IsWarning = !dbExists
        });

        return checks;
    }
}
