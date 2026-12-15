using System.Diagnostics;
using APZZ.Core.Models;

namespace APZZ.Optimization;

public static class SafeSystemHygiene
{
    private static readonly HashSet<string> ProtectedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "Memory Compression", "smss", "csrss", "wininit",
        "services", "lsass", "svchost", "dwm", "explorer", "winlogon", "fontdrvhost",
        "audiodg", "conhost", "sihost", "taskhostw", "RuntimeBroker", "SearchIndexer",
        "SearchHost", "StartMenuExperienceHost", "ShellExperienceHost", "ctfmon",
        "MsMpEng", "NisSrv", "SecurityHealthService", "SecurityHealthSystray",
        "wuauclt", "UsoClient", "TrustedInstaller", "TiWorker", "WaaSMedicAgent",
        "wlanext", "RtkAudUService64", "hidserv", "TabTip", "TextInputHost",
        "spoolsv", "WmiPrvSE", "dllhost", "msiexec", "smartscreen",
        "APZZ.Desktop", "APZZUltimate", "APZZAdminConsole", "dotnet", "presentmon",
        "HD-Player", "MSI App Player", "Bluestacks", "BstkSVC", "HD-MultiInstanceManager",
        "HD-Adb", "dnplayer", "LdVBoxHeadless", "MEmu", "MEmuHeadless", "Nox", "NoxVMHandle",
        // Streaming, recording & communication apps protected from disruption
        "obs64", "obs32", "obs", "Streamlabs OBS", "XSplit.Core", "NVIDIA Broadcast",
        "Discord", "DiscordPTB", "DiscordCanary", "TeamSpeak", "ts3client_win64",
        "Zoom", "Teams", "ms-teams", "Skype", "voicemeeter", "voicemeeterpro", "Medal"
    };

    public static bool IsProtectedProcess(string processName) =>
        !string.IsNullOrWhiteSpace(processName) && ProtectedProcessNames.Contains(processName);

    private static readonly string[] ExcludedPathSegments =
    {
        "bluestacks", "msi", "freefire", "free fire", "apzzultimate", "documents"
    };

    public static List<BackgroundProcessCandidate> FindResourceHeavyUserApps(int? msiPid)
    {
        var currentPid = Environment.ProcessId;
        var results = new List<BackgroundProcessCandidate>();

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id <= 4 || proc.Id == currentPid || proc.Id == msiPid)
                {
                    continue;
                }

                if (ProtectedProcessNames.Contains(proc.ProcessName))
                {
                    continue;
                }

                // Only surface user-facing windowed applications (never headless OS services).
                if (proc.MainWindowHandle == IntPtr.Zero)
                {
                    continue;
                }

                double wsMb = proc.WorkingSet64 / (1024.0 * 1024.0);
                if (wsMb < 160)
                {
                    continue;
                }

                double cpuSec = 0;
                try { cpuSec = proc.TotalProcessorTime.TotalSeconds; } catch { }

                results.Add(new BackgroundProcessCandidate
                {
                    Pid = proc.Id,
                    ProcessName = proc.ProcessName,
                    WorkingSetMb = Math.Round(wsMb, 1),
                    CpuTimeSeconds = Math.Round(cpuSec, 1),
                    Reason = $"Using {wsMb:0.0} MB RAM (windowed user application)",
                    IsSelectedToClose = false
                });
            }
            catch
            {
                // Skip protected or exited processes.
            }
            finally
            {
                proc.Dispose();
            }
        }

        return results.OrderByDescending(x => x.WorkingSetMb).Take(10).ToList();
    }

    public static (int FilesRemoved, double MegabytesFreed, int SkippedInUse) CleanEligibleUserTempFiles(CancellationToken cancellationToken)
    {
        var tempRoot = Path.GetTempPath();
        if (string.IsNullOrWhiteSpace(tempRoot) || !Directory.Exists(tempRoot))
        {
            return (0, 0, 0);
        }

        int removed = 0;
        int skipped = 0;
        long bytesFreed = 0;

        try
        {
            foreach (var file in Directory.EnumerateFiles(tempRoot, "*", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (IsExcludedPath(file))
                {
                    skipped++;
                    continue;
                }

                try
                {
                    var info = new FileInfo(file);
                    // Only remove stale user temp files older than 30 minutes to avoid touching active work.
                    if ((DateTime.UtcNow - info.LastWriteTimeUtc).TotalMinutes < 30)
                    {
                        skipped++;
                        continue;
                    }

                    long size = info.Length;
                    info.Delete();
                    removed++;
                    bytesFreed += size;
                }
                catch
                {
                    // File in use or access denied — skip safely.
                    skipped++;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Top-level temp enumeration failed safely.
        }

        return (removed, Math.Round(bytesFreed / (1024.0 * 1024.0), 2), skipped);
    }

    public static bool TryGracefullyCloseUserApp(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (ProtectedProcessNames.Contains(proc.ProcessName) || proc.Id <= 4 || proc.Id == Environment.ProcessId)
            {
                return false;
            }

            if (proc.CloseMainWindow())
            {
                proc.WaitForExit(1500);
                return proc.HasExited;
            }
        }
        catch
        {
            // Process exited or access denied.
        }
        return false;
    }

    public static bool IsExcludedPath(string fullPath)
    {
        return ExcludedPathSegments.Any(seg => fullPath.Contains(seg, StringComparison.OrdinalIgnoreCase));
    }
}
