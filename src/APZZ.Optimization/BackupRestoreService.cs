using System.Diagnostics;
using System.Text.Json;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using Microsoft.Extensions.Logging;

namespace APZZ.Optimization;

public sealed class BackupRestoreService : IBackupRestoreService
{
    private readonly IBackupRepository _backupRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IAuditRepository _auditRepository;
    private readonly IPowerPlanService _powerPlanService;
    private readonly IAppPathProvider _pathProvider;
    private readonly ILogger<BackupRestoreService> _logger;

    public BackupRestoreService(
        IBackupRepository backupRepository,
        ISettingsRepository settingsRepository,
        IAuditRepository auditRepository,
        IPowerPlanService powerPlanService,
        IAppPathProvider pathProvider,
        ILogger<BackupRestoreService> logger)
    {
        _backupRepository = backupRepository;
        _settingsRepository = settingsRepository;
        _auditRepository = auditRepository;
        _powerPlanService = powerPlanService;
        _pathProvider = pathProvider;
        _logger = logger;
    }

    public async Task<RestoreBackupRecord> CreateSnapshotAsync(
        string name,
        string triggerType,
        MsiDetectionResult? msiState,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var settings = await _settingsRepository.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        var payload = new SnapshotPayload
        {
            PowerPlanGuid = _powerPlanService.GetActivePowerPlanGuid(),
            PowerPlanName = _powerPlanService.GetActivePowerPlanName(),
            MsiPid = msiState?.PrimaryPid,
            MsiPreviousPriority = msiState?.ProcessPriority ?? "Normal",
            ActiveMode = settings.ActivePerformanceMode.ToString(),
            CapturedAtUtc = DateTime.UtcNow
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        var fileName = $"apzz-snapshot-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.json";
        var filePath = Path.Combine(_pathProvider.BackupsDirectory, fileName);
        await File.WriteAllTextAsync(filePath, json, cancellationToken).ConfigureAwait(false);

        var record = new RestoreBackupRecord
        {
            Name = name,
            TriggerType = triggerType,
            SnapshotJson = json,
            FilePath = filePath,
            CreatedAtUtc = payload.CapturedAtUtc,
            IsRestored = false
        };

        var id = await _backupRepository.InsertBackupAsync(record, cancellationToken).ConfigureAwait(false);
        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "Backup",
            Actor = actor,
            Action = "SnapshotCreated",
            Severity = "Info",
            Details = $"Created {triggerType} snapshot '{name}' (PowerPlan: {payload.PowerPlanName})."
        }, cancellationToken).ConfigureAwait(false);

        return record with { Id = id };
    }

    public async Task<(bool Success, string Message)> RestoreSnapshotAsync(
        long backupId,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var backups = await _backupRepository.GetBackupsAsync(100, cancellationToken).ConfigureAwait(false);
        var target = backups.FirstOrDefault(b => b.Id == backupId);
        if (target is null)
        {
            return (false, "Snapshot record not found.");
        }

        return await RestoreRecordAsync(target, actor, cancellationToken).ConfigureAwait(false);
    }

    public async Task<(bool Success, string Message)> RestoreLatestAsync(
        string actor,
        CancellationToken cancellationToken = default)
    {
        var latest = await _backupRepository.GetLatestUnrestoredBackupAsync(cancellationToken).ConfigureAwait(false);
        if (latest is null)
        {
            return (false, "No unrestored snapshot available.");
        }

        return await RestoreRecordAsync(latest, actor, cancellationToken).ConfigureAwait(false);
    }

    public async Task<(bool IsValid, string Message)> ValidateBackupAsync(long backupId, CancellationToken cancellationToken = default)
    {
        var backups = await _backupRepository.GetBackupsAsync(100, cancellationToken).ConfigureAwait(false);
        var target = backups.FirstOrDefault(b => b.Id == backupId);
        if (target is null)
        {
            return (false, "Backup record not found in local backup history.");
        }

        try
        {
            var payload = JsonSerializer.Deserialize<SnapshotPayload>(target.SnapshotJson);
            if (payload is null || string.IsNullOrWhiteSpace(payload.PowerPlanGuid))
            {
                return (false, "Backup snapshot JSON is missing required PowerPlanGuid.");
            }

            bool fileOk = string.IsNullOrWhiteSpace(target.FilePath) || File.Exists(target.FilePath);
            return fileOk
                ? (true, $"Backup #{target.Id} '{target.Name}' is valid (PowerPlan: {payload.PowerPlanName}, file verified).")
                : (true, $"Backup #{target.Id} metadata record is valid (JSON file missing on disk, snapshot metadata intact).");
        }
        catch (Exception ex)
        {
            return (false, $"Backup #{target.Id} validation failed: {ex.Message}");
        }
    }

    public async Task<RestoreBackupRecord?> GetPendingRecoverySnapshotAsync(CancellationToken cancellationToken = default)
    {
        var latest = await _backupRepository.GetLatestUnrestoredBackupAsync(cancellationToken).ConfigureAwait(false);
        if (latest is not null && latest.TriggerType.Equals("PreBoost", StringComparison.OrdinalIgnoreCase))
        {
            return latest;
        }
        return null;
    }

    private async Task<(bool Success, string Message)> RestoreRecordAsync(
        RestoreBackupRecord target,
        string actor,
        CancellationToken cancellationToken)
    {
        var actions = new List<string>();
        SnapshotPayload? payload = null;
        try
        {
            payload = JsonSerializer.Deserialize<SnapshotPayload>(target.SnapshotJson);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to deserialize snapshot {Id}", target.Id);
        }

        if (payload is not null)
        {
            if (!string.IsNullOrWhiteSpace(payload.PowerPlanGuid))
            {
                var (ok, msg) = await _powerPlanService.SetPowerPlanAsync(payload.PowerPlanGuid, cancellationToken).ConfigureAwait(false);
                actions.Add(ok ? $"Restored power plan ({payload.PowerPlanName})" : $"Power plan restore note: {msg}");
            }

            if (payload.MsiPid.HasValue)
            {
                try
                {
                    using var proc = Process.GetProcessById(payload.MsiPid.Value);
                    if (Enum.TryParse<ProcessPriorityClass>(payload.MsiPreviousPriority, out var prio))
                    {
                        proc.PriorityClass = prio;
                        actions.Add($"Restored PID {payload.MsiPid.Value} priority to {prio}");
                    }
                    else
                    {
                        proc.PriorityClass = ProcessPriorityClass.Normal;
                        actions.Add($"Restored PID {payload.MsiPid.Value} priority to Normal");
                    }
                }
                catch
                {
                    actions.Add($"Target PID {payload.MsiPid.Value} no longer running");
                }
            }
        }

        var now = DateTime.UtcNow;
        await _backupRepository.MarkRestoredAsync(target.Id, now, cancellationToken).ConfigureAwait(false);
        var summary = actions.Count > 0 ? string.Join("; ", actions) : "Snapshot marked restored.";

        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "Backup",
            Actor = actor,
            Action = "SnapshotRestored",
            Severity = "Info",
            Details = $"Restored '{target.Name}': {summary}"
        }, cancellationToken).ConfigureAwait(false);

        return (true, summary);
    }

    private sealed class SnapshotPayload
    {
        public string PowerPlanGuid { get; set; } = string.Empty;
        public string PowerPlanName { get; set; } = string.Empty;
        public int? MsiPid { get; set; }
        public string MsiPreviousPriority { get; set; } = "Normal";
        public string ActiveMode { get; set; } = "Balanced";
        public DateTime CapturedAtUtc { get; set; }
    }
}
