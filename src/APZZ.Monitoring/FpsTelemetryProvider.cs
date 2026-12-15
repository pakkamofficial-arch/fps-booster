using System.Diagnostics;
using System.Globalization;
using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using Microsoft.Extensions.Logging;

namespace APZZ.Monitoring;

/// <summary>
/// Real Intel PresentMon CLI integration for presentation statistics (Average FPS, Current FPS,
/// 1% Low FPS, Frame Time ms, and Monitoring Duration). Never fabricates or estimates FPS.
/// </summary>
public sealed class FpsTelemetryProvider : IFpsTelemetryProvider, IDisposable
{
    private const int MaxFrameHistory = 120;
    private const int MaxPercentileWindow = 2000;

    private readonly ILogger<FpsTelemetryProvider> _logger;
    private readonly object _lock = new();
    private readonly List<double> _allFrameTimesMs = new();
    private readonly List<(DateTime AtUtc, double FrameTimeMs)> _recentWindow = new();
    private readonly Queue<double> _graphFrameTimesMs = new();

    private Process? _presentMonProcess;
    private CancellationTokenSource? _captureCts;
    private FpsMonitorState _state = FpsMonitorState.Unavailable;
    private int? _targetPid;
    private string _targetProcessName = "None";
    private DateTime? _captureStartedUtc;
    private DateTime _lastUpdatedUtc = DateTime.UtcNow;
    private string _presentMonPath = string.Empty;
    private string _diagnosticReason = "Start Live Gaming Mode or PresentMon capture on a running target process.";
    private int _frameTimeColumnIndex = -1;

    public FpsTelemetryProvider(ILogger<FpsTelemetryProvider> logger)
    {
        _logger = logger;
        _presentMonPath = DiscoverPresentMonPath();
    }

    public bool IsCapturing
    {
        get
        {
            lock (_lock)
            {
                return _presentMonProcess is not null && !_presentMonProcess.HasExited;
            }
        }
    }

    public string DiscoverPresentMonPath(string? configuredPath = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
        {
            return configuredPath;
        }

        var localAppTools = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "APZZUltimate", "Tools");

