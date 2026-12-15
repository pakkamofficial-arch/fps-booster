using System.Diagnostics;
using System.IO;
using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using APZZ.Core.Mvvm;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace APZZ.Desktop.ViewModels;

public sealed class MsiIntegrationViewModel : ViewModelBase
{
    private readonly IMsiDetectionService _msiDetectionService;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IAuditRepository _auditRepository;
    private readonly IAppSessionService _sessionService;
    private readonly ILogger<MsiIntegrationViewModel> _logger;

    private MsiDetectionResult _detection = new();
    private string _configuredPath = string.Empty;

    public MsiIntegrationViewModel(
        IMsiDetectionService msiDetectionService,
        ISettingsRepository settingsRepository,
        IAuditRepository auditRepository,
        IAppSessionService sessionService,
        ILogger<MsiIntegrationViewModel> logger)
    {
        _msiDetectionService = msiDetectionService;
        _settingsRepository = settingsRepository;
        _auditRepository = auditRepository;
        _sessionService = sessionService;
        _logger = logger;

        RefreshDetectionCommand = new AsyncRelayCommand(RefreshDetectionAsync, () => !IsBusy, HandleError);
        AutoDiscoverPathCommand = new AsyncRelayCommand(AutoDiscoverAsync, () => !IsBusy, HandleError);
        SaveConfiguredPathCommand = new AsyncRelayCommand(SaveConfiguredPathAsync, () => !IsBusy, HandleError);
        BrowsePathCommand = new RelayCommand(BrowsePath);
        LaunchMsiCommand = new RelayCommand(LaunchMsi, CanLaunchMsi);
        OpenInstallFolderCommand = new RelayCommand(OpenInstallFolder, () => !string.IsNullOrWhiteSpace(EffectiveInstallFolder));
    }

    public override string PageTitle => "MSI App Player Integration";
    public override string PageSubtitle => "Independent, non-invasive dynamic process, path, window, and Free Fire detection";

    public MsiDetectionResult Detection
    {
        get => _detection;
        private set
        {
            if (SetProperty(ref _detection, value))
            {
                OnPropertyChanged(nameof(MsiStatusText));
                OnPropertyChanged(nameof(PrimaryPidText));
                OnPropertyChanged(nameof(AllPidsText));
                OnPropertyChanged(nameof(HealthStatusText));
                OnPropertyChanged(nameof(FreeFireStatusText));
                OnPropertyChanged(nameof(MemoryText));
                OnPropertyChanged(nameof(CpuTimeText));
                OnPropertyChanged(nameof(EffectiveInstallFolder));
                LaunchMsiCommand.RaiseCanExecuteChanged();
                OpenInstallFolderCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string ConfiguredPath
    {
        get => _configuredPath;
        set => SetProperty(ref _configuredPath, value);
    }

    public string MsiStatusText => Detection.IsRunning ? "Running" : "Not Running";
    public string PrimaryPidText => Detection.PrimaryPid.HasValue ? Detection.PrimaryPid.Value.ToString() : "—";
    public string AllPidsText => Detection.AllPids.Count > 0 ? string.Join(", ", Detection.AllPids) : "None";
    public string HealthStatusText => Detection.HealthStatus.ToString();
    public string FreeFireStatusText => Detection.FreeFireStatus == FreeFireDetectionStatus.Detected ? "Detected" : "Not Detected";
    public string MemoryText => Detection.IsRunning ? $"{Detection.MemoryMb:0.0} MB" : "—";
    public string CpuTimeText => Detection.IsRunning ? $"{Detection.CpuTimeSeconds:0.0} s" : "—";

    public string EffectiveInstallFolder
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(ConfiguredPath))
            {
                if (File.Exists(ConfiguredPath)) return Path.GetDirectoryName(ConfiguredPath) ?? string.Empty;
                if (Directory.Exists(ConfiguredPath)) return ConfiguredPath;
            }
            return Directory.Exists(Detection.DiscoveredInstallPath) ? Detection.DiscoveredInstallPath : string.Empty;
        }
    }

    public AsyncRelayCommand RefreshDetectionCommand { get; }
    public AsyncRelayCommand AutoDiscoverPathCommand { get; }
    public AsyncRelayCommand SaveConfiguredPathCommand { get; }
    public RelayCommand BrowsePathCommand { get; }
    public RelayCommand LaunchMsiCommand { get; }
    public RelayCommand OpenInstallFolderCommand { get; }

