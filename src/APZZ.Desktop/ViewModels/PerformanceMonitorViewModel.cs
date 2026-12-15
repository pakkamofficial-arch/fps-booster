using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using APZZ.Core.Mvvm;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace APZZ.Desktop.ViewModels;

public sealed class PerformanceMonitorViewModel : ViewModelBase
{
    private const int MaxSamples = 45;
    private readonly IHardwareTelemetryService _telemetryService;
    private readonly IFpsTelemetryProvider _fpsTelemetryProvider;
    private readonly IMsiDetectionService _msiDetectionService;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IAppPathProvider _pathProvider;
    private readonly ILogger<PerformanceMonitorViewModel> _logger;

    private bool _isPaused;
    private SystemTelemetrySnapshot _latest = new();
    private MsiDetectionResult _latestMsi = new();
    private string _presentMonPath = string.Empty;

    public PerformanceMonitorViewModel(
        IHardwareTelemetryService telemetryService,
        IFpsTelemetryProvider fpsTelemetryProvider,
        IMsiDetectionService msiDetectionService,
        ISettingsRepository settingsRepository,
        IAppPathProvider pathProvider,
        ILogger<PerformanceMonitorViewModel> logger)
    {
        _telemetryService = telemetryService;
        _fpsTelemetryProvider = fpsTelemetryProvider;
        _msiDetectionService = msiDetectionService;
        _settingsRepository = settingsRepository;
        _pathProvider = pathProvider;
        _logger = logger;

        TogglePauseCommand = new RelayCommand(() => IsPaused = !IsPaused);
        RefreshProcessesCommand = new AsyncRelayCommand(RefreshProcessesAsync, () => !IsBusy, HandleError);
        ExportCsvCommand = new AsyncRelayCommand(ExportCsvAsync, () => !IsBusy, HandleError);
        StartPresentMonCommand = new AsyncRelayCommand(StartPresentMonAsync, () => !IsBusy, HandleError);
        StopPresentMonCommand = new AsyncRelayCommand(StopPresentMonAsync, () => !IsBusy, HandleError);
        BrowsePresentMonCommand = new AsyncRelayCommand(BrowsePresentMonAsync, () => !IsBusy, HandleError);
    }

    public override string PageTitle => "Live Performance Monitor";
    public override string PageSubtitle => "Real hardware sensor table (value, unit, timestamp, availability) & Intel PresentMon frame telemetry";

    public ObservableCollection<double> CpuSamples { get; } = new();
    public ObservableCollection<double> RamSamples { get; } = new();
    public ObservableCollection<double> FrameTimeSamples { get; } = new();
    public ObservableCollection<TelemetryMetric> SensorMetrics { get; } = new();
    public ObservableCollection<ProcessTelemetryItem> TopProcesses { get; } = new();

    public bool IsPaused
    {
        get => _isPaused;
        set
        {
            if (SetProperty(ref _isPaused, value))
            {
                OnPropertyChanged(nameof(PauseButtonText));
            }
        }
    }

    public string PauseButtonText => IsPaused ? "Resume Stream" : "Pause Stream";
    public string CpuLabel => _latest.CpuUsageMetric.FormattedValue;
    public string RamLabel => $"{_latest.RamUsageMetric.FormattedValue} ({_latest.AvailableMemoryMetric.FormattedValue} free)";
    public string FrameTimeLabel => _latest.FpsTelemetry.CurrentFrameTimeMs.HasValue
        ? $"{_latest.FpsTelemetry.CurrentFrameTimeMs:0.00} ms"
        : "N/A";

    // PresentMon Fields
    public string PresentMonStatusText => _latest.FpsTelemetry.StatusText;
    public string PresentMonDiagnosticReason => _latest.FpsTelemetry.DiagnosticReason;
    public string PresentMonPath
    {
        get => _presentMonPath;
        set => SetProperty(ref _presentMonPath, value);
    }