        var searchDirs = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "tools", "PresentMon"),
            localAppTools,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Intel", "PresentMon")
        };

        var winGetPackages = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WinGet", "Packages");
        if (Directory.Exists(winGetPackages))
        {
            try
            {
                searchDirs.AddRange(Directory.GetDirectories(winGetPackages, "Intel.PresentMon*"));
            }
            catch { }
        }

        foreach (var dir in searchDirs.Where(Directory.Exists))
        {
            try
            {
                var match = Directory.GetFiles(dir, "*presentmon*.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(match))
                {
                    return match;
                }
            }
            catch { }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var segment in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p1 = Path.Combine(segment.Trim(), "presentmon.exe");
                if (File.Exists(p1)) return p1;
            }
            catch { }
        }

        return string.Empty;
    }

    public async Task StartCaptureAsync(
        int targetPid,
        string processName,
        string? configuredPresentMonPath = null,
        CancellationToken cancellationToken = default)
    {
        await StopCaptureAsync().ConfigureAwait(false);

        bool targetAlive = false;
        try
        {
            using var targetProc = Process.GetProcessById(targetPid);
            targetAlive = !targetProc.HasExited;
        }
        catch
        {
            targetAlive = false;
        }

        if (!targetAlive)
        {
            lock (_lock)
            {
                _state = FpsMonitorState.NoTargetProcess;
                _targetPid = targetPid;
                _targetProcessName = processName;
                _diagnosticReason = $"Target process PID {targetPid} ({processName}) is not running.";
            }
            return;
        }

        var exe = DiscoverPresentMonPath(configuredPresentMonPath);
        lock (_lock)
        {
            _presentMonPath = exe;
            _targetPid = targetPid;
            _targetProcessName = processName;
            _allFrameTimesMs.Clear();
            _recentWindow.Clear();
            _graphFrameTimesMs.Clear();
            _frameTimeColumnIndex = -1;
            _captureStartedUtc = DateTime.UtcNow;
            _lastUpdatedUtc = DateTime.UtcNow;

            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            {
                _state = FpsMonitorState.Unavailable;
                _diagnosticReason = "Monitoring Unavailable: Intel PresentMon CLI executable not found.";
                return;
            }

            _state = FpsMonitorState.Initializing;
            _diagnosticReason = $"Starting PresentMon capture for PID {targetPid} ({processName})...";
        }

        try
        {
            var args = $"--process_id {targetPid} --output_stdout --no_console_stats --v1_metrics --session_name APZZ_PresentMon --stop_existing_session --terminate_on_proc_exit";
            var psi = new ProcessStartInfo(exe, args)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            var proc = Process.Start(psi);
            if (proc is null)
            {
                lock (_lock)
                {
                    _state = FpsMonitorState.Unavailable;
                    _diagnosticReason = "Monitoring Unavailable: Failed to launch PresentMon process.";
                }
                return;
            }

            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (_lock)
            {
                _presentMonProcess = proc;
                _captureCts = cts;
            }

            _ = Task.Run(() => ReadStdoutLoopAsync(proc, cts.Token), cts.Token);
            _ = Task.Run(() => ReadStderrLoopAsync(proc, cts.Token), cts.Token);

            _logger.LogInformation("Started PresentMon capture for PID {Pid} ({Exe})", targetPid, exe);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to start PresentMon capture.");
            lock (_lock)
            {
                _state = FpsMonitorState.Unavailable;
                _diagnosticReason = $"Monitoring Unavailable: {ex.Message}";
            }
        }
    }

    public async Task StopCaptureAsync()
    {
        Process? proc;
        CancellationTokenSource? cts;
        lock (_lock)
        {
            proc = _presentMonProcess;
            cts = _captureCts;
            _presentMonProcess = null;
            _captureCts = null;
            if (_state is FpsMonitorState.Active or FpsMonitorState.Initializing)
            {
                _state = FpsMonitorState.Unavailable;
                _diagnosticReason = "PresentMon capture stopped.";
            }
        }

        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }

        if (proc is not null)
        {
            await Task.Run(() =>
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(1500);
                    }
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
            }).ConfigureAwait(false);
        }
    }

    public FpsTelemetrySnapshot GetCurrentSnapshot(MsiDetectionResult? msiState = null, string? configuredPresentMonPath = null)
    {
        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(_presentMonPath))
            {
                _presentMonPath = DiscoverPresentMonPath(configuredPresentMonPath);
            }

            if (msiState is not null && !msiState.IsRunning && !IsCapturingInternal())
            {
                return new FpsTelemetrySnapshot
                {
                    State = FpsMonitorState.NoTargetProcess,
                    StatusText = "Monitoring Unavailable",
                    DiagnosticReason = "MSI App Player is not running. Launch MSI App Player to capture real presentation statistics.",
                    PresentMonPath = _presentMonPath,
                    LastUpdatedUtc = DateTime.UtcNow
                };
            }

            if (_allFrameTimesMs.Count == 0)
            {
                var status = _state == FpsMonitorState.Active ? "Waiting for Frames" : "Monitoring Unavailable";
                return new FpsTelemetrySnapshot
                {
                    State = _state,
                    TargetPid = _targetPid ?? msiState?.PrimaryPid,
                    TargetProcessName = _targetProcessName != "None" ? _targetProcessName : (msiState?.ProcessName ?? "None"),
                    StatusText = status,
                    DiagnosticReason = string.IsNullOrWhiteSpace(_presentMonPath)
                        ? "Intel PresentMon CLI not found. Configure PresentMon.exe path or install Intel.PresentMon.Console."
                        : _diagnosticReason,
                    PresentMonPath = _presentMonPath,
                    MonitoringDuration = _captureStartedUtc.HasValue ? DateTime.UtcNow - _captureStartedUtc.Value : TimeSpan.Zero,
                    LastUpdatedUtc = _lastUpdatedUtc
                };
            }

            var cutoff = DateTime.UtcNow.AddSeconds(-1.5);
            var recent = _recentWindow.Where(x => x.AtUtc >= cutoff).Select(x => x.FrameTimeMs).ToList();
            double? currentFt = recent.Count > 0 ? recent.Average() : _allFrameTimesMs[^1];
            double? currentFps = currentFt > 0 ? 1000.0 / currentFt.Value : null;

            double avgFt = _allFrameTimesMs.Average();
            double? avgFps = avgFt > 0 ? 1000.0 / avgFt : null;

            double? onePercentLow = null;
            if (_allFrameTimesMs.Count >= 100)
            {
                var sorted = _allFrameTimesMs.OrderBy(x => x).ToList();
                int idx = Math.Clamp((int)Math.Floor(sorted.Count * 0.99), 0, sorted.Count - 1);
                double p99Ft = sorted[idx];
                if (p99Ft > 0) onePercentLow = 1000.0 / p99Ft;
            }

            return new FpsTelemetrySnapshot
            {
                State = FpsMonitorState.Active,
                TargetPid = _targetPid,
                TargetProcessName = _targetProcessName,
                CurrentFps = currentFps.HasValue ? Math.Round(currentFps.Value, 1) : null,
                AverageFps = avgFps.HasValue ? Math.Round(avgFps.Value, 1) : null,
                OnePercentLowFps = onePercentLow.HasValue ? Math.Round(onePercentLow.Value, 1) : null,
                CurrentFrameTimeMs = Math.Round(currentFt.Value, 2),
                AverageFrameTimeMs = Math.Round(avgFt, 2),
                SampleCount = _allFrameTimesMs.Count,
                MonitoringDuration = _captureStartedUtc.HasValue ? DateTime.UtcNow - _captureStartedUtc.Value : TimeSpan.Zero,
                StatusText = "Active",
                DiagnosticReason = $"Capturing real DXGI/Present events via PresentMon ({_allFrameTimesMs.Count} frames).",
                PresentMonPath = _presentMonPath,
                RecentFrameTimesMs = _graphFrameTimesMs.ToArray(),
                LastUpdatedUtc = _lastUpdatedUtc
            };
        }
    }

    public Task<(double? Fps, string SourceNote)> TrySampleFpsAsync(
        MsiDetectionResult? msiState,
        CancellationToken cancellationToken = default)
    {
        var snap = GetCurrentSnapshot(msiState);
        var note = snap.StatusText == "Active"
            ? $"PresentMon ({snap.SampleCount} frames)"
            : $"Monitoring Unavailable: {snap.DiagnosticReason}";
        return Task.FromResult((snap.CurrentFps, note));
    }

    /// <summary>
    /// Exposed for unit testing real PresentMon CSV line parsing without spawning ETW.
    /// </summary>
    public bool TryIngestCsvLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;

        var parts = line.Split(',');
        lock (_lock)
        {
            if (_frameTimeColumnIndex < 0)
            {
                for (int i = 0; i < parts.Length; i++)
                {
                    var col = parts[i].Trim();
                    if (col.Equals("MsBetweenPresents", StringComparison.OrdinalIgnoreCase) ||
                        col.Equals("FrameTime", StringComparison.OrdinalIgnoreCase))
                    {
                        _frameTimeColumnIndex = i;
                        return true;
                    }
                }
                return false;
            }

            if (_frameTimeColumnIndex >= parts.Length) return false;

            if (double.TryParse(parts[_frameTimeColumnIndex].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var ms)
                && ms > 0.1 && ms < 5000.0)
            {
                var now = DateTime.UtcNow;
                _state = FpsMonitorState.Active;
                _lastUpdatedUtc = now;

                _allFrameTimesMs.Add(ms);
                if (_allFrameTimesMs.Count > MaxPercentileWindow)
                {
                    _allFrameTimesMs.RemoveAt(0);
                }

                _recentWindow.Add((now, ms));
                if (_recentWindow.Count > 300)
                {
                    _recentWindow.RemoveAt(0);
                }

                _graphFrameTimesMs.Enqueue(ms);
                while (_graphFrameTimesMs.Count > MaxFrameHistory)
                {
                    _graphFrameTimesMs.Dequeue();
                }

                return true;
            }

            return false;
        }
    }

    private async Task ReadStdoutLoopAsync(Process proc, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && !proc.HasExited)
            {
                var line = await proc.StandardOutput.ReadLineAsync(token).ConfigureAwait(false);
                if (line is null) break;
                TryIngestCsvLine(line);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "PresentMon stdout reader terminated.");
        }
    }

    private async Task ReadStderrLoopAsync(Process proc, CancellationToken token)
    {
        try
        {
            var err = await proc.StandardError.ReadToEndAsync(token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(err))
            {
                lock (_lock)
                {
                    bool accessDenied = err.Contains("access", StringComparison.OrdinalIgnoreCase) ||
                                        err.Contains("privilege", StringComparison.OrdinalIgnoreCase) ||
                                        err.Contains("administrator", StringComparison.OrdinalIgnoreCase) ||
                                        err.Contains("Performance Log Users", StringComparison.OrdinalIgnoreCase);

                    _state = accessDenied ? FpsMonitorState.AccessDenied : FpsMonitorState.Unavailable;
                    _diagnosticReason = accessDenied
                        ? "Monitoring Unavailable: ETW access denied. Run APZZ as Administrator or add your account to Performance Log Users."
                        : $"Monitoring Unavailable: {err.Trim().Split('\n')[0]}";
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private bool IsCapturingInternal() => _presentMonProcess is not null && !_presentMonProcess.HasExited;

    public void Dispose()
    {
        try { StopCaptureAsync().GetAwaiter().GetResult(); } catch { }
    }
}