    public override async Task OnNavigatedToAsync()
    {
        var settings = await _settingsRepository.GetSettingsAsync();
        ConfiguredPath = settings.ConfiguredMsiPath;
        await RefreshDetectionAsync();
    }

    public void ApplyLiveMsiState(MsiDetectionResult result)
    {
        Detection = result;
    }

    private async Task RefreshDetectionAsync()
    {
        IsBusy = true;
        try
        {
            Detection = await _msiDetectionService.DetectAsync(ConfiguredPath);
            StatusMessage = Detection.IsRunning
                ? $"Detected {Detection.ProcessName} (PID {Detection.PrimaryPid})."
                : "MSI App Player is currently not running.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task AutoDiscoverAsync()
    {
        IsBusy = true;
        try
        {
            var found = await _msiDetectionService.AutoDiscoverInstallPathAsync();
            if (!string.IsNullOrWhiteSpace(found))
            {
                ConfiguredPath = found;
                StatusMessage = $"Discovered MSI App Player path: {found}";
            }
            else
            {
                StatusMessage = "MSI App Player installation not found in standard directories or registry.";
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task SaveConfiguredPathAsync()
    {
        IsBusy = true;
        try
        {
            var trimmed = ConfiguredPath.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed) && !_msiDetectionService.ValidateInstallPath(trimmed))
            {
                StatusMessage = "Warning: Path saved, but HD-Player.exe or MSI App Player.exe was not found there.";
            }
            else
            {
                StatusMessage = string.IsNullOrWhiteSpace(trimmed)
                    ? "Cleared custom MSI path; using automatic discovery."
                    : "Saved custom MSI installation path.";
            }

            var settings = await _settingsRepository.GetSettingsAsync();
            await _settingsRepository.SaveSettingsAsync(settings with { ConfiguredMsiPath = trimmed });
            await _auditRepository.InsertAsync(new AuditLogEntry
            {
                Category = "MSI",
                Actor = _sessionService.CurrentUser?.Username ?? Environment.UserName,
                Action = "MsiPathUpdated",
                Severity = "Info",
                Details = string.IsNullOrWhiteSpace(trimmed) ? "Cleared custom MSI path" : trimmed
            });
            await RefreshDetectionAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void BrowsePath()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select MSI App Player Executable (HD-Player.exe or MSI App Player.exe)",
            Filter = "MSI App Player Executable|HD-Player.exe;MSI App Player.exe|Executable Files (*.exe)|*.exe",
            CheckFileExists = true
        };
        if (dlg.ShowDialog() == true)
        {
            ConfiguredPath = dlg.FileName;
        }
    }

    private bool CanLaunchMsi() => !Detection.IsRunning && ResolveExecutablePath() is not null;

    private void LaunchMsi()
    {
        var exe = ResolveExecutablePath();
        if (exe is null)
        {
            StatusMessage = "MSI executable not found to launch.";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            StatusMessage = $"Launched {Path.GetFileName(exe)}.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Failed to launch MSI App Player: {ex.Message}";
        }
    }

    private void OpenInstallFolder()
    {
        var folder = EffectiveInstallFolder;
        if (Directory.Exists(folder))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", folder) { UseShellExecute = true });
        }
    }

    private string? ResolveExecutablePath()
    {
        if (File.Exists(ConfiguredPath)) return ConfiguredPath;
        if (Directory.Exists(ConfiguredPath))
        {
            var hd = Path.Combine(ConfiguredPath, "HD-Player.exe");
            if (File.Exists(hd)) return hd;
            var msi = Path.Combine(ConfiguredPath, "MSI App Player.exe");
            if (File.Exists(msi)) return msi;
        }
        if (Directory.Exists(Detection.DiscoveredInstallPath))
        {
            var hd = Path.Combine(Detection.DiscoveredInstallPath, "HD-Player.exe");
            if (File.Exists(hd)) return hd;
        }
        return null;
    }

    private void HandleError(Exception ex)
    {
        _logger.LogError(ex, "MSI integration error.");
        StatusMessage = $"Error: {ex.Message}";
    }
}