    public string CurrentFpsText => _latest.FpsTelemetry.CurrentFps.HasValue ? $"{_latest.FpsTelemetry.CurrentFps:0.0} FPS" : "Monitoring Unavailable";
    public string AverageFpsText => _latest.FpsTelemetry.AverageFps.HasValue ? $"{_latest.FpsTelemetry.AverageFps:0.0} FPS" : "N/A";
    public string OnePercentLowText => _latest.FpsTelemetry.OnePercentLowFps.HasValue
        ? $"{_latest.FpsTelemetry.OnePercentLowFps:0.0} FPS"
        : (_latest.FpsTelemetry.SampleCount > 0 ? $"Collecting ({_latest.FpsTelemetry.SampleCount}/100)" : "N/A");
    public string FrameTimeStatsText => _latest.FpsTelemetry.CurrentFrameTimeMs.HasValue
        ? $"{_latest.FpsTelemetry.CurrentFrameTimeMs:0.00} ms (avg {_latest.FpsTelemetry.AverageFrameTimeMs:0.00} ms)"
        : "N/A";
    public string MonitoringDurationText => $"{_latest.FpsTelemetry.MonitoringDuration:hh\\:mm\\:ss}";

    public RelayCommand TogglePauseCommand { get; }
    public AsyncRelayCommand RefreshProcessesCommand { get; }
    public AsyncRelayCommand ExportCsvCommand { get; }
    public AsyncRelayCommand StartPresentMonCommand { get; }
    public AsyncRelayCommand StopPresentMonCommand { get; }
    public AsyncRelayCommand BrowsePresentMonCommand { get; }

    public override async Task OnNavigatedToAsync()
    {
        var settings = await _settingsRepository.GetSettingsAsync();
        PresentMonPath = _fpsTelemetryProvider.DiscoverPresentMonPath(settings.ConfiguredPresentMonPath);
        await RefreshProcessesAsync();
    }

    public void PushSample(SystemTelemetrySnapshot snapshot, MsiDetectionResult? msiState = null)
    {
        if (IsPaused) return;

        _latest = snapshot;
        if (msiState is not null) _latestMsi = msiState;

        AppendSample(CpuSamples, snapshot.CpuUsagePercent);
        AppendSample(RamSamples, snapshot.RamUsagePercent);

        FrameTimeSamples.Clear();
        if (snapshot.FpsTelemetry.RecentFrameTimesMs.Count > 0)
        {
            // Scale 0..50ms -> 0..100% chart height cleanly for the visual graph
            foreach (var ft in snapshot.FpsTelemetry.RecentFrameTimesMs.TakeLast(MaxSamples))
            {
                FrameTimeSamples.Add(Math.Clamp((ft / 50.0) * 100.0, 0, 100));
            }
        }

        SensorMetrics.Clear();
        SensorMetrics.Add(snapshot.CpuUsageMetric);
        SensorMetrics.Add(snapshot.CpuClockMetric);
        SensorMetrics.Add(snapshot.CpuTemperatureMetric);
        SensorMetrics.Add(snapshot.RamUsageMetric);
        SensorMetrics.Add(snapshot.AvailableMemoryMetric);
        SensorMetrics.Add(snapshot.GpuUsageMetric);
        SensorMetrics.Add(snapshot.GpuTemperatureMetric);
        SensorMetrics.Add(snapshot.GpuMemoryMetric);
        SensorMetrics.Add(snapshot.DiskUsageMetric);
        SensorMetrics.Add(snapshot.NetworkActivityMetric);
        SensorMetrics.Add(snapshot.UptimeMetric);

        OnPropertyChanged(nameof(CpuLabel));
        OnPropertyChanged(nameof(RamLabel));
        OnPropertyChanged(nameof(FrameTimeLabel));
        OnPropertyChanged(nameof(PresentMonStatusText));
        OnPropertyChanged(nameof(PresentMonDiagnosticReason));
        OnPropertyChanged(nameof(CurrentFpsText));
        OnPropertyChanged(nameof(AverageFpsText));
        OnPropertyChanged(nameof(OnePercentLowText));
        OnPropertyChanged(nameof(FrameTimeStatsText));
        OnPropertyChanged(nameof(MonitoringDurationText));
    }

