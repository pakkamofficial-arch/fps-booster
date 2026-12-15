using System.Management;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using Microsoft.Win32;

namespace APZZ.Infrastructure.Services;

public sealed class SystemInfoService : ISystemInfoService
{
    private HardwareStaticInfo? _cachedInfo;
    private string? _cachedFingerprint;

    public HardwareStaticInfo GetStaticInfo()
    {
        if (_cachedInfo is not null)
        {
            return _cachedInfo with { IsAdministrator = IsAdministrator() };
        }

        var cpuName = QueryWmiFirst("SELECT Name FROM Win32_Processor", "Name") ?? "Windows x64 Processor";
        var gpuName = QueryWmiFirst("SELECT Name FROM Win32_VideoController", "Name") ?? "Standard Display Adapter";
        var (totalMb, _) = GetMemoryStatusMb();

        _cachedInfo = new HardwareStaticInfo
        {
            CpuName = cpuName.Trim(),
            LogicalCores = Environment.ProcessorCount,
            GpuName = gpuName.Trim(),
            TotalMemoryMb = totalMb,
            OsVersion = Environment.OSVersion.VersionString,
            MachineName = Environment.MachineName,
            IsAdministrator = IsAdministrator()
        };

        return _cachedInfo;
    }

    public bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public string GetMachineFingerprint()
    {
        if (!string.IsNullOrEmpty(_cachedFingerprint))
        {
            return _cachedFingerprint;
        }

        string machineGuid = string.Empty;
        try
        {
            using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                .OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            machineGuid = key?.GetValue("MachineGuid")?.ToString() ?? string.Empty;
        }
        catch
        {
            machineGuid = string.Empty;
        }

        // Stable multi-factor hardware binding (never MAC-only).
        var systemUuid = QueryWmiFirst("SELECT UUID FROM Win32_ComputerSystemProduct", "UUID") ?? string.Empty;
        var cpuId = QueryWmiFirst("SELECT ProcessorId FROM Win32_Processor", "ProcessorId") ?? string.Empty;
        var volumeSerial = QueryWmiFirst("SELECT VolumeSerialNumber FROM Win32_LogicalDisk WHERE DeviceID='C:'", "VolumeSerialNumber") ?? string.Empty;

        var raw = $"{machineGuid}|{systemUuid}|{cpuId}|{volumeSerial}|{Environment.MachineName}|{Environment.ProcessorCount}|APZZ-V2";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        var hex = Convert.ToHexString(hash);
        _cachedFingerprint = $"APZZ-DEV-{hex[..6]}-{hex[6..12]}-{hex[12..18]}-{hex[18..24]}";
        return _cachedFingerprint;
    }

    public static (double TotalMb, double AvailableMb) GetMemoryStatusMb()
    {
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref mem))
        {
            return (mem.ullTotalPhys / (1024.0 * 1024.0), mem.ullAvailPhys / (1024.0 * 1024.0));
        }

        return (0, 0);
    }

    private static string? QueryWmiFirst(string query, string property)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(query);
            foreach (var obj in searcher.Get())
            {
                var val = obj[property]?.ToString();
                if (!string.IsNullOrWhiteSpace(val))
                {
                    return val;
                }
            }
        }
        catch
        {
            // WMI may be unavailable in restricted contexts.
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}
