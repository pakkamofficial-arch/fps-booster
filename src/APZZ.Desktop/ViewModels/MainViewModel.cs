using System.Diagnostics;
using System.Windows;
using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using APZZ.Core.Mvvm;
using Microsoft.Extensions.Logging;

namespace APZZ.Desktop.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly IDatabaseInitializer _databaseInitializer;
    private readonly ILicenseService _licenseService;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IHardwareTelemetryService _telemetryService;
    private readonly IFpsTelemetryProvider _fpsTelemetryProvider;
    private readonly IMsiDetectionService _msiDetectionService;
    private readonly IOptimizationService _optimizationService;
    private readonly IBackupRestoreService _backupRestoreService;
    private readonly IAuditRepository _auditRepository;
    private readonly IAppSessionService _sessionService;
    private readonly INavigationService _navigationService;
    private readonly ILogger<MainViewModel> _logger;

    private readonly Dictionary<AppPage, ViewModelBase> _pages;
    private ViewModelBase _currentViewModel;
    private AppPage _currentPage;
    private string _headerMsiBadge = "MSI: Checking...";
    private string _headerLicenseBadge = "License: Checking...";
    private bool _isMsiBadgeRunning;
    private bool _isEmergencyStopping;
    private bool _lastObservedMsiRunning;
    private int? _lastObservedMsiPid;
    private bool _wasGodModeActive;
    private bool _isShuttingDown;
    private int _disposed;
    private CancellationTokenSource? _pollingCts;
    private readonly ISoundNotificationService? _soundService;

    public MainViewModel(
        IDatabaseInitializer databaseInitializer,
        ILicenseService licenseService,
        ISettingsRepository settingsRepository,
        IHardwareTelemetryService telemetryService,
        IFpsTelemetryProvider fpsTelemetryProvider,
        IMsiDetectionService msiDetectionService,
        IOptimizationService optimizationService,
        IBackupRestoreService backupRestoreService,
        IAuditRepository auditRepository,
        IAppSessionService sessionService,
        INavigationService navigationService,
        ILogger<MainViewModel> logger,
        LicenseActivationViewModel licenseVm,
        HomeDashboardViewModel homeVm,
        OptimizationCenterViewModel optimizationVm,
        PerformanceMonitorViewModel monitorVm,
        MsiIntegrationViewModel msiVm,
        SafetyCenterViewModel safetyVm,
        SettingsViewModel settingsVm,
        ISoundNotificationService? soundService = null)
    {
        _databaseInitializer = databaseInitializer;
        _licenseService = licenseService;
        _settingsRepository = settingsRepository;
        _telemetryService = telemetryService;
        _fpsTelemetryProvider = fpsTelemetryProvider;
        _msiDetectionService = msiDetectionService;
        _optimizationService = optimizationService;
        _backupRestoreService = backupRestoreService;
        _auditRepository = auditRepository;
        _sessionService = sessionService;
        _navigationService = navigationService;
        _logger = logger;
        _soundService = soundService;

        HomeVm = homeVm;
        MonitorVm = monitorVm;
        MsiVm = msiVm;

        _pages = new Dictionary<AppPage, ViewModelBase>
        {
            [AppPage.LicenseActivation] = licenseVm,
            [AppPage.HomeDashboard] = homeVm,
            [AppPage.OptimizationCenter] = optimizationVm,
            [AppPage.PerformanceMonitor] = monitorVm,
            [AppPage.MsiIntegration] = msiVm,
            [AppPage.SafetyCenter] = safetyVm,
            [AppPage.Settings] = settingsVm
        };

        _currentPage = AppPage.LicenseActivation;
        _currentViewModel = licenseVm;

        NavigateCommand = new RelayCommand<AppPage>(NavigateToPage);
        EmergencyStopCommand = new AsyncRelayCommand(ExecuteEmergencyStopAsync, () => !_isEmergencyStopping, ex =>
        {
            _logger.LogError(ex, "Emergency stop command error.");
        });

        _navigationService.CurrentPageChanged += OnNavigationPageChanged;
        _sessionService.SessionChanged += OnSessionChanged;
        _optimizationService.OptimizationStateChanged += OnOptimizationStateChanged;
    }

    public bool IsGodModeActive => _optimizationService.IsGodModeActive;

    public HomeDashboardViewModel HomeVm { get; }
    public PerformanceMonitorViewModel MonitorVm { get; }
    public MsiIntegrationViewModel MsiVm { get; }

    public ViewModelBase CurrentViewModel
    {
        get => _currentViewModel;
        private set => SetProperty(ref _currentViewModel, value);
    }

    public AppPage CurrentPage
    {
        get => _currentPage;
        private set => SetProperty(ref _currentPage, value);
    }

    public bool IsOperationalUnlocked => _sessionService.IsLicenseValid;

    public string HeaderMsiBadge { get => _headerMsiBadge; private set => SetProperty(ref _headerMsiBadge, value); }
    public string HeaderLicenseBadge { get => _headerLicenseBadge; private set => SetProperty(ref _headerLicenseBadge, value); }
    public bool IsMsiBadgeRunning { get => _isMsiBadgeRunning; private set => SetProperty(ref _isMsiBadgeRunning, value); }

    public RelayCommand<AppPage> NavigateCommand { get; }
    public AsyncRelayCommand EmergencyStopCommand { get; }

    public async Task InitializeAsync()
    {
        try
        {
            await _databaseInitializer.InitializeAsync();
            var startupSettings = await _settingsRepository.GetSettingsAsync();
            APZZ.Desktop.Theme.ThemeManager.ApplyTheme(startupSettings.ThemePreference);
            var validation = await _licenseService.ValidateCurrentLicenseAsync();
            _sessionService.SetLicense(validation.Record);

            var pendingRecovery = await _backupRestoreService.GetPendingRecoverySnapshotAsync();
            if (pendingRecovery is not null)
            {
                HomeVm.PendingRecoveryBackup = pendingRecovery;
                await _auditRepository.InsertAsync(new AuditLogEntry
                {
                    Category = "Recovery",
                    Actor = "System",
                    Action = "UncleanShutdownBackupDetected",
                    Severity = "Warning",
                    Details = $"Found unrestored pre-boost snapshot #{pendingRecovery.Id} ('{pendingRecovery.Name}') on startup."
                });
            }

            UpdateSessionBadges();

            if (!_sessionService.IsLicenseValid)
            {
                _navigationService.NavigateTo(AppPage.LicenseActivation);
                await ActivateViewModelAsync(AppPage.LicenseActivation);
            }
            else
            {
                _navigationService.NavigateTo(AppPage.HomeDashboard);
                await ActivateViewModelAsync(AppPage.HomeDashboard);
            }

            StartTelemetryLoop();
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "Fatal error during application initialization.");
            MessageBox.Show($"APZZ ULTIMATE failed to initialize:\n{ex.Message}", "Startup Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task ExecuteEmergencyStopAsync()
    {
        _isEmergencyStopping = true;
        EmergencyStopCommand.RaiseCanExecuteChanged();
        try
        {
            var actor = Environment.UserName;
            var record = await _optimizationService.EmergencyStopAsync(actor);
            await HomeVm.NotifyEmergencyStopAsync(record);
            if (_pages.TryGetValue(CurrentPage, out var current))
            {
                await current.OnNavigatedToAsync();
            }
        }
        finally
        {
            _isEmergencyStopping = false;
            EmergencyStopCommand.RaiseCanExecuteChanged();
        }
    }

    private void NavigateToPage(AppPage page)
    {
        if (page != AppPage.LicenseActivation && !IsOperationalUnlocked)
        {
            _navigationService.NavigateTo(AppPage.LicenseActivation);
            return;
        }

        _navigationService.NavigateTo(page);
    }

    private async void OnNavigationPageChanged(object? sender, AppPage page)
    {
        await ActivateViewModelAsync(page);
    }

    private async Task ActivateViewModelAsync(AppPage page)
    {
        if (_pages.TryGetValue(page, out var vm))
        {
            CurrentPage = page;
            CurrentViewModel = vm;
            try
            {
                await vm.OnNavigatedToAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error activating page {Page}", page);
            }
        }
    }

    private void OnSessionChanged(object? sender, EventArgs e) => UpdateSessionBadges();

    private void OnOptimizationStateChanged(object? sender, EventArgs e)
    {
        bool nowGod = _optimizationService.IsGodModeActive;
        bool wasGod = _wasGodModeActive;
        _wasGodModeActive = nowGod;

        void Notify()
        {
            OnPropertyChanged(nameof(IsGodModeActive));
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(Notify);
        }
        else
        {
            Notify();
        }

        if (_isShuttingDown || _soundService is null) return;

        if (!wasGod && nowGod)
        {
            _ = PlayEdgeSoundAsync(activated: true);
        }
        else if (wasGod && !nowGod)
        {
            _ = PlayEdgeSoundAsync(activated: false);
        }
    }

    private async Task PlayEdgeSoundAsync(bool activated)
    {
        try
        {
            var settings = await _settingsRepository.GetSettingsAsync().ConfigureAwait(false);
            if (!settings.SoundEffectsEnabled) return;

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.HasShutdownStarted)
            {
                await dispatcher.InvokeAsync(() =>
                {
                    if (activated) _soundService?.PlayGodModeActivated(true);
                    else _soundService?.PlayGodModeDeactivated(true);
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Skipped sound playback notification.");
        }
    }

    private void UpdateSessionBadges()
    {
        OnPropertyChanged(nameof(IsOperationalUnlocked));

        HeaderLicenseBadge = _sessionService.CurrentLicense.Status switch
        {
            LicenseStatus.Activated => $"Licensed: {_sessionService.CurrentLicense.SubscriptionType}",
            LicenseStatus.Expired => "License: Expired",
            LicenseStatus.Revoked => "License: Revoked",
            LicenseStatus.Suspended => "License: Suspended",
            LicenseStatus.ClockRollbackDetected => "Clock Rollback Detected",
            LicenseStatus.DeviceMismatch => "License: Device Mismatch",
            _ => "Activation Required"
        };
    }

    private void StartTelemetryLoop()
    {
        _pollingCts?.Cancel();
        _pollingCts = new CancellationTokenSource();
        var token = _pollingCts.Token;

        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                int delayMs = 1500;
                try
                {
                    var settings = await _settingsRepository.GetSettingsAsync(token).ConfigureAwait(false);
                    delayMs = Math.Clamp(settings.PollingIntervalMs, 800, 10000);
                    if (_optimizationService.IsBoostActive && _optimizationService.ActiveMode == PerformanceMode.SmoothGaming)
                    {
                        delayMs = Math.Max(delayMs, 2500);
                    }

                    var msi = await _msiDetectionService.DetectAsync(settings.ConfiguredMsiPath, token).ConfigureAwait(false);
                    await HandleMsiLifecycleTransitionsAsync(msi, settings, token).ConfigureAwait(false);

                    var snapshot = await _telemetryService.CaptureSnapshotAsync(msi, token).ConfigureAwait(false);

                    var dispatcher = Application.Current?.Dispatcher;
                    if (dispatcher is not null && !dispatcher.HasShutdownStarted)
                    {
                        await dispatcher.InvokeAsync(() =>
                        {
                            HomeVm.ApplyLiveTelemetry(snapshot, msi);
                            MonitorVm.PushSample(snapshot, msi);
                            MsiVm.ApplyLiveMsiState(msi);
                            IsMsiBadgeRunning = msi.IsRunning;
                            HeaderMsiBadge = msi.IsRunning
                                ? $"MSI: Running (PID {msi.PrimaryPid})"
                                : "MSI: Not Running";
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Telemetry polling iteration error.");
                }

                try
                {
                    await Task.Delay(delayMs, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }, token);
    }

    private async Task HandleMsiLifecycleTransitionsAsync(MsiDetectionResult msi, AppSettingsModel settings, CancellationToken token)
    {
        if (_lastObservedMsiRunning && !msi.IsRunning)
        {
            _logger.LogInformation("MSI App Player exited (previous PID {Pid}).", _lastObservedMsiPid);
            if (_fpsTelemetryProvider.IsCapturing)
            {
                await _fpsTelemetryProvider.StopCaptureAsync().ConfigureAwait(false);
            }
        }
        else if (msi.IsRunning && msi.PrimaryPid.HasValue && _lastObservedMsiPid != msi.PrimaryPid)
        {
            if (_lastObservedMsiPid.HasValue)
            {
                _logger.LogInformation("MSI App Player PID changed from {OldPid} to {NewPid}.", _lastObservedMsiPid, msi.PrimaryPid);
            }

            bool shouldMonitorLive = _fpsTelemetryProvider.IsCapturing ||
                                     (_optimizationService.IsBoostActive &&
                                      _optimizationService.ActiveMode is PerformanceMode.LiveGaming or PerformanceMode.GodMode);

            if (shouldMonitorLive)
            {
                await _fpsTelemetryProvider.StartCaptureAsync(
                    msi.PrimaryPid.Value,
                    msi.ProcessName,
                    settings.ConfiguredPresentMonPath,
                    token).ConfigureAwait(false);
            }

            if (_optimizationService.IsBoostActive &&
                _optimizationService.ActiveMode is PerformanceMode.SmoothGaming or PerformanceMode.GodMode)
            {
                var targetPriority = _optimizationService.ActiveMode == PerformanceMode.GodMode
                    ? ProcessPriorityClass.High
                    : ProcessPriorityClass.AboveNormal;
                foreach (var pid in msi.AllPids)
                {
                    try
                    {
                        using var proc = Process.GetProcessById(pid);
                        proc.PriorityClass = targetPriority;
                    }
                    catch { }
                }
            }
        }

        _lastObservedMsiRunning = msi.IsRunning;
        _lastObservedMsiPid = msi.PrimaryPid;
    }

    public void RestoreTemporarySettingsOnShutdown()
    {
        _isShuttingDown = true;
        if (_optimizationService.IsBoostActive)
        {
            try
            {
                _optimizationService.StopAndRestoreAsync(Environment.UserName)
                    .Wait(TimeSpan.FromSeconds(4));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Shutdown restoration wait interrupted.");
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _isShuttingDown = true;
        var cts = Interlocked.Exchange(ref _pollingCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }
        try { _fpsTelemetryProvider.StopCaptureAsync().GetAwaiter().GetResult(); } catch { }
        _navigationService.CurrentPageChanged -= OnNavigationPageChanged;
        _sessionService.SessionChanged -= OnSessionChanged;
        _optimizationService.OptimizationStateChanged -= OnOptimizationStateChanged;
    }
}
