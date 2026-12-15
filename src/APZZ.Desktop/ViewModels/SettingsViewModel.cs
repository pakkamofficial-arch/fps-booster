using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using APZZ.Core.Mvvm;
using Microsoft.Extensions.Logging;

namespace APZZ.Desktop.ViewModels;

public sealed class SettingsViewModel : ViewModelBase
{
    private readonly ISettingsRepository _settingsRepository;
    private readonly IStartupService _startupService;
    private readonly IAppPathProvider _pathProvider;
    private readonly IAuditRepository _auditRepository;
    private readonly IAppSessionService _sessionService;
    private readonly ISystemInfoService _systemInfoService;
    private readonly ILogger<SettingsViewModel> _logger;

    private int _pollingIntervalMs = 1500;
    private bool _autoDetectMsiOnStartup = true;
    private string _configuredMsiPath = string.Empty;
    private string _configuredPresentMonPath = string.Empty;
    private PerformanceMode _activePerformanceMode = PerformanceMode.SmoothGaming;
    private bool _startWithWindows;
    private bool _minimizeToTray;
    private int _logRetentionDays = 14;
    private string _logLevel = "Information";
    private string _selectedTheme = "Dark";
    private bool _soundEffectsEnabled = true;
    private bool _isLoadingSettings;

    public SettingsViewModel(
        ISettingsRepository settingsRepository,
        IStartupService startupService,
        IAppPathProvider pathProvider,
        IAuditRepository auditRepository,
        IAppSessionService sessionService,
        ISystemInfoService systemInfoService,
        ILogger<SettingsViewModel> logger)
    {
        _settingsRepository = settingsRepository;
        _startupService = startupService;
        _pathProvider = pathProvider;
        _auditRepository = auditRepository;
        _sessionService = sessionService;
        _systemInfoService = systemInfoService;
        _logger = logger;

        SaveSettingsCommand = new AsyncRelayCommand(SaveSettingsAsync, () => !IsBusy, HandleError);
        ResetPreferencesCommand = new AsyncRelayCommand(ResetPreferencesAsync, () => !IsBusy, HandleError);
        OpenDataFolderCommand = new RelayCommand(() => OpenFolder(_pathProvider.AppDataDirectory));
        OpenLogsFolderCommand = new RelayCommand(() => OpenFolder(_pathProvider.LogsDirectory));
    }

    public override string PageTitle => "Settings";
    public override string PageSubtitle => "Configure telemetry polling, PresentMon path, startup options, and local diagnostics";

    public IReadOnlyList<int> PollingIntervals { get; } = new[] { 1000, 1500, 2000, 3000, 5000 };
    public IReadOnlyList<PerformanceMode> PerformanceModes { get; } = Enum.GetValues<PerformanceMode>();
    public IReadOnlyList<string> LogLevels { get; } = new[] { "Debug", "Information", "Warning", "Error" };
    public IReadOnlyList<string> ThemeOptions { get; } = new[] { "Dark", "Light" };

    public int PollingIntervalMs { get => _pollingIntervalMs; set => SetProperty(ref _pollingIntervalMs, value); }
    public bool AutoDetectMsiOnStartup { get => _autoDetectMsiOnStartup; set => SetProperty(ref _autoDetectMsiOnStartup, value); }
    public string ConfiguredMsiPath { get => _configuredMsiPath; set => SetProperty(ref _configuredMsiPath, value); }
    public string ConfiguredPresentMonPath { get => _configuredPresentMonPath; set => SetProperty(ref _configuredPresentMonPath, value); }
    public PerformanceMode ActivePerformanceMode { get => _activePerformanceMode; set => SetProperty(ref _activePerformanceMode, value); }
    public bool StartWithWindows { get => _startWithWindows; set => SetProperty(ref _startWithWindows, value); }
    public bool MinimizeToTray { get => _minimizeToTray; set => SetProperty(ref _minimizeToTray, value); }
    public int LogRetentionDays { get => _logRetentionDays; set => SetProperty(ref _logRetentionDays, value); }
    public string LogLevel { get => _logLevel; set => SetProperty(ref _logLevel, value); }
    public string SelectedTheme
    {
        get => _selectedTheme;
        set
        {
            var normalized = string.Equals(value, "Light", StringComparison.OrdinalIgnoreCase) ? "Light" : "Dark";
            if (SetProperty(ref _selectedTheme, normalized))
            {
                APZZ.Desktop.Theme.ThemeManager.ApplyTheme(normalized);
                if (!_isLoadingSettings)
                {
                    _ = PersistImmediatePreferenceAsync();
                }
            }
        }
    }
    public bool SoundEffectsEnabled
    {
        get => _soundEffectsEnabled;
        set
        {
            if (SetProperty(ref _soundEffectsEnabled, value))
            {
                OnPropertyChanged(nameof(SoundEffectsStatusText));
                if (!_isLoadingSettings)
                {
                    _ = PersistImmediatePreferenceAsync();
                }
            }
        }
    }
    public string SoundEffectsStatusText => SoundEffectsEnabled ? "ON" : "OFF";

