using System.Collections.ObjectModel;
using System.IO;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using APZZ.Core.Mvvm;
using Microsoft.Extensions.Logging;

namespace APZZ.Desktop.ViewModels;

public sealed class SafetyCenterViewModel : ViewModelBase
{
    private readonly ISafetyDiagnosticsService _safetyDiagnosticsService;
    private readonly IOptimizationService _optimizationService;
    private readonly IMsiDetectionService _msiDetectionService;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IBackupRepository _backupRepository;
    private readonly IBackupRestoreService _backupRestoreService;
    private readonly IAuditRepository _auditRepository;
    private readonly ILogger<SafetyCenterViewModel> _logger;

    private string _snapshotName = $"Manual Checkpoint {DateTime.Now:HH:mm}";
    private RestoreBackupRecord? _selectedBackup;

    public SafetyCenterViewModel(
        ISafetyDiagnosticsService safetyDiagnosticsService,
        IOptimizationService optimizationService,
        IMsiDetectionService msiDetectionService,
        ISettingsRepository settingsRepository,
        IBackupRepository backupRepository,
        IBackupRestoreService backupRestoreService,
        IAuditRepository auditRepository,
        ILogger<SafetyCenterViewModel> logger)
    {
        _safetyDiagnosticsService = safetyDiagnosticsService;
        _optimizationService = optimizationService;
        _msiDetectionService = msiDetectionService;
        _settingsRepository = settingsRepository;
        _backupRepository = backupRepository;
        _backupRestoreService = backupRestoreService;
        _auditRepository = auditRepository;
        _logger = logger;

        RunDiagnosticsCommand = new AsyncRelayCommand(RunDiagnosticsAsync, () => !IsBusy, HandleError);
        EmergencyStopCommand = new AsyncRelayCommand(EmergencyStopAsync, () => !IsBusy, HandleError);
        CreateSnapshotCommand = new AsyncRelayCommand(CreateSnapshotAsync, () => !IsBusy, HandleError);
        ValidateSelectedBackupCommand = new AsyncRelayCommand(ValidateSelectedBackupAsync, () => !IsBusy && SelectedBackup is not null, HandleError);
        RestoreSelectedBackupCommand = new AsyncRelayCommand(RestoreSelectedBackupAsync, () => !IsBusy && SelectedBackup is not null, HandleError);
        DeleteSelectedBackupCommand = new AsyncRelayCommand(DeleteSelectedBackupAsync, () => !IsBusy && SelectedBackup is not null, HandleError);
    }

    public override string PageTitle => "Safety Center & Recovery";
    public override string PageSubtitle => "Pre-flight safety checks, rollback checkpoints, audit trail, and emergency restore";

    public ObservableCollection<SystemSafetyCheck> SafetyChecks { get; } = new();
    public ObservableCollection<RestoreBackupRecord> Backups { get; } = new();
    public ObservableCollection<AuditLogEntry> AuditLogs { get; } = new();

    public string SnapshotName { get => _snapshotName; set => SetProperty(ref _snapshotName, value); }

    public RestoreBackupRecord? SelectedBackup
    {
        get => _selectedBackup;
        set
        {
            if (SetProperty(ref _selectedBackup, value))
            {
                ValidateSelectedBackupCommand.RaiseCanExecuteChanged();
                RestoreSelectedBackupCommand.RaiseCanExecuteChanged();
                DeleteSelectedBackupCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public AsyncRelayCommand RunDiagnosticsCommand { get; }
    public AsyncRelayCommand EmergencyStopCommand { get; }
    public AsyncRelayCommand CreateSnapshotCommand { get; }
    public AsyncRelayCommand ValidateSelectedBackupCommand { get; }
    public AsyncRelayCommand RestoreSelectedBackupCommand { get; }
    public AsyncRelayCommand DeleteSelectedBackupCommand { get; }

    public override Task OnNavigatedToAsync() => RunDiagnosticsAsync();

    private async Task RunDiagnosticsAsync()
    {
        IsBusy = true;
        try
        {
            var settings = await _settingsRepository.GetSettingsAsync();
            var msi = await _msiDetectionService.DetectAsync(settings.ConfiguredMsiPath);
            var checks = await _safetyDiagnosticsService.RunChecksAsync(msi);
            var backups = await _backupRepository.GetBackupsAsync(50);
            var logs = await _auditRepository.GetRecentAsync(40);

            SafetyChecks.Clear();
            foreach (var c in checks) SafetyChecks.Add(c);

            Backups.Clear();
            foreach (var b in backups) Backups.Add(b);
            SelectedBackup = Backups.FirstOrDefault();

            AuditLogs.Clear();
            foreach (var l in logs) AuditLogs.Add(l);

            StatusMessage = $"Completed {checks.Count} safety diagnostics • {backups.Count} backup(s) available.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task CreateSnapshotAsync()
    {
        IsBusy = true;
        try
        {
            var settings = await _settingsRepository.GetSettingsAsync();
            var msi = await _msiDetectionService.DetectAsync(settings.ConfiguredMsiPath);
            var name = string.IsNullOrWhiteSpace(SnapshotName) ? $"Manual Checkpoint {DateTime.Now:yyyy-MM-dd HH:mm}" : SnapshotName.Trim();
            var created = await _backupRestoreService.CreateSnapshotAsync(name, "Manual", msi, Environment.UserName);
            await RunDiagnosticsAsync();
            SnapshotName = $"Manual Checkpoint {DateTime.Now:HH:mm}";
            StatusMessage = $"Created rollback snapshot '{created.Name}'.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ValidateSelectedBackupAsync()
    {
        if (SelectedBackup is null) return;
        IsBusy = true;
        try
        {
            var (_, msg) = await _backupRestoreService.ValidateBackupAsync(SelectedBackup.Id);
            StatusMessage = msg;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RestoreSelectedBackupAsync()
    {
        if (SelectedBackup is null) return;
        IsBusy = true;
        try
        {
            var (_, msg) = await _backupRestoreService.RestoreSnapshotAsync(SelectedBackup.Id, Environment.UserName);
            await RunDiagnosticsAsync();
            StatusMessage = msg;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task DeleteSelectedBackupAsync()
    {
        if (SelectedBackup is null) return;
        IsBusy = true;
        try
        {
            var path = SelectedBackup.FilePath;
            await _backupRepository.DeleteBackupAsync(SelectedBackup.Id);
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                try { File.Delete(path); } catch { }
            }
            await RunDiagnosticsAsync();
            StatusMessage = "Backup checkpoint deleted.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task EmergencyStopAsync()
    {
        IsBusy = true;
        try
        {
            var result = await _optimizationService.EmergencyStopAsync(Environment.UserName);
            await RunDiagnosticsAsync();
            StatusMessage = result.Summary;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void HandleError(Exception ex)
    {
        _logger.LogError(ex, "Safety Center error.");
        StatusMessage = $"Error: {ex.Message}";
    }
}
