using System.Collections.ObjectModel;
using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using APZZ.Core.Mvvm;
using Microsoft.Extensions.Logging;

namespace APZZ.Desktop.ViewModels;

public sealed class OptimizationCenterViewModel : ViewModelBase
{
    private readonly ISettingsRepository _settingsRepository;
    private readonly IOptimizationRepository _optimizationRepository;
    private readonly IOptimizationService _optimizationService;
    private readonly IAppSessionService _sessionService;
    private readonly IBackupRestoreService? _backupRestoreService;
    private readonly ILogger<OptimizationCenterViewModel> _logger;

    private PerformanceMode _selectedMode = PerformanceMode.SmoothGaming;
    private bool _prioritizeMsiProcess = true;
    private bool _setHighPerformancePowerPlan = true;
    private bool _trimBackgroundWorkingSets;
    private bool _disableBackgroundThrottling = true;
    private bool _optimizeNetworkLatency;
    private string _powerPlanPreference = "HighPerformance";

    public OptimizationCenterViewModel(
        ISettingsRepository settingsRepository,
        IOptimizationRepository optimizationRepository,
        IOptimizationService optimizationService,
        IAppSessionService sessionService,
        ILogger<OptimizationCenterViewModel> logger,
        IBackupRestoreService? backupRestoreService = null)
    {
        _settingsRepository = settingsRepository;
        _optimizationRepository = optimizationRepository;
        _optimizationService = optimizationService;
        _sessionService = sessionService;
        _backupRestoreService = backupRestoreService;
        _logger = logger;

        SaveProfileCommand = new AsyncRelayCommand(SaveProfileAsync, () => !IsBusy, HandleError);
        ApplyBoostNowCommand = new AsyncRelayCommand(ApplyBoostNowAsync, () => !IsBusy, HandleError);
        StopBoostCommand = new AsyncRelayCommand(StopBoostAsync, () => !IsBusy, HandleError);
        RestorePreviousSettingsCommand = new AsyncRelayCommand(RestorePreviousSettingsAsync, () => !IsBusy, HandleError);
        ResetSafeDefaultsCommand = new AsyncRelayCommand(ResetDefaultsAsync, () => !IsBusy, HandleError);

        _optimizationService.ProgressChanged += OnOptimizationProgressChanged;
    }

    public override string PageTitle => "Optimization Center";
    public override string PageSubtitle => "Configure reversible performance profiles and inspect optimization run history";

    public IReadOnlyList<PerformanceMode> Modes { get; } = Enum.GetValues<PerformanceMode>();
    public IReadOnlyList<string> PowerPlanOptions { get; } = new[] { "Balanced", "HighPerformance", "UltimatePerformance" };
    public ObservableCollection<OptimizationRunRecord> History { get; } = new();

    public PerformanceMode SelectedMode
    {
        get => _selectedMode;
        set
        {
            if (SetProperty(ref _selectedMode, value))
            {
                _ = LoadProfileAsync(value);
            }
        }
    }

    public bool PrioritizeMsiProcess
    {
        get => _prioritizeMsiProcess;
        set => SetProperty(ref _prioritizeMsiProcess, value);
    }

    public bool SetHighPerformancePowerPlan
    {
        get => _setHighPerformancePowerPlan;
        set => SetProperty(ref _setHighPerformancePowerPlan, value);
    }

    public bool TrimBackgroundWorkingSets
    {
        get => _trimBackgroundWorkingSets;
        set => SetProperty(ref _trimBackgroundWorkingSets, value);
    }

    public bool DisableBackgroundThrottling
    {
        get => _disableBackgroundThrottling;
        set => SetProperty(ref _disableBackgroundThrottling, value);
    }

    public bool OptimizeNetworkLatency
    {
        get => _optimizeNetworkLatency;
        set => SetProperty(ref _optimizeNetworkLatency, value);
    }

    public string PowerPlanPreference
    {
        get => _powerPlanPreference;
        set => SetProperty(ref _powerPlanPreference, value);
    }

    public int OptimizationProgressPercent => _optimizationService.OptimizationProgressPercent;
    public string OptimizationProgressMessage => _optimizationService.OptimizationProgressMessage;
    public bool HasProgressActivity => _optimizationService.OptimizationProgressPercent > 0 &&
                                       !string.Equals(_optimizationService.OptimizationProgressMessage, "Idle", StringComparison.OrdinalIgnoreCase);

