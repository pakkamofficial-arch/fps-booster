using System.Collections.ObjectModel;
using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using APZZ.Core.Mvvm;
using Microsoft.Extensions.Logging;

namespace APZZ.Desktop.ViewModels;

public sealed class HomeDashboardViewModel : ViewModelBase
{
    private readonly IOptimizationService _optimizationService;
    private readonly IOptimizationRepository _optimizationRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IAppSessionService _sessionService;
    private readonly INavigationService _navigationService;
    private readonly ILogger<HomeDashboardViewModel> _logger;

    private SystemTelemetrySnapshot _telemetry = new();
    private MsiDetectionResult _msi = new();
    private PerformanceMode _selectedMode = PerformanceMode.SmoothGaming;
    private OptimizationRunRecord? _lastRun;
    private StartBoostPlan? _pendingPlan;
    private PerformanceComparisonReport? _comparisonReport;
    private RestoreBackupRecord? _pendingRecoveryBackup;

    public HomeDashboardViewModel(
        IOptimizationService optimizationService,
        IOptimizationRepository optimizationRepository,
        ISettingsRepository settingsRepository,
        IBackupRestoreService backupRestoreService,
        IAppSessionService sessionService,
        INavigationService navigationService,
        ILogger<HomeDashboardViewModel> logger)
    {
        _optimizationService = optimizationService;
        _optimizationRepository = optimizationRepository;
        _settingsRepository = settingsRepository;
        _backupRestoreService = backupRestoreService;
        _sessionService = sessionService;
        _navigationService = navigationService;
        _logger = logger;

        StartBoostCommand = new AsyncRelayCommand(PrepareBoostPlanAsync, () => !IsBusy, HandleError);
        ExecuteApprovedPlanCommand = new AsyncRelayCommand(ExecuteApprovedPlanAsync, () => !IsBusy && PendingPlan is not null, HandleError);
        CancelPendingPlanCommand = new RelayCommand(() => { PendingPlan = null; StatusMessage = "Boost plan cancelled before applying changes."; });
        StopRestoreCommand = new AsyncRelayCommand(StopAndRestoreAsync, () => !IsBusy, HandleError);
        StopBoostCommand = new AsyncRelayCommand(StopBoostOnlyAsync, () => !IsBusy, HandleError);
        RestorePreviousSettingsCommand = new AsyncRelayCommand(RestorePreviousSettingsAsync, () => !IsBusy, HandleError);
        RestorePendingRecoveryCommand = new AsyncRelayCommand(RestorePendingRecoveryAsync, () => !IsBusy && PendingRecoveryBackup is not null, HandleError);
        DismissPendingRecoveryCommand = new RelayCommand(() => PendingRecoveryBackup = null);
        OpenMsiPageCommand = new RelayCommand(() => _navigationService.NavigateTo(AppPage.MsiIntegration));
        OpenMonitorPageCommand = new RelayCommand(() => _navigationService.NavigateTo(AppPage.PerformanceMonitor));

        _optimizationService.ProgressChanged += OnOptimizationProgressChanged;
        _optimizationService.OptimizationStateChanged += OnOptimizationStateChanged;
    }

    private readonly IBackupRestoreService _backupRestoreService;

