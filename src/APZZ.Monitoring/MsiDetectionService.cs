using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace APZZ.Monitoring;

/// <summary>
/// Non-invasive dynamic MSI App Player & Free Fire detector.
/// Never patches, replaces, or modifies MSI App Player binaries or configuration.
/// </summary>
public sealed class MsiDetectionService : IMsiDetectionService
{
    private static readonly string[] KnownProcessNames =
    {
        "HD-Player",
        "MSI App Player",
        "Bluestacks",
        "HD-MultiInstanceManager",
        "BstkSVC",
        "dnplayer",
        "LdVBoxHeadless",
        "MEmu",
        "MEmuHeadless",
        "Nox",
        "NoxVMHandle"
    };

    private static readonly string[] CandidateExecutables =
    {
        "HD-Player.exe",
        "MSI App Player.exe"
    };

    private static readonly string[] DefaultInstallDirs =
    {
        @"C:\Program Files\BlueStacks_msi5",
        @"C:\Program Files\BlueStacks_msi2",
        @"C:\Program Files (x86)\MSI App Player",
        @"C:\Program Files\MSI App Player"
    };

    private readonly ILogger<MsiDetectionService> _logger;

    public MsiDetectionService(ILogger<MsiDetectionService> logger)
    {
        _logger = logger;
    }

    public async Task<MsiDetectionResult> DetectAsync(
        string? configuredInstallPath = null,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var configured = configuredInstallPath?.Trim() ?? string.Empty;
            var discovered = AutoDiscoverInstallPathSync() ?? string.Empty;

            var matchedProcesses = FindMsiProcesses(configured);
            if (matchedProcesses.Count == 0)
            {
                return new MsiDetectionResult
                {
                    IsRunning = false,
                    PrimaryPid = null,
                    AllPids = Array.Empty<int>(),
                    ProcessName = "None",
                    ExecutablePath = "Not Running",
                    ConfiguredInstallPath = configured,
                    DiscoveredInstallPath = discovered,
                    WindowTitle = "—",
                    HealthStatus = MsiHealthStatus.NotRunning,
                    FreeFireStatus = FreeFireDetectionStatus.NotDetected,
                    FreeFireEvidence = "MSI App Player is not running",
                    CheckedAtUtc = DateTime.UtcNow
                };
            }

            // Prefer HD-Player / main player process as primary PID.
            var primary = matchedProcesses
                .OrderByDescending(p => p.ProcessName.Equals("HD-Player", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(p => p.WorkingSetMb)
                .First();

            var allPids = matchedProcesses.Select(p => p.Pid).Distinct().ToList();
            var windowTitles = EnumerateWindowsForPids(allPids);
            var primaryTitle = !string.IsNullOrWhiteSpace(primary.MainWindowTitle)
                ? primary.MainWindowTitle
                : windowTitles.FirstOrDefault() ?? "—";

            var health = matchedProcesses.Any(p => !p.Responding)
                ? MsiHealthStatus.NotResponding
                : allPids.Count > 1 && matchedProcesses.Count(p => p.ProcessName.Equals("HD-Player", StringComparison.OrdinalIgnoreCase)) > 1
                    ? MsiHealthStatus.MultipleInstances
                    : MsiHealthStatus.Healthy;

            var (ffStatus, ffEvidence) = DetectFreeFire(matchedProcesses, windowTitles);

            var resolvedDir = !string.IsNullOrWhiteSpace(primary.ExecutablePath) && File.Exists(primary.ExecutablePath)
                ? Path.GetDirectoryName(primary.ExecutablePath) ?? discovered
                : discovered;

            return new MsiDetectionResult
            {
                IsRunning = true,
                PrimaryPid = primary.Pid,
                AllPids = allPids,
                ProcessName = primary.ProcessName,
                ExecutablePath = primary.ExecutablePath,
                ConfiguredInstallPath = configured,
                DiscoveredInstallPath = resolvedDir,
                WindowTitle = primaryTitle,
                HealthStatus = health,
                FreeFireStatus = ffStatus,
                FreeFireEvidence = ffEvidence,
                MemoryMb = Math.Round(primary.WorkingSetMb, 1),
                CpuTimeSeconds = Math.Round(primary.CpuTimeSeconds, 1),
                ThreadCount = primary.ThreadCount,
                ProcessPriority = primary.PriorityClass,
                CheckedAtUtc = DateTime.UtcNow
            };
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<string?> AutoDiscoverInstallPathAsync(CancellationToken cancellationToken = default)
        => Task.Run(AutoDiscoverInstallPathSync, cancellationToken);

    public bool ValidateInstallPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (File.Exists(path))
        {
            var name = Path.GetFileName(path);
            return CandidateExecutables.Any(c => c.Equals(name, StringComparison.OrdinalIgnoreCase));
        }

        if (Directory.Exists(path))
        {
            return CandidateExecutables.Any(c => File.Exists(Path.Combine(path, c)));
        }

        return false;
    }

    private string? AutoDiscoverInstallPathSync()
    {
        foreach (var regPath in new[]
        {
            @"SOFTWARE\BlueStacks_msi5",
            @"SOFTWARE\BlueStacks_msi2",
            @"SOFTWARE\WOW6432Node\BlueStacks_msi5",
            @"SOFTWARE\WOW6432Node\BlueStacks_msi2"
        })
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(regPath);
                var installDir = key?.GetValue("InstallDir")?.ToString();
                if (!string.IsNullOrWhiteSpace(installDir) && ValidateInstallPath(installDir))
                {
                    return installDir;
                }
            }
            catch
            {
                // Ignore inaccessible registry hives.
            }
        }

        foreach (var dir in DefaultInstallDirs)
        {
            if (ValidateInstallPath(dir))
            {
                return dir;
            }
        }

        return null;
    }

