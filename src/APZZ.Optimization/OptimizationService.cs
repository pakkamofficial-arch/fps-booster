using System.Diagnostics;
using System.Text.Json;
using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using APZZ.Infrastructure.Services;
using Microsoft.Extensions.Logging;

namespace APZZ.Optimization;

public sealed class OptimizationService : IOptimizationService
{
    private readonly ISettingsRepository _settingsRepository;
    private readonly IOptimizationRepository _optimizationRepository;
    private readonly IAuditRepository _auditRepository;
    private readonly IMsiDetectionService _msiDetectionService;
    private readonly IHardwareTelemetryService _telemetryService;
    private readonly IFpsTelemetryProvider _fpsTelemetryProvider;
    private readonly IBackupRestoreService _backupRestoreService;
    private readonly IPowerPlanService _powerPlanService;
    private readonly ISystemInfoService _systemInfoService;
    private readonly ILogger<OptimizationService> _logger;

    private readonly object _runLock = new();
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly Dictionary<int, ProcessPriorityClass> _originalPriorities = new();
    private CancellationTokenSource? _activeExecutionCts;

    public OptimizationService(
        ISettingsRepository settingsRepository,
        IOptimizationRepository optimizationRepository,
        IAuditRepository auditRepository,
        IMsiDetectionService msiDetectionService,
        IHardwareTelemetryService telemetryService,
        IFpsTelemetryProvider fpsTelemetryProvider,
        IBackupRestoreService backupRestoreService,
        IPowerPlanService powerPlanService,
        ISystemInfoService systemInfoService,
        ILogger<OptimizationService> logger)
    {
        _settingsRepository = settingsRepository;
        _optimizationRepository = optimizationRepository;
        _auditRepository = auditRepository;
        _msiDetectionService = msiDetectionService;
        _telemetryService = telemetryService;
        _fpsTelemetryProvider = fpsTelemetryProvider;
        _backupRestoreService = backupRestoreService;
        _powerPlanService = powerPlanService;
        _systemInfoService = systemInfoService;
        _logger = logger;
    }

    public bool IsBoostActive { get; private set; }
    public bool IsGodModeActive => IsBoostActive && ActiveMode == PerformanceMode.GodMode;
    public bool IsLiveMonitoringActive => _fpsTelemetryProvider.IsCapturing;
    public int OptimizationProgressPercent { get; private set; }
    public string OptimizationProgressMessage { get; private set; } = "Idle";
    public OptimizationStatus CurrentStatus { get; private set; } = OptimizationStatus.Idle;
    public PerformanceMode ActiveMode { get; private set; } = PerformanceMode.Balanced;
    public PerformanceComparisonReport? LastComparisonReport { get; private set; }
    public event EventHandler? ProgressChanged;
    public event EventHandler? OptimizationStateChanged;