    public AsyncRelayCommand SaveProfileCommand { get; }
    public AsyncRelayCommand ApplyBoostNowCommand { get; }
    public AsyncRelayCommand StopBoostCommand { get; }
    public AsyncRelayCommand RestorePreviousSettingsCommand { get; }
    public AsyncRelayCommand ResetSafeDefaultsCommand { get; }

    public override async Task OnNavigatedToAsync()
    {
        var settings = await _settingsRepository.GetSettingsAsync();
        _selectedMode = settings.ActivePerformanceMode;
        OnPropertyChanged(nameof(SelectedMode));
        await LoadProfileAsync(_selectedMode);
        await LoadHistoryAsync();
    }

    private async Task LoadProfileAsync(PerformanceMode mode)
    {
        var cfg = await _settingsRepository.GetOptimizationProfileAsync(mode);
        PrioritizeMsiProcess = cfg.PrioritizeMsiProcess;
        SetHighPerformancePowerPlan = cfg.SetHighPerformancePowerPlan;
        TrimBackgroundWorkingSets = cfg.TrimBackgroundWorkingSets;
        DisableBackgroundThrottling = cfg.DisableBackgroundThrottling;
        OptimizeNetworkLatency = cfg.OptimizeNetworkLatency;
        PowerPlanPreference = cfg.PowerPlanPreference;
    }

    private async Task SaveProfileAsync()
    {
        IsBusy = true;
        try
        {
            var cfg = new OptimizationProfileConfig
            {
                Mode = SelectedMode,
                PrioritizeMsiProcess = PrioritizeMsiProcess,
                SetHighPerformancePowerPlan = SetHighPerformancePowerPlan,
                TrimBackgroundWorkingSets = TrimBackgroundWorkingSets,
                DisableBackgroundThrottling = DisableBackgroundThrottling,
                OptimizeNetworkLatency = OptimizeNetworkLatency,
                PowerPlanPreference = PowerPlanPreference
            };

            await _settingsRepository.SaveOptimizationProfileAsync(cfg);
            var settings = await _settingsRepository.GetSettingsAsync();
            await _settingsRepository.SaveSettingsAsync(settings with { ActivePerformanceMode = SelectedMode });
            StatusMessage = $"Saved {SelectedMode} profile configuration locally.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ApplyBoostNowAsync()
    {
        await SaveProfileAsync();
        IsBusy = true;
        try
        {
            var actor = _sessionService.CurrentUser?.Username ?? Environment.UserName;
            var run = await _optimizationService.StartBoostAsync(SelectedMode, actor);
            await LoadHistoryAsync();
            StatusMessage = run.Summary;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task StopBoostAsync()
    {
        IsBusy = true;
        try
        {
            var actor = _sessionService.CurrentUser?.Username ?? Environment.UserName;
            var run = await _optimizationService.StopAndRestoreAsync(actor);
            await LoadHistoryAsync();
            StatusMessage = run.Summary;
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
            if (_backupRestoreService is not null)
            {
                var (ok, msg) = await _backupRestoreService.RestoreLatestAsync(actor);
                await LoadHistoryAsync();
                StatusMessage = ok ? $"Previous settings restored: {msg}" : msg;
            }
            else
            {
                var run = await _optimizationService.StopAndRestoreAsync(actor);
                await LoadHistoryAsync();
                StatusMessage = run.Summary;
            }
        }
        finally
        {
            IsBusy = false;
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

    private async Task ResetDefaultsAsync()
    {
        PrioritizeMsiProcess = SelectedMode is PerformanceMode.SmoothGaming or PerformanceMode.GodMode;
        SetHighPerformancePowerPlan = SelectedMode is PerformanceMode.SmoothGaming or PerformanceMode.GodMode;
        TrimBackgroundWorkingSets = false;
        DisableBackgroundThrottling = SelectedMode is PerformanceMode.SmoothGaming or PerformanceMode.GodMode;
        OptimizeNetworkLatency = SelectedMode == PerformanceMode.GodMode;
        PowerPlanPreference = SelectedMode == PerformanceMode.GodMode
            ? "UltimatePerformance"
            : SelectedMode == PerformanceMode.SmoothGaming ? "HighPerformance" : "Balanced";
        await SaveProfileAsync();
    }

    private async Task LoadHistoryAsync()
    {
        var items = await _optimizationRepository.GetRecentRunsAsync(20);
        History.Clear();
        foreach (var item in items)
        {
            History.Add(item);
        }
    }

    private void HandleError(Exception ex)
    {
        _logger.LogError(ex, "Optimization Center error.");
        StatusMessage = $"Error: {ex.Message}";
    }
}