    public RestoreBackupRecord? PendingRecoveryBackup
    {
        get => _pendingRecoveryBackup;
        set
        {
            if (SetProperty(ref _pendingRecoveryBackup, value))
            {
                OnPropertyChanged(nameof(HasPendingRecovery));
                OnPropertyChanged(nameof(PendingRecoverySummary));
                RestorePendingRecoveryCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasPendingRecovery => PendingRecoveryBackup is not null;
    public string PendingRecoverySummary => PendingRecoveryBackup is null
        ? string.Empty
        : $"Unrestored pre-boost snapshot '{PendingRecoveryBackup.Name}' detected from {PendingRecoveryBackup.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} (previous session ended without Stop/Restore).";

    public AsyncRelayCommand RestorePendingRecoveryCommand { get; }
    public RelayCommand DismissPendingRecoveryCommand { get; }

    public override string PageTitle => "Command Dashboard";
    public override string PageSubtitle => "Real hardware sensors, PresentMon FPS telemetry, and safe 10-step boost workflow";

    public IReadOnlyList<PerformanceMode> AvailableModes { get; } = Enum.GetValues<PerformanceMode>();
    public ObservableCollection<OptimizationRunRecord> RecentRuns { get; } = new();

    public PerformanceMode SelectedMode
    {
        get => _selectedMode;
        set
        {
            if (SetProperty(ref _selectedMode, value))
            {
                OnPropertyChanged(nameof(CurrentPerformanceModeText));
                OnPropertyChanged(nameof(SelectedModeDescription));
            }
        }
    }

    public string SelectedModeDescription => SelectedMode switch
    {
        PerformanceMode.Balanced => "Balanced Mode: Conservative optimization, keeps Windows responsive, and avoids unnecessary background workload.",
        PerformanceMode.SmoothGaming => "Smooth Gaming Mode: Safely prioritizes MSI App Player, applies supported power improvements, and trims background load.",
        PerformanceMode.LiveGaming => "Live Gaming Mode: Activates live FPS/frame-time tracking & gaming optimization while protecting OBS, Discord, audio, and network activity.",
        PerformanceMode.GodMode => "GOD MODE: Strongest safe supported optimization — detects emulator & child processes, applies High priority & best available power plan, detects bottlenecks & thermals, and tracks live FPS.",
        _ => string.Empty
    };

    public bool IsGodModeActive => _optimizationService.IsGodModeActive;
    public string GodModeStatusText => IsGodModeActive ? "APZZ GOD MODE ACTIVATED" : (_optimizationService.IsBoostActive ? $"{_optimizationService.ActiveMode} Active" : "Standby");
    public string GodModeBannerSubtitle => IsGodModeActive
        ? $"MAXIMUM SAFE OPTIMIZATION ACTIVE — GAME PERFORMANCE BOOST ACTIVE ({ComparisonReport?.ChangesApplied.Count ?? 0} action(s) applied)"
        : string.Empty;

    public string DashboardLicenseStatusText => _sessionService.CurrentLicense.Status == APZZ.Core.Enums.LicenseStatus.Activated
        ? $"Active ({_sessionService.CurrentLicense.LicenseKey})"
        : _sessionService.CurrentLicense.Status.ToString();
    public string DashboardLicenseExpiryText => _sessionService.CurrentLicense.ExpiresAtUtc is { } exp
        ? $"Expires {exp.ToLocalTime():yyyy-MM-dd HH:mm}"
        : (_sessionService.CurrentLicense.Status == APZZ.Core.Enums.LicenseStatus.Activated ? "Lifetime" : "—");
    public string DashboardDeviceStatusText => string.IsNullOrWhiteSpace(_sessionService.CurrentLicense.MachineFingerprint)
        ? "Unbound"
        : $"Bound ({_sessionService.CurrentLicense.MachineFingerprint[..Math.Min(12, _sessionService.CurrentLicense.MachineFingerprint.Length)]}…)";

    public StartBoostPlan? PendingPlan
    {
        get => _pendingPlan;
        private set
        {
            if (SetProperty(ref _pendingPlan, value))
            {
                OnPropertyChanged(nameof(HasPendingPlan));
                ExecuteApprovedPlanCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasPendingPlan => PendingPlan is not null;

    public PerformanceComparisonReport? ComparisonReport
    {
        get => _comparisonReport;
        private set
        {
            if (SetProperty(ref _comparisonReport, value))
            {
                OnPropertyChanged(nameof(HasComparisonReport));
                OnPropertyChanged(nameof(HasActionsFailed));
                OnPropertyChanged(nameof(GodModeBannerSubtitle));
                OnPropertyChanged(nameof(BeforeCpuText));
                OnPropertyChanged(nameof(AfterCpuText));
                OnPropertyChanged(nameof(BeforeRamText));
                OnPropertyChanged(nameof(AfterRamText));
                OnPropertyChanged(nameof(BeforeGpuText));
                OnPropertyChanged(nameof(AfterGpuText));
                OnPropertyChanged(nameof(BeforeTempText));
                OnPropertyChanged(nameof(AfterTempText));
                OnPropertyChanged(nameof(BeforeFpsText));
                OnPropertyChanged(nameof(AfterFpsText));
                OnPropertyChanged(nameof(BeforeFrameTimeText));
                OnPropertyChanged(nameof(AfterFrameTimeText));
            }
        }
    }

    public bool HasComparisonReport => ComparisonReport is not null;
    public bool HasActionsFailed => ComparisonReport is { ActionsFailed.Count: > 0 };

    // Live Metrics (Actual value, Unit, Timestamp, Availability)
    public double CpuUsagePercent => _telemetry.CpuUsagePercent;
    public string CpuUsageText => _telemetry.CpuUsageMetric.FormattedValue;
    public string CpuSubText => $"{_telemetry.CpuClockMetric.FormattedValue} • {_telemetry.CpuName}";

    public double RamUsagePercent => _telemetry.RamUsagePercent;
    public string RamUsageText => _telemetry.RamUsageMetric.FormattedValue;
    public string RamSubText => $"{_telemetry.UsedMemoryMb / 1024.0:0.0} / {_telemetry.TotalMemoryMb / 1024.0:0.0} GB used";

    public double GpuUsagePercent => _telemetry.GpuUsagePercent ?? 0;
    public bool HasGpuUsage => _telemetry.GpuUsagePercent.HasValue;
    public string GpuUsageText => _telemetry.GpuUsageMetric.FormattedValue;
    public string GpuSubText => $"{_telemetry.GpuMemoryMetric.FormattedValue} VRAM • {_telemetry.GpuName}";

    public string AvailableMemoryText => _telemetry.AvailableMemoryMetric.FormattedValue;
    public string CpuTempText => _telemetry.CpuTemperatureMetric.FormattedValue;
    public string CpuTempSubText => $"{_telemetry.CpuTemperatureMetric.Availability} • {_telemetry.CpuTemperatureMetric.Note}";
    public string GpuTempText => _telemetry.GpuTemperatureMetric.FormattedValue;
    public string GpuTempSubText => $"{_telemetry.GpuTemperatureMetric.Availability} • {_telemetry.GpuTemperatureMetric.Note}";

    public string DiskAndNetText => $"{_telemetry.DiskUsageMetric.FormattedValue} Disk • {_telemetry.NetworkActivityMetric.FormattedValue} Net";
    public string UptimeText => _telemetry.UptimeMetric.Note;

    public string MsiStatusText => _msi.IsRunning ? "Running" : "Not Running";
    public string MsiHealthText => _msi.HealthStatus.ToString();
    public string MsiExecutableText => _msi.ExecutablePath;
    public string CurrentProcessIdText => _msi.PrimaryPid.HasValue ? _msi.PrimaryPid.Value.ToString() : "—";

    public string FreeFireStatusText => _msi.FreeFireStatus switch
    {
        FreeFireDetectionStatus.Detected => "Detected",
        FreeFireDetectionStatus.Checking => "Checking",
        _ => "Not Detected"
    };
    public string FreeFireEvidenceText => _msi.FreeFireEvidence;

    public string CurrentPerformanceModeText => _optimizationService.IsBoostActive
        ? $"{_optimizationService.ActiveMode} (ACTIVE)"
        : SelectedMode.ToString();

    public string ActualFpsText => _telemetry.FpsTelemetry.CurrentFps.HasValue
        ? $"{_telemetry.FpsTelemetry.CurrentFps.Value:0.0} FPS"
        : "Monitoring Unavailable";
    public string FpsSubText => _telemetry.FpsTelemetry.CurrentFrameTimeMs.HasValue
        ? $"Avg {_telemetry.FpsTelemetry.AverageFps:0.0} FPS • {_telemetry.FpsTelemetry.CurrentFrameTimeMs:0.0} ms"
        : _telemetry.FpsTelemetry.DiagnosticReason;

    public string LastOptimizationStatusText => _lastRun is null
        ? "Idle (No runs recorded)"
        : $"{_lastRun.ActionType} • {_lastRun.Status}";
    public string LastOptimizationDetailText => _lastRun?.Summary ?? "Click START BOOST to run the 10-step compatibility & safe optimization check.";
    public string LastOptimizationTimestampText => _lastRun?.CompletedAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—";
    public string TelemetryTimestampText => $"Last sensor update: {_telemetry.CapturedAtUtc.ToLocalTime():HH:mm:ss}";

    // Comparison Strings
    public string BeforeCpuText => ComparisonReport is null ? "—" : $"{ComparisonReport.Before.CpuUsagePercent:0.0}%";
    public string AfterCpuText => ComparisonReport is null ? "—" : $"{ComparisonReport.After.CpuUsagePercent:0.0}%";
    public string BeforeRamText => ComparisonReport is null ? "—" : $"{ComparisonReport.Before.RamUsagePercent:0.0}%";
    public string AfterRamText => ComparisonReport is null ? "—" : $"{ComparisonReport.After.RamUsagePercent:0.0}%";
    public string BeforeGpuText => ComparisonReport is null ? "—" : ComparisonReport.Before.GpuUsageMetric.FormattedValue;
    public string AfterGpuText => ComparisonReport is null ? "—" : ComparisonReport.After.GpuUsageMetric.FormattedValue;
    public string BeforeTempText => ComparisonReport is null ? "—" : $"CPU {ComparisonReport.Before.CpuTemperatureMetric.FormattedValue} / GPU {ComparisonReport.Before.GpuTemperatureMetric.FormattedValue}";
    public string AfterTempText => ComparisonReport is null ? "—" : $"CPU {ComparisonReport.After.CpuTemperatureMetric.FormattedValue} / GPU {ComparisonReport.After.GpuTemperatureMetric.FormattedValue}";
    public string BeforeFpsText => ComparisonReport?.Before.ActualFps.HasValue == true ? $"{ComparisonReport.Before.ActualFps:0.0} FPS" : "N/A";
    public string AfterFpsText => ComparisonReport?.After.ActualFps.HasValue == true ? $"{ComparisonReport.After.ActualFps:0.0} FPS" : "N/A";
    public string BeforeFrameTimeText => ComparisonReport?.Before.FpsTelemetry.AverageFps is > 0
        ? $"{1000.0 / ComparisonReport.Before.FpsTelemetry.AverageFps.Value:0.0} ms"
        : (ComparisonReport?.Before.FpsTelemetry.CurrentFrameTimeMs.HasValue == true ? $"{ComparisonReport.Before.FpsTelemetry.CurrentFrameTimeMs:0.0} ms" : "N/A");
    public string AfterFrameTimeText => ComparisonReport?.After.FpsTelemetry.AverageFps is > 0
        ? $"{1000.0 / ComparisonReport.After.FpsTelemetry.AverageFps.Value:0.0} ms"
        : (ComparisonReport?.After.FpsTelemetry.CurrentFrameTimeMs.HasValue == true ? $"{ComparisonReport.After.FpsTelemetry.CurrentFrameTimeMs:0.0} ms" : "N/A");

    public int OptimizationProgressPercent => _optimizationService.OptimizationProgressPercent;
    public string OptimizationProgressMessage => _optimizationService.OptimizationProgressMessage;
    public bool HasProgressActivity => _optimizationService.OptimizationProgressPercent > 0 &&
                                       !string.Equals(_optimizationService.OptimizationProgressMessage, "Idle", StringComparison.OrdinalIgnoreCase);

    public AsyncRelayCommand StartBoostCommand { get; }
    public AsyncRelayCommand ExecuteApprovedPlanCommand { get; }
    public RelayCommand CancelPendingPlanCommand { get; }
    public AsyncRelayCommand StopRestoreCommand { get; }
    public AsyncRelayCommand StopBoostCommand { get; }
    public AsyncRelayCommand RestorePreviousSettingsCommand { get; }
    public RelayCommand OpenMsiPageCommand { get; }
    public RelayCommand OpenMonitorPageCommand { get; }

    public override async Task OnNavigatedToAsync()
    {
        var settings = await _settingsRepository.GetSettingsAsync();
        SelectedMode = settings.ActivePerformanceMode;
        ComparisonReport = _optimizationService.LastComparisonReport;
        OnPropertyChanged(nameof(IsGodModeActive));
        OnPropertyChanged(nameof(GodModeStatusText));
        OnPropertyChanged(nameof(GodModeBannerSubtitle));
        OnPropertyChanged(nameof(DashboardLicenseStatusText));
        OnPropertyChanged(nameof(DashboardLicenseExpiryText));
        OnPropertyChanged(nameof(DashboardDeviceStatusText));
        await ReloadHistoryAsync();
    }

    public void ApplyLiveTelemetry(SystemTelemetrySnapshot snapshot, MsiDetectionResult msiState)
    {
        _telemetry = snapshot;
        _msi = msiState;

        OnPropertyChanged(nameof(CpuUsagePercent));
        OnPropertyChanged(nameof(CpuUsageText));
        OnPropertyChanged(nameof(CpuSubText));
        OnPropertyChanged(nameof(RamUsagePercent));
        OnPropertyChanged(nameof(RamUsageText));
        OnPropertyChanged(nameof(RamSubText));
        OnPropertyChanged(nameof(GpuUsagePercent));
        OnPropertyChanged(nameof(HasGpuUsage));
        OnPropertyChanged(nameof(GpuUsageText));
        OnPropertyChanged(nameof(GpuSubText));
        OnPropertyChanged(nameof(AvailableMemoryText));
        OnPropertyChanged(nameof(CpuTempText));
        OnPropertyChanged(nameof(CpuTempSubText));
        OnPropertyChanged(nameof(GpuTempText));
        OnPropertyChanged(nameof(GpuTempSubText));
        OnPropertyChanged(nameof(DiskAndNetText));
        OnPropertyChanged(nameof(UptimeText));
        OnPropertyChanged(nameof(MsiStatusText));
        OnPropertyChanged(nameof(MsiHealthText));
        OnPropertyChanged(nameof(MsiExecutableText));
        OnPropertyChanged(nameof(CurrentProcessIdText));
        OnPropertyChanged(nameof(FreeFireStatusText));
        OnPropertyChanged(nameof(FreeFireEvidenceText));
        OnPropertyChanged(nameof(CurrentPerformanceModeText));
        OnPropertyChanged(nameof(ActualFpsText));
        OnPropertyChanged(nameof(FpsSubText));
        OnPropertyChanged(nameof(TelemetryTimestampText));
    }

    public async Task NotifyEmergencyStopAsync(OptimizationRunRecord record)
    {
        PendingPlan = null;
        _lastRun = record;
        await ReloadHistoryAsync();
        OnPropertyChanged(nameof(CurrentPerformanceModeText));
        StatusMessage = record.Summary;
    }

    private async Task PrepareBoostPlanAsync()
    {
        IsBusy = true;
        try
        {
            var actor = _sessionService.CurrentUser?.Username ?? Environment.UserName;
            PendingPlan = await _optimizationService.PrepareBoostPlanAsync(SelectedMode, actor);
            StatusMessage = $"Prepared {SelectedMode} boost plan (Backup #{PendingPlan.BackupSnapshot?.Id} created). Review and approve actions below.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ExecuteApprovedPlanAsync()
    {
        if (PendingPlan is null) return;
        IsBusy = true;
        try
        {
            var actor = _sessionService.CurrentUser?.Username ?? Environment.UserName;
            var report = await _optimizationService.ExecuteApprovedBoostAsync(PendingPlan, actor);
            PendingPlan = null;
            ComparisonReport = report;
            _lastRun = report.RunRecord;
            await ReloadHistoryAsync();
            OnPropertyChanged(nameof(CurrentPerformanceModeText));
            StatusMessage = report.HonestSummary;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task StopAndRestoreAsync()
    {
        IsBusy = true;
        try
        {
            var actor = _sessionService.CurrentUser?.Username ?? Environment.UserName;
            var record = await _optimizationService.EmergencyStopAsync(actor);
            PendingRecoveryBackup = null;
            await NotifyEmergencyStopAsync(record);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task StopBoostOnlyAsync()
    {
        IsBusy = true;
        try
        {
            var actor = _sessionService.CurrentUser?.Username ?? Environment.UserName;
            var record = await _optimizationService.StopAndRestoreAsync(actor);
            PendingRecoveryBackup = null;
            PendingPlan = null;
            _lastRun = record;
            await ReloadHistoryAsync();
            OnPropertyChanged(nameof(CurrentPerformanceModeText));
            StatusMessage = record.Summary;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RestorePreviousSettingsAsync()
    {
        IsBusy = true;
        try
        {
            var actor = _sessionService.CurrentUser?.Username ?? Environment.UserName;
            var (ok, msg) = await _backupRestoreService.RestoreLatestAsync(actor);
            PendingRecoveryBackup = null;
            await ReloadHistoryAsync();
            OnPropertyChanged(nameof(CurrentPerformanceModeText));
            StatusMessage = ok ? $"Previous settings restored: {msg}" : msg;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OnOptimizationStateChanged(object? sender, EventArgs e)
    {
        void Notify()
        {
            OnPropertyChanged(nameof(IsGodModeActive));
            OnPropertyChanged(nameof(GodModeStatusText));
            OnPropertyChanged(nameof(GodModeBannerSubtitle));
            OnPropertyChanged(nameof(CurrentPerformanceModeText));
            OnPropertyChanged(nameof(DashboardLicenseStatusText));
            OnPropertyChanged(nameof(DashboardLicenseExpiryText));
            OnPropertyChanged(nameof(DashboardDeviceStatusText));
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(Notify);
        }
        else
        {
            Notify();
        }
    }

    private void OnOptimizationProgressChanged(object? sender, EventArgs e)
    {
        void Notify()
        {
            OnPropertyChanged(nameof(OptimizationProgressPercent));
            OnPropertyChanged(nameof(OptimizationProgressMessage));
            OnPropertyChanged(nameof(HasProgressActivity));
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(Notify);
        }
        else
        {
            Notify();
        }
    }

    private async Task RestorePendingRecoveryAsync()
    {
        if (PendingRecoveryBackup is null) return;
        IsBusy = true;
        try
        {
            var actor = _sessionService.CurrentUser?.Username ?? Environment.UserName;
            var (ok, msg) = await _backupRestoreService.RestoreSnapshotAsync(PendingRecoveryBackup.Id, actor);
            PendingRecoveryBackup = null;
            await ReloadHistoryAsync();
            StatusMessage = ok ? $"Recovered previous baseline: {msg}" : msg;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ReloadHistoryAsync()
    {
        var runs = await _optimizationRepository.GetRecentRunsAsync(8);
        RecentRuns.Clear();
        foreach (var run in runs) RecentRuns.Add(run);
        _lastRun = runs.FirstOrDefault();
        OnPropertyChanged(nameof(LastOptimizationStatusText));
        OnPropertyChanged(nameof(LastOptimizationDetailText));
        OnPropertyChanged(nameof(LastOptimizationTimestampText));
    }

    private void HandleError(Exception ex)
    {
        _logger.LogError(ex, "Dashboard optimization error.");
        StatusMessage = $"Error: {ex.Message}";
    }
}