    private List<ProcessSnapshot> FindMsiProcesses(string configuredPath)
    {
        var results = new List<ProcessSnapshot>();
        var commandLines = QueryCommandLines();

        // Collect parent PIDs of primary matched emulator processes so direct child helpers are also tracked.
        var rootEmulatorPids = new HashSet<int>();
        foreach (var kv in commandLines)
        {
            var exe = kv.Value.ExecutablePath ?? string.Empty;
            var cmd = kv.Value.CommandLine ?? string.Empty;
            if (exe.Contains("BlueStacks_msi", StringComparison.OrdinalIgnoreCase) ||
                exe.Contains("MSI App Player", StringComparison.OrdinalIgnoreCase) ||
                cmd.Contains("HD-Player", StringComparison.OrdinalIgnoreCase) ||
                cmd.Contains("com.dts.freefire", StringComparison.OrdinalIgnoreCase))
            {
                rootEmulatorPids.Add(kv.Key);
            }
        }

        string? configuredExe = null;
        string? configuredDir = null;
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            if (File.Exists(configuredPath))
            {
                configuredExe = Path.GetFullPath(configuredPath);
                configuredDir = Path.GetDirectoryName(configuredExe);
            }
            else if (Directory.Exists(configuredPath))
            {
                configuredDir = Path.GetFullPath(configuredPath);
            }
        }

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                var name = proc.ProcessName;
                var cmdInfo = commandLines.GetValueOrDefault(proc.Id);
                string exePath = string.Empty;
                try { exePath = proc.MainModule?.FileName ?? string.Empty; } catch { }
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    exePath = cmdInfo.ExecutablePath ?? string.Empty;
                }

                bool nameMatch = KnownProcessNames.Any(k => name.Equals(k, StringComparison.OrdinalIgnoreCase));
                bool isDirectChild = cmdInfo.ParentPid.HasValue && rootEmulatorPids.Contains(cmdInfo.ParentPid.Value);
                bool pathMatch = !string.IsNullOrWhiteSpace(exePath) && (
                    exePath.Contains("BlueStacks_msi", StringComparison.OrdinalIgnoreCase) ||
                    exePath.Contains("MSI App Player", StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrWhiteSpace(configuredExe) && exePath.Equals(configuredExe, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(configuredDir) && exePath.StartsWith(configuredDir, StringComparison.OrdinalIgnoreCase)));

                if (!nameMatch && !pathMatch && !isDirectChild)
                {
                    continue;
                }

                // Match MSI / BlueStacks primary or child emulator workers cleanly.
                if (nameMatch || pathMatch || isDirectChild)
                {
                    bool responding = true;
                    double cpuSec = 0;
                    string priority = "Normal";
                    try { responding = proc.Responding; } catch { }
                    try { cpuSec = proc.TotalProcessorTime.TotalSeconds; } catch { }
                    try { priority = proc.PriorityClass.ToString(); } catch { }

                    results.Add(new ProcessSnapshot(
                        proc.Id,
                        name,
                        string.IsNullOrWhiteSpace(exePath) ? "(Protected / Elevation required for full path)" : exePath,
                        proc.MainWindowTitle ?? string.Empty,
                        cmdInfo.CommandLine ?? string.Empty,
                        proc.WorkingSet64 / (1024.0 * 1024.0),
                        cpuSec,
                        proc.Threads.Count,
                        responding,
                        priority));
                }
            }
            catch (Exception ex)
            {
                _logger.LogTrace(ex, "Skipped inaccessible process during MSI scan.");
            }
            finally
            {
                proc.Dispose();
            }
        }

        return results;
    }

    private static (FreeFireDetectionStatus Status, string Evidence) DetectFreeFire(
        IReadOnlyList<ProcessSnapshot> processes,
        IReadOnlyList<string> windowTitles)
    {
        foreach (var title in windowTitles.Concat(processes.Select(p => p.MainWindowTitle)))
        {
            if (string.IsNullOrWhiteSpace(title)) continue;

            if (title.Contains("Free Fire", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("FreeFire", StringComparison.OrdinalIgnoreCase))
            {
                return (FreeFireDetectionStatus.Detected, $"Matched active window title: \"{title}\"");
            }
        }

        foreach (var proc in processes)
        {
            if (proc.CommandLine.Contains("com.dts.freefireth", StringComparison.OrdinalIgnoreCase) ||
                proc.CommandLine.Contains("com.dts.freefiremax", StringComparison.OrdinalIgnoreCase) ||
                proc.CommandLine.Contains("Free Fire", StringComparison.OrdinalIgnoreCase))
            {
                return (FreeFireDetectionStatus.Detected, $"Matched process launch argument on PID {proc.Pid}");
            }
        }

        return (FreeFireDetectionStatus.NotDetected, "MSI running; Free Fire window or package argument not currently active");
    }

    private static Dictionary<int, (int? ParentPid, string? ExecutablePath, string? CommandLine)> QueryCommandLines()
    {
        var map = new Dictionary<int, (int?, string?, string?)>();
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT ProcessId, ParentProcessId, ExecutablePath, CommandLine FROM Win32_Process");
            foreach (var obj in searcher.Get())
            {
                if (obj["ProcessId"] is not null)
                {
                    var pid = Convert.ToInt32(obj["ProcessId"]);
                    int? parentPid = obj["ParentProcessId"] is not null ? Convert.ToInt32(obj["ParentProcessId"]) : null;
                    map[pid] = (parentPid, obj["ExecutablePath"]?.ToString(), obj["CommandLine"]?.ToString());
                }
            }
        }
        catch
        {
            // Fallback gracefully if WMI fails.
        }
        return map;
    }

    private static List<string> EnumerateWindowsForPids(IReadOnlyCollection<int> pids)
    {
        var titles = new List<string>();
        var pidSet = new HashSet<int>(pids);

        EnumWindows((hWnd, lParam) =>
        {
            if (!IsWindowVisible(hWnd))
            {
                return true;
            }

            _ = GetWindowThreadProcessId(hWnd, out var winPid);
            if (!pidSet.Contains((int)winPid))
            {
                return true;
            }

            var len = GetWindowTextLength(hWnd);
            if (len > 0)
            {
                var sb = new StringBuilder(len + 1);
                _ = GetWindowText(hWnd, sb, sb.Capacity);
                var text = sb.ToString().Trim();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    titles.Add(text);
                }
            }
            return true;
        }, IntPtr.Zero);

        return titles;
    }

    private sealed record ProcessSnapshot(
        int Pid,
        string ProcessName,
        string ExecutablePath,
        string MainWindowTitle,
        string CommandLine,
        double WorkingSetMb,
        double CpuTimeSeconds,
        int ThreadCount,
        bool Responding,
        string PriorityClass);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);
}
