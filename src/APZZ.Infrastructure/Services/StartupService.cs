using APZZ.Core.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace APZZ.Infrastructure.Services;

public sealed class StartupService : IStartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "APZZUltimate";
    private readonly ILogger<StartupService> _logger;

    public StartupService(ILogger<StartupService> logger)
    {
        _logger = logger;
    }

    public bool IsStartWithWindowsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
            return key?.GetValue(ValueName) is string value && !string.IsNullOrWhiteSpace(value);
        }
        catch
        {
            return false;
        }
    }

    public void SetStartWithWindows(bool enabled, string executablePath)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true) ?? Registry.CurrentUser.CreateSubKey(RunKeyPath);
            if (enabled && !string.IsNullOrWhiteSpace(executablePath))
            {
                key?.SetValue(ValueName, $"\"{executablePath}\"");
            }
            else
            {
                key?.DeleteValue(ValueName, false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed updating Windows startup registration.");
        }
    }
}