    public string DatabasePath => _pathProvider.DatabasePath;
    public string LogsDirectory => _pathProvider.LogsDirectory;
    public string ProductVersion => Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.0.0";
    public string RuntimeDescription => RuntimeInformation.FrameworkDescription;
    public string DeviceFingerprint => _systemInfoService.GetMachineFingerprint();
    public string LicenseSummary => _sessionService.CurrentLicense.ExpiresAtUtc is { } exp
        ? $"{_sessionService.CurrentLicense.Status} ({_sessionService.CurrentLicense.SubscriptionType}) • Expires {exp.ToLocalTime():yyyy-MM-dd}"
        : $"{_sessionService.CurrentLicense.Status} ({_sessionService.CurrentLicense.SubscriptionType})";

    public AsyncRelayCommand SaveSettingsCommand { get; }
    public AsyncRelayCommand ResetPreferencesCommand { get; }
    public RelayCommand OpenDataFolderCommand { get; }
    public RelayCommand OpenLogsFolderCommand { get; }

    public override async Task OnNavigatedToAsync()
    {
        _isLoadingSettings = true;
        try
        {
            var s = await _settingsRepository.GetSettingsAsync();
            PollingIntervalMs = s.PollingIntervalMs;
            AutoDetectMsiOnStartup = s.AutoDetectMsiOnStartup;
            ConfiguredMsiPath = s.ConfiguredMsiPath;
            ConfiguredPresentMonPath = s.ConfiguredPresentMonPath;
            ActivePerformanceMode = s.ActivePerformanceMode;
            StartWithWindows = s.StartWithWindows;
            MinimizeToTray = s.MinimizeToTray;
            LogRetentionDays = s.LogRetentionDays;
            LogLevel = s.LogLevel;
            SelectedTheme = s.ThemePreference;
            SoundEffectsEnabled = s.SoundEffectsEnabled;
            OnPropertyChanged(nameof(LicenseSummary));
        }
        finally
        {
            _isLoadingSettings = false;
        }
    }

    private async Task PersistImmediatePreferenceAsync()
    {
        try
        {
            var s = await _settingsRepository.GetSettingsAsync();
            await _settingsRepository.SaveSettingsAsync(s with
            {
                ThemePreference = _selectedTheme,
                SoundEffectsEnabled = _soundEffectsEnabled
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Deferred immediate settings preference persistence.");
        }
    }

    private async Task SaveSettingsAsync()
    {
        IsBusy = true;
        try
        {
            var model = new AppSettingsModel
            {
                PollingIntervalMs = PollingIntervalMs,
                AutoDetectMsiOnStartup = AutoDetectMsiOnStartup,
                ConfiguredMsiPath = ConfiguredMsiPath.Trim(),
                ConfiguredPresentMonPath = ConfiguredPresentMonPath.Trim(),
                ActivePerformanceMode = ActivePerformanceMode,
                StartWithWindows = StartWithWindows,
                MinimizeToTray = MinimizeToTray,
                LogRetentionDays = Math.Clamp(LogRetentionDays, 1, 90),
                LogLevel = LogLevel,
                ThemePreference = SelectedTheme,
                SoundEffectsEnabled = SoundEffectsEnabled
            };

            await _settingsRepository.SaveSettingsAsync(model);
            var exePath = Environment.ProcessPath ?? string.Empty;
            _startupService.SetStartWithWindows(StartWithWindows, exePath);

            await _auditRepository.InsertAsync(new AuditLogEntry
            {
                Category = "Settings",
                Actor = Environment.UserName,
                Action = "SettingsSaved",
                Severity = "Info",
                Details = $"Polling={model.PollingIntervalMs}ms, Mode={model.ActivePerformanceMode}, AutoMsi={model.AutoDetectMsiOnStartup}."
            });

            StatusMessage = "Settings saved locally.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ResetPreferencesAsync()
    {
        PollingIntervalMs = 1500;
        AutoDetectMsiOnStartup = true;
        ActivePerformanceMode = PerformanceMode.SmoothGaming;
        StartWithWindows = false;
        MinimizeToTray = false;
        LogRetentionDays = 14;
        LogLevel = "Information";
        await SaveSettingsAsync();
    }

    private static void OpenFolder(string path)
    {
        if (Directory.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
        }
    }

    private void HandleError(Exception ex)
    {
        _logger.LogError(ex, "Settings error.");
        StatusMessage = $"Error: {ex.Message}";
    }
}