    private void ReportProgress(int percent, string message)
    {
        OptimizationProgressPercent = Math.Clamp(percent, 0, 100);
        OptimizationProgressMessage = message;
        ProgressChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<StartBoostPlan> PrepareBoostPlanAsync(
        PerformanceMode mode,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (!await _sessionGate.WaitAsync(0).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Another optimization operation is already in progress. Wait or use Emergency Stop.");
        }

        try
        {
            return await PrepareBoostPlanCoreAsync(mode, actor, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private async Task<StartBoostPlan> PrepareBoostPlanCoreAsync(
        PerformanceMode mode,
        string actor,
        CancellationToken cancellationToken)
    {
        ReportProgress(15, "Checking workstation compatibility and active power plan...");
        // Step 1: Check system compatibility
        var staticInfo = _systemInfoService.GetStaticInfo();
        var activePlanGuid = _powerPlanService.GetActivePowerPlanGuid();
        var activePlanName = _powerPlanService.GetActivePowerPlanName();
        bool compatible = Environment.OSVersion.Platform == PlatformID.Win32NT && staticInfo.TotalMemoryMb > 0;
        var compatSummary = $"{staticInfo.OsVersion} • {staticInfo.LogicalCores} threads • {staticInfo.TotalMemoryMb / 1024.0:0.0} GB RAM • Power: {activePlanName}";

        ReportProgress(35, "Detecting MSI App Player, emulator child processes, and Free Fire...");
        // Step 2 & 3: Detect MSI App Player / emulators & Free Fire
        var settings = await _settingsRepository.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        var msi = await _msiDetectionService.DetectAsync(settings.ConfiguredMsiPath, cancellationToken).ConfigureAwait(false);

        ReportProgress(55, "Capturing hardware, thermal, and PresentMon FPS baseline...");
        // Step 4: Collect baseline performance metrics
        var baseline = await _telemetryService.CaptureSnapshotAsync(msi, cancellationToken).ConfigureAwait(false);

        // Step 5: Check thermal throttling and hardware bottlenecks
        bool highTemp = (baseline.CpuTemperatureCelsius >= 88.0) || (baseline.GpuTemperatureCelsius >= 86.0);
        var (bottleneckSummary, recommendations) = BuildBottleneckAnalysis(baseline, msi);
        var thermalSummary =
            $"CPU {baseline.CpuUsagePercent:0.0}% ({baseline.CpuTemperatureMetric.FormattedValue}) | " +
            $"RAM {baseline.RamUsagePercent:0.0}% ({baseline.AvailableMemoryMetric.FormattedValue} free) | " +
            $"GPU {baseline.GpuUsageMetric.FormattedValue} ({baseline.GpuTemperatureMetric.FormattedValue}) • {bottleneckSummary}";

        ReportProgress(75, "Creating pre-boost settings backup snapshot...");
        // Step 6: Create backup of settings that may be changed
        var backup = await _backupRestoreService.CreateSnapshotAsync(
            $"Pre-Boost ({mode})",
            "PreBoost",
            msi,
            actor,
            cancellationToken).ConfigureAwait(false);

        // Step 7: Build proposed safe actions tailored to mode + measured workstation state
        var actions = new List<ProposedOptimizationAction>();
        var candidates = mode == PerformanceMode.LiveGaming
            ? new List<BackgroundProcessCandidate>()
            : SafeSystemHygiene.FindResourceHeavyUserApps(msi.PrimaryPid);

        if (mode == PerformanceMode.Balanced)
        {
            actions.Add(new ProposedOptimizationAction
            {
                Id = "balanced_monitor",
                Title = "Monitor system resources without invasive power changes",
                Category = "Stability",
                Description = "Keeps current power scheme and monitors hardware metrics safely.",
                Reason = "Balanced Mode prioritizes stability and avoids unnecessary system changes.",
                Kind = OptimizationActionKind.PowerPlanSwitch,
                IsRecommended = true,
                IsSkippedUnnecessary = activePlanGuid.Equals(PowerPlanService.BalancedGuid, StringComparison.OrdinalIgnoreCase),
                SkipReason = "Windows power plan is already set to Balanced.",
                IsApproved = !activePlanGuid.Equals(PowerPlanService.BalancedGuid, StringComparison.OrdinalIgnoreCase),
                TargetPayload = PowerPlanService.BalancedGuid
            });

            bool highRamPressure = baseline.RamUsagePercent >= 78.0;
            actions.Add(new ProposedOptimizationAction
            {
                Id = "user_temp_clean",
                Title = "Clean stale user temporary files (%TEMP%)",
                Category = "Storage Hygiene",
                Description = "Removes only stale unlocked temporary files belonging to the current user.",
                Reason = highRamPressure ? "Disk/cache hygiene recommended under load." : "Optional hygiene; skipped unless approved.",
                Kind = OptimizationActionKind.UserTempCleanup,
                IsRecommended = highRamPressure,
                IsSkippedUnnecessary = !highRamPressure,
                SkipReason = "System RAM & disk pressure are normal; cleanup is unnecessary.",
                IsApproved = false
            });
        }
        else if (mode == PerformanceMode.SmoothGaming)
        {
            bool highPerfSupported = _powerPlanService.IsSchemeAvailable(PowerPlanService.HighPerformanceGuid);
            bool alreadyHighPerf = activePlanGuid.Equals(PowerPlanService.HighPerformanceGuid, StringComparison.OrdinalIgnoreCase);
            bool skipPower = alreadyHighPerf || highTemp || !highPerfSupported;
            actions.Add(new ProposedOptimizationAction
            {
                Id = "power_high_perf",
                Title = "Switch to High Performance Windows power plan (reversible)",
                Category = "Power Management",
                Description = "Reduces CPU frequency ramp-up latency during active sessions; restored on Stop/Emergency Stop.",
                Reason = !highPerfSupported
                    ? "High Performance power scheme is unsupported on this Windows configuration."
                    : highTemp
                        ? "Skipped due to elevated system temperature."
                        : "Improves responsiveness when running an active emulator session.",
                Kind = OptimizationActionKind.PowerPlanSwitch,
                IsRecommended = !skipPower,
                IsSkippedUnnecessary = skipPower,
                SkipReason = !highPerfSupported
                    ? "Unsupported: High Performance power scheme not found in powercfg /list."
                    : highTemp
                        ? "Elevated thermal reading detected; avoiding higher power draw."
                        : "High Performance power plan is already active.",
                IsApproved = !skipPower,
                TargetPayload = PowerPlanService.HighPerformanceGuid
            });

            actions.Add(new ProposedOptimizationAction
            {
                Id = "msi_priority_abovenormal",
                Title = "Set MSI App Player priority to AboveNormal (reversible)",
                Category = "Process Scheduling",
                Description = "Safely prioritizes MSI App Player above background tasks without using REALTIME.",
                Reason = msi.IsRunning ? $"MSI running on PID {msi.PrimaryPid}." : "MSI App Player is not running.",
                Kind = OptimizationActionKind.MsiPriorityElevation,
                IsRecommended = msi.IsRunning,
                IsSkippedUnnecessary = !msi.IsRunning,
                SkipReason = "MSI App Player is not currently running.",
                IsApproved = msi.IsRunning,
                TargetPayload = nameof(ProcessPriorityClass.AboveNormal)
            });

            actions.Add(new ProposedOptimizationAction
            {
                Id = "user_temp_clean",
                Title = "Clean eligible current-user temporary files",
                Category = "Storage Hygiene",
                Description = "Never deletes locked files, MSI data, Free Fire data, or user documents.",
                Reason = "Safely clears stale %TEMP% leftovers older than 30 minutes.",
                Kind = OptimizationActionKind.UserTempCleanup,
                IsRecommended = true,
                IsSkippedUnnecessary = false,
                IsApproved = true
            });
        }
        else if (mode == PerformanceMode.LiveGaming)
        {
            actions.Add(new ProposedOptimizationAction
            {
                Id = "enable_presentmon_live",
                Title = "Start Intel PresentMon FPS & frame-time capture",
                Category = "Live Telemetry",
                Description = "Tracks real DXGI/Present statistics for MSI App Player while preserving OBS, Discord, and audio apps.",
                Reason = msi.IsRunning
                    ? $"Ready to attach PresentMon read-only to PID {msi.PrimaryPid}."
                    : "MSI App Player not running; live monitor will standby.",
                Kind = OptimizationActionKind.EnableLiveMonitoring,
                IsRecommended = true,
                IsSkippedUnnecessary = false,
                IsApproved = true
            });

            actions.Add(new ProposedOptimizationAction
            {
                Id = "live_skip_heavy",
                Title = "Defer temp cleanup & heavy background scans during match",
                Category = "Match Protection",
                Description = "Live Gaming Mode keeps background disk/process scanning minimal during active gameplay.",
                Reason = "Prevents APZZ from competing with the active game or stream for CPU or disk I/O.",
                Kind = OptimizationActionKind.UserTempCleanup,
                IsRecommended = false,
                IsSkippedUnnecessary = true,
                SkipReason = "Live Gaming Mode intentionally skips heavy cleanup during a match.",
                IsApproved = false
            });
        }
        else // PerformanceMode.GodMode
        {
            string targetPlanGuid = _powerPlanService.IsSchemeAvailable(PowerPlanService.UltimatePerformanceGuid)
                ? PowerPlanService.UltimatePerformanceGuid
                : _powerPlanService.IsSchemeAvailable(PowerPlanService.HighPerformanceGuid)
                    ? PowerPlanService.HighPerformanceGuid
                    : string.Empty;

            string targetPlanLabel = targetPlanGuid == PowerPlanService.UltimatePerformanceGuid
                ? "Ultimate Performance"
                : "High Performance";

            bool schemeSupported = !string.IsNullOrEmpty(targetPlanGuid);
            bool alreadyActive = schemeSupported && activePlanGuid.Equals(targetPlanGuid, StringComparison.OrdinalIgnoreCase);
            bool skipPower = !schemeSupported || alreadyActive || highTemp;

            actions.Add(new ProposedOptimizationAction
            {
                Id = "godmode_power_plan",
                Title = $"Apply {targetPlanLabel} Windows power scheme (reversible)",
                Category = "God Mode Power",
                Description = "Minimizes CPU core parking and clock ramp delay while preserving a full pre-boost backup for restoration.",
                Reason = !schemeSupported
                    ? "Unsupported: Neither Ultimate nor High Performance scheme exists on this system (e.g., Modern Standby lock)."
                    : highTemp
                        ? "Skipped to protect CPU/GPU from elevated thermal readings."
                        : alreadyActive
                            ? $"{targetPlanLabel} scheme is already active."
                            : $"Supported and available ({targetPlanLabel}).",
                Kind = OptimizationActionKind.PowerPlanSwitch,
                IsRecommended = !skipPower,
                IsSkippedUnnecessary = skipPower,
                SkipReason = !schemeSupported
                    ? $"Unsupported on this Windows power policy ({activePlanName} active)."
                    : highTemp
                        ? "Thermal warning active; skipping higher power scheme."
                        : $"{targetPlanLabel} is already active.",
                IsApproved = !skipPower,
                TargetPayload = targetPlanGuid
            });

            actions.Add(new ProposedOptimizationAction
            {
                Id = "godmode_emulator_high_priority",
                Title = "Elevate MSI App Player & child processes to High priority (reversible; never REALTIME)",
                Category = "God Mode Scheduling",
                Description = $"Prioritizes {msi.AllPids.Count} detected emulator process(es) safely to High class and restores original priorities on Stop.",
                Reason = msi.IsRunning
                    ? $"Detected {msi.ProcessName} (Primary PID {msi.PrimaryPid}, {msi.AllPids.Count} total process(es))."
                    : "MSI App Player or supported emulator is not running.",
                Kind = OptimizationActionKind.MsiPriorityElevation,
                IsRecommended = msi.IsRunning,
                IsSkippedUnnecessary = !msi.IsRunning,
                SkipReason = "No running MSI App Player / emulator process detected.",
                IsApproved = msi.IsRunning,
                TargetPayload = nameof(ProcessPriorityClass.High)
            });

            actions.Add(new ProposedOptimizationAction
            {
                Id = "godmode_temp_hygiene",
                Title = "Safe current-user temporary file cleanup (%TEMP%)",
                Category = "God Mode Hygiene",
                Description = "Clears stale unlocked user temp leftovers; strictly excludes MSI, Free Fire, Documents, Defender, and Windows Update.",
                Reason = "Safely reclaims storage without touching running apps.",
                Kind = OptimizationActionKind.UserTempCleanup,
                IsRecommended = true,
                IsSkippedUnnecessary = false,
                IsApproved = true
            });

            actions.Add(new ProposedOptimizationAction
            {
                Id = "godmode_presentmon_capture",
                Title = "Attach Intel PresentMon live FPS, frame-time & bottleneck monitoring",
                Category = "God Mode Telemetry",
                Description = "Measures genuine FPS, 1% low FPS, and frame time when supported by graphics hardware and permissions.",
                Reason = msi.IsRunning
                    ? $"Ready to attach PresentMon read-only to PID {msi.PrimaryPid}."
                    : "Emulator not currently running; telemetry remains in standby.",
                Kind = OptimizationActionKind.EnableLiveMonitoring,
                IsRecommended = true,
                IsSkippedUnnecessary = false,
                IsApproved = true
            });
        }

        ReportProgress(100, "Pre-flight analysis and backup complete.");
        return new StartBoostPlan
        {
            Mode = mode,
            CreatedAtUtc = DateTime.UtcNow,
            SystemCompatible = compatible,
            CompatibilitySummary = compatSummary,
            MsiState = msi,
            BaselineMetrics = baseline,
            ThermalAndResourceSummary = thermalSummary,
            HighThermalWarning = highTemp,
            BottleneckSummary = bottleneckSummary,
            Recommendations = recommendations,
            BackupSnapshot = backup,
            ProposedActions = actions,
            BackgroundCandidates = candidates
        };
    }

    public async Task<PerformanceComparisonReport> ExecuteApprovedBoostAsync(
        StartBoostPlan plan,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (!await _sessionGate.WaitAsync(0).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Another optimization operation is already active. Wait for completion or click Emergency Stop.");
        }

        try
        {
            return await ExecuteApprovedBoostCoreAsync(plan, actor, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private async Task<PerformanceComparisonReport> ExecuteApprovedBoostCoreAsync(
        StartBoostPlan plan,
        string actor,
        CancellationToken cancellationToken)
    {
        CancellationTokenSource linkedCts;
        lock (_runLock)
        {
            _activeExecutionCts?.Cancel();
            _activeExecutionCts?.Dispose();
            _activeExecutionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts = _activeExecutionCts;
        }

        var token = linkedCts.Token;
        var started = DateTime.UtcNow;
        var applied = new List<string>();
        var failed = new List<string>();
        var skipped = new List<string>();
        bool cancelled = false;

        try
        {
            ReportProgress(15, $"Executing approved {plan.Mode} optimizations...");
            int totalActions = Math.Max(1, plan.ProposedActions.Count);
            int actionIndex = 0;

            // Step 8: Execute only approved actions
            foreach (var action in plan.ProposedActions)
            {
                token.ThrowIfCancellationRequested();
                actionIndex++;
                ReportProgress(15 + (actionIndex * 65 / totalActions), $"Executing: {action.Title}");

                if (action.IsSkippedUnnecessary)
                {
                    skipped.Add($"{action.Title}: {action.SkipReason}");
                    continue;
                }

                if (!action.IsApproved)
                {
                    skipped.Add($"{action.Title}: Skipped by user");
                    continue;
                }

                switch (action.Kind)
                {
                    case OptimizationActionKind.PowerPlanSwitch:
                        if (string.IsNullOrWhiteSpace(action.TargetPayload))
                        {
                            skipped.Add("Power plan switch skipped: scheme unavailable.");
                            break;
                        }
                        var (ok, msg) = await _powerPlanService.SetPowerPlanAsync(action.TargetPayload, token).ConfigureAwait(false);
                        if (ok) applied.Add(msg);
                        else failed.Add($"Power plan switch failed: {msg}");
                        break;

                    case OptimizationActionKind.UserTempCleanup:
                        try
                        {
                            var (filesRemoved, mbFreed, lockedSkipped) = await Task.Run(
                                () => SafeSystemHygiene.CleanEligibleUserTempFiles(token), token).ConfigureAwait(false);
                            applied.Add($"Cleaned {filesRemoved} stale user temp file(s) ({mbFreed:0.00} MB freed; {lockedSkipped} protected/in-use skipped)");
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            failed.Add($"Temp cleanup error: {ex.Message}");
                        }
                        break;

                    case OptimizationActionKind.MsiPriorityElevation:
                        if (plan.MsiState.IsRunning && plan.MsiState.AllPids.Count > 0)
                        {
                            var targetPrio = Enum.TryParse<ProcessPriorityClass>(action.TargetPayload, out var p) && p != ProcessPriorityClass.RealTime
                                ? p
                                : ProcessPriorityClass.AboveNormal;

                            int updated = 0;
                            string lastErr = string.Empty;
                            foreach (var pid in plan.MsiState.AllPids)
                            {
                                try
                                {
                                    using var proc = Process.GetProcessById(pid);
                                    if (!_originalPriorities.ContainsKey(pid))
                                    {
                                        _originalPriorities[pid] = proc.PriorityClass;
                                    }
                                    proc.PriorityClass = targetPrio;
                                    updated++;
                                }
                                catch (Exception ex)
                                {
                                    lastErr = ex.Message;
                                }
                            }

                            if (updated > 0)
                            {
                                applied.Add($"Set {updated} emulator process(es) priority to {targetPrio}");
                            }
                            else
                            {
                                failed.Add($"Unable to update emulator priority ({lastErr})");
                            }
                        }
                        else
                        {
                            skipped.Add("Emulator priority unchanged (no running emulator process detected)");
                        }
                        break;

                    case OptimizationActionKind.EnableLiveMonitoring:
                        if (plan.MsiState.IsRunning && plan.MsiState.PrimaryPid.HasValue)
                        {
                            try
                            {
                                var settings = await _settingsRepository.GetSettingsAsync(token).ConfigureAwait(false);
                                await _fpsTelemetryProvider.StartCaptureAsync(
                                    plan.MsiState.PrimaryPid.Value,
                                    plan.MsiState.ProcessName,
                                    settings.ConfiguredPresentMonPath,
                                    token).ConfigureAwait(false);
                                applied.Add($"Live PresentMon capture initialized for PID {plan.MsiState.PrimaryPid.Value}");
                            }
                            catch (Exception ex)
                            {
                                failed.Add($"PresentMon startup failed: {ex.Message}");
                            }
                        }
                        else
                        {
                            skipped.Add("Live PresentMon capture deferred (emulator not currently running)");
                        }
                        break;
                }
            }

            // Optional user-approved background app closures (never forced, never system processes)
            foreach (var app in plan.BackgroundCandidates.Where(c => c.IsSelectedToClose))
            {
                token.ThrowIfCancellationRequested();
                bool closed = await Task.Run(() => SafeSystemHygiene.TryGracefullyCloseUserApp(app.Pid), token).ConfigureAwait(false);
                if (closed)
                {
                    applied.Add($"Closed user-approved app '{app.ProcessName}' (PID {app.Pid}, ~{app.WorkingSetMb:0.0} MB)");
                }
                else
                {
                    skipped.Add($"'{app.ProcessName}' (PID {app.Pid}) did not exit cleanly to close request");
                }
            }

            if (plan.Mode is not (PerformanceMode.LiveGaming or PerformanceMode.GodMode) && _fpsTelemetryProvider.IsCapturing)
            {
                await _fpsTelemetryProvider.StopCaptureAsync().ConfigureAwait(false);
            }

            bool allFailed = plan.Mode == PerformanceMode.GodMode && applied.Count == 0 && failed.Count > 0;
            if (allFailed)
            {
                IsBoostActive = false;
                CurrentStatus = OptimizationStatus.Failed;
            }
            else
            {
                var currentSettings = await _settingsRepository.GetSettingsAsync(token).ConfigureAwait(false);
                await _settingsRepository.SaveSettingsAsync(currentSettings with { ActivePerformanceMode = plan.Mode }, token).ConfigureAwait(false);

                IsBoostActive = true;
                CurrentStatus = OptimizationStatus.Active;
                ActiveMode = plan.Mode;
            }

            OptimizationStateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            CurrentStatus = OptimizationStatus.Cancelled;
            skipped.Add("Remaining actions cancelled by user / Emergency Stop");
            OptimizationStateChanged?.Invoke(this, EventArgs.Empty);
        }

        ReportProgress(90, "Measuring post-optimization telemetry and FPS comparison...");
        // Step 10: Capture after-optimization metrics and build honest comparison
        var afterMsi = await _msiDetectionService.DetectAsync(plan.MsiState.ConfiguredInstallPath, CancellationToken.None).ConfigureAwait(false);
        var afterSnapshot = await _telemetryService.CaptureSnapshotAsync(afterMsi, CancellationToken.None).ConfigureAwait(false);

        var summary = BuildHonestComparisonSummary(plan.BaselineMetrics, afterSnapshot, applied, failed, skipped, cancelled);
        var runRecord = new OptimizationRunRecord
        {
            Mode = plan.Mode,
            ActionType = cancelled ? "BoostCancelled" : CurrentStatus == OptimizationStatus.Failed ? "BoostFailed" : "StartBoost",
            Status = cancelled ? OptimizationStatus.Cancelled : CurrentStatus,
            Summary = summary,
            DetailsJson = JsonSerializer.Serialize(new { applied, failed, skipped }),
            StartedAtUtc = started,
            CompletedAtUtc = DateTime.UtcNow
        };

        var id = await _optimizationRepository.InsertRunAsync(runRecord, CancellationToken.None).ConfigureAwait(false);
        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "Optimization",
            Actor = actor,
            Action = runRecord.ActionType,
            Severity = cancelled || CurrentStatus == OptimizationStatus.Failed ? "Warning" : "Info",
            Details = summary
        }, CancellationToken.None).ConfigureAwait(false);

        var (afterBottleneck, afterRecs) = BuildBottleneckAnalysis(afterSnapshot, afterMsi);
        var report = new PerformanceComparisonReport
        {
            Mode = plan.Mode,
            StartedAtUtc = started,
            CompletedAtUtc = DateTime.UtcNow,
            WasCancelled = cancelled,
            Before = plan.BaselineMetrics,
            After = afterSnapshot,
            ChangesApplied = applied,
            ActionsFailed = failed,
            ChangesSkipped = skipped,
            BottleneckSummary = afterBottleneck,
            Recommendations = afterRecs,
            HonestSummary = summary,
            RunRecord = runRecord with { Id = id }
        };

        LastComparisonReport = report;
        ReportProgress(100, cancelled ? "Boost cancelled and state recorded." : $"Completed ({applied.Count} applied, {failed.Count} failed, {skipped.Count} skipped).");
        return report;
    }

    public async Task<OptimizationRunRecord> StartBoostAsync(
        PerformanceMode mode,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var plan = await PrepareBoostPlanAsync(mode, actor, cancellationToken).ConfigureAwait(false);
        var report = await ExecuteApprovedBoostAsync(plan, actor, cancellationToken).ConfigureAwait(false);
        return report.RunRecord;
    }

    public Task<OptimizationRunRecord> StopAndRestoreAsync(string actor, CancellationToken cancellationToken = default)
        => EmergencyStopAsync(actor, cancellationToken);

    public async Task<OptimizationRunRecord> EmergencyStopAsync(string actor, CancellationToken cancellationToken = default)
    {
        var started = DateTime.UtcNow;

        ReportProgress(25, "Stopping pending optimization tasks...");
        lock (_runLock)
        {
            try { _activeExecutionCts?.Cancel(); } catch { }
        }

        ReportProgress(50, "Stopping telemetry subprocesses safely...");
        await _fpsTelemetryProvider.StopCaptureAsync().ConfigureAwait(false);

        ReportProgress(75, "Restoring original process priorities and Windows power plan...");
        int restoredPriorities = RestoreOriginalProcessPriorities();

        var settings = await _settingsRepository.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        var msi = await _msiDetectionService.DetectAsync(settings.ConfiguredMsiPath, cancellationToken).ConfigureAwait(false);
        foreach (var pid in msi.AllPids)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.PriorityClass != ProcessPriorityClass.Normal && !_originalPriorities.ContainsKey(pid))
                {
                    proc.PriorityClass = ProcessPriorityClass.Normal;
                    restoredPriorities++;
                }
            }
            catch { }
        }

        var (ok, restoreSummary) = await _backupRestoreService.RestoreLatestAsync(actor, cancellationToken).ConfigureAwait(false);
        if (!ok)
        {
            var (_, planMsg) = await _powerPlanService.SetPowerPlanAsync(PowerPlanService.BalancedGuid, cancellationToken).ConfigureAwait(false);
            restoreSummary = $"Restored baseline settings ({planMsg}, {restoredPriorities} priority adjustments reverted); MSI App Player, Free Fire & user files preserved.";
        }
        else
        {
            restoreSummary = $"Restored previous backup ({restoreSummary}; {restoredPriorities} process priorities reverted). MSI App Player, Free Fire & user files preserved.";
        }

        IsBoostActive = false;
        CurrentStatus = OptimizationStatus.Restored;
        ReportProgress(100, "Restored previous baseline settings safely.");
        OptimizationStateChanged?.Invoke(this, EventArgs.Empty);

        var record = new OptimizationRunRecord
        {
            Mode = ActiveMode,
            ActionType = "EmergencyStop",
            Status = OptimizationStatus.Restored,
            Summary = restoreSummary,
            DetailsJson = JsonSerializer.Serialize(new[] { restoreSummary }),
            StartedAtUtc = started,
            CompletedAtUtc = DateTime.UtcNow
        };

        var id = await _optimizationRepository.InsertRunAsync(record, cancellationToken).ConfigureAwait(false);
        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "Safety",
            Actor = actor,
            Action = "EmergencyStop",
            Severity = "Warning",
            Details = restoreSummary
        }, cancellationToken).ConfigureAwait(false);

        return record with { Id = id };
    }