    private async Task StartPresentMonAsync()
    {
        IsBusy = true;
        try
        {
            var settings = await _settingsRepository.GetSettingsAsync();
            var msi = await _msiDetectionService.DetectAsync(settings.ConfiguredMsiPath);
            if (!msi.IsRunning || !msi.PrimaryPid.HasValue)
            {
                StatusMessage = "MSI App Player is not running. Launch MSI App Player first to attach PresentMon.";
                return;
            }

            await _fpsTelemetryProvider.StartCaptureAsync(msi.PrimaryPid.Value, msi.ProcessName, settings.ConfiguredPresentMonPath);
            StatusMessage = $"PresentMon capture started for {msi.ProcessName} (PID {msi.PrimaryPid.Value}).";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task StopPresentMonAsync()
    {
        IsBusy = true;
        try
        {
            await _fpsTelemetryProvider.StopCaptureAsync();
            StatusMessage = "PresentMon capture stopped cleanly.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task BrowsePresentMonAsync()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select Intel PresentMon CLI Executable",
            Filter = "PresentMon Executable (*presentmon*.exe)|*presentmon*.exe|Executable Files (*.exe)|*.exe",
            CheckFileExists = true
        };

        if (dlg.ShowDialog() == true)
        {
            PresentMonPath = dlg.FileName;
            var settings = await _settingsRepository.GetSettingsAsync();
            await _settingsRepository.SaveSettingsAsync(settings with { ConfiguredPresentMonPath = dlg.FileName });
            StatusMessage = $"Saved PresentMon CLI path: {dlg.FileName}";
        }
    }

    private async Task RefreshProcessesAsync()
    {
        IsBusy = true;
        try
        {
            var list = await _telemetryService.GetTopProcessesAsync(20);
            TopProcesses.Clear();
            foreach (var item in list) TopProcesses.Add(item);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ExportCsvAsync()
    {
        IsBusy = true;
        try
        {
            var processes = await _telemetryService.GetTopProcessesAsync(50);
            var sb = new StringBuilder();
            sb.AppendLine("CapturedAtUtc,CpuPercent,CpuClockMHz,RamPercent,AvailableMb,GpuPercent,GpuMemUsedMb,CpuTempC,GpuTempC,DiskPercent,NetworkKbps,CurrentFps,AvgFps,OnePercentLowFps,FrameTimeMs");
            sb.AppendLine($"{_latest.CapturedAtUtc:O},{_latest.CpuUsagePercent},{_latest.CpuClockMetric.Value?.ToString() ?? "N/A"},{_latest.RamUsagePercent},{_latest.AvailableMemoryMb},{_latest.GpuUsagePercent?.ToString() ?? "N/A"},{_latest.GpuMemoryUsedMb?.ToString() ?? "N/A"},{_latest.CpuTemperatureCelsius?.ToString() ?? "N/A"},{_latest.GpuTemperatureCelsius?.ToString() ?? "N/A"},{_latest.DiskUsagePercent?.ToString() ?? "N/A"},{_latest.NetworkActivityMetric.Value?.ToString() ?? "N/A"},{_latest.FpsTelemetry.CurrentFps?.ToString() ?? "N/A"},{_latest.FpsTelemetry.AverageFps?.ToString() ?? "N/A"},{_latest.FpsTelemetry.OnePercentLowFps?.ToString() ?? "N/A"},{_latest.FpsTelemetry.CurrentFrameTimeMs?.ToString() ?? "N/A"}");
            sb.AppendLine();
            sb.AppendLine("PID,ProcessName,WorkingSetMB,PrivateMemoryMB,Threads,Handles,CpuTimeSec,Priority,Responding");
            foreach (var p in processes)
            {
                sb.AppendLine($"{p.Pid},\"{p.Name.Replace("\"", "\"\"")}\",{p.WorkingSetMb},{p.PrivateMemoryMb},{p.Threads},{p.Handles},{p.CpuTimeSeconds},{p.PriorityClass},{p.Responding}");
            }

            var path = Path.Combine(_pathProvider.ExportsDirectory, $"apzz-telemetry-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
            await File.WriteAllTextAsync(path, sb.ToString());
            StatusMessage = $"Exported full hardware & PresentMon telemetry to {path}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static void AppendSample(ObservableCollection<double> series, double value)
    {
        series.Add(Math.Clamp(value, 0, 100));
        while (series.Count > MaxSamples) series.RemoveAt(0);
    }

    private void HandleError(Exception ex)
    {
        _logger.LogError(ex, "Performance Monitor error.");
        StatusMessage = $"Error: {ex.Message}";
    }
}