    private int RestoreOriginalProcessPriorities()
    {
        int restored = 0;
        foreach (var kv in _originalPriorities.ToList())
        {
            try
            {
                using var proc = Process.GetProcessById(kv.Key);
                if (proc.PriorityClass != kv.Value)
                {
                    proc.PriorityClass = kv.Value;
                    restored++;
                }
            }
            catch
            {
                // Process already exited cleanly; ignore.
            }
        }
        _originalPriorities.Clear();
        return restored;
    }

    private static (string Summary, IReadOnlyList<string> Recommendations) BuildBottleneckAnalysis(
        SystemTelemetrySnapshot snap,
        MsiDetectionResult msi)
    {
        var flags = new List<string>();
        var recs = new List<string>();

        if (snap.CpuTemperatureCelsius >= 88.0 || snap.GpuTemperatureCelsius >= 86.0)
        {
            flags.Add("Thermal Warning");
            recs.Add("High thermal reading detected: improve cooling airflow and avoid forcing higher sustained power draw.");
        }
        if (snap.CpuUsagePercent >= 85.0)
        {
            flags.Add("CPU Bottleneck");
            recs.Add("CPU utilization >= 85%: close non-essential heavy background apps or reduce emulator CPU core saturation.");
        }
        if (snap.RamUsagePercent >= 82.0)
        {
            flags.Add("RAM Pressure");
            recs.Add("RAM usage >= 82%: free memory by closing browser tabs/background apps before launching matches.");
        }
        if (snap.GpuUsagePercent >= 90.0)
        {
            flags.Add("GPU Bottleneck");
            recs.Add("GPU load >= 90%: lower emulator rendering resolution or in-game graphics settings for steadier frame times.");
        }
        if (!msi.IsRunning)
        {
            flags.Add("Emulator Idle");
            recs.Add("Launch MSI App Player before boosting to enable emulator process scheduling and PresentMon FPS capture.");
        }
        else if (msi.FreeFireStatus == FreeFireDetectionStatus.NotDetected)
        {
            recs.Add("Emulator detected; launch Free Fire to monitor active match frame rates.");
        }

        if (!snap.ActualFps.HasValue && msi.IsRunning)
        {
            recs.Add("FPS unavailable: ensure Intel PresentMon CLI is configured and run elevated if capture permissions are restricted.");
        }

        if (recs.Count == 0)
        {
            recs.Add("No thermal or hardware bottlenecks observed on current sensor baseline.");
        }

        var summary = flags.Count == 0 ? "Balanced Headroom" : string.Join(", ", flags);
        return (summary, recs);
    }

    private static string BuildHonestComparisonSummary(
        SystemTelemetrySnapshot before,
        SystemTelemetrySnapshot after,
        IReadOnlyList<string> applied,
        IReadOnlyList<string> failed,
        IReadOnlyList<string> skipped,
        bool cancelled)
    {
        if (cancelled)
        {
            return $"Cancelled ({applied.Count} applied, {failed.Count} failed, {skipped.Count} skipped).";
        }

        var ramDeltaMb = after.AvailableMemoryMb - before.AvailableMemoryMb;
        var cpuDelta = after.CpuUsagePercent - before.CpuUsagePercent;
        var fpsText = after.ActualFps.HasValue && before.ActualFps.HasValue
            ? $"FPS {before.ActualFps:0.0} -> {after.ActualFps:0.0}"
            : "FPS: N/A (PresentMon/ETW capture unavailable or idle)";

        return $"Applied {applied.Count}, failed {failed.Count}, skipped {skipped.Count}. " +
               $"CPU {before.CpuUsagePercent:0.0}% -> {after.CpuUsagePercent:0.0}% ({cpuDelta:+0.0;-0.0;0.0}%), " +
               $"Free RAM delta {ramDeltaMb:+0;-0;0} MB, {fpsText}.";
    }
}
