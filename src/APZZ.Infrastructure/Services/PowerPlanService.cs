using System.Diagnostics;
using System.Text.RegularExpressions;
using APZZ.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace APZZ.Infrastructure.Services;

public sealed class PowerPlanService : IPowerPlanService
{
    public const string BalancedGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";
    public const string HighPerformanceGuid = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
    public const string UltimatePerformanceGuid = "e9a42b02-d5df-448d-aa00-03f14749eb61";

    private static readonly Regex GuidRegex = new(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.Compiled);
    private readonly ILogger<PowerPlanService> _logger;

    public PowerPlanService(ILogger<PowerPlanService> logger)
    {
        _logger = logger;
    }

    public string GetActivePowerPlanGuid()
    {
        var output = RunPowerCfg("/getactivescheme");
        var match = GuidRegex.Match(output);
        return match.Success ? match.Value : BalancedGuid;
    }

    public string GetActivePowerPlanName()
    {
        var output = RunPowerCfg("/getactivescheme");
        var start = output.IndexOf('(');
        var end = output.LastIndexOf(')');
        if (start >= 0 && end > start)
        {
            return output[(start + 1)..end].Trim();
        }
        return "Balanced";
    }

    public bool IsSchemeAvailable(string schemeGuid)
    {
        if (string.IsNullOrWhiteSpace(schemeGuid) || !GuidRegex.IsMatch(schemeGuid))
        {
            return false;
        }

        var list = RunPowerCfg("/list");
        return list.Contains(schemeGuid, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<(bool Success, string Message)> SetPowerPlanAsync(string schemeGuid, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(schemeGuid) || !GuidRegex.IsMatch(schemeGuid))
        {
            return (false, "Invalid power scheme GUID.");
        }

        return await Task.Run(() =>
        {
            try
            {
                var psi = new ProcessStartInfo("powercfg", $"/setactive {schemeGuid}")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var proc = Process.Start(psi);
                if (proc is null)
                {
                    return (false, "Unable to invoke powercfg.");
                }

                var stdErr = proc.StandardError.ReadToEnd();
                proc.WaitForExit(3000);
                if (proc.ExitCode == 0)
                {
                    return (true, $"Power plan set to {GetActivePowerPlanName()}");
                }

                _logger.LogWarning("powercfg exited with {Code}: {Error}", proc.ExitCode, stdErr);
                return (false, string.IsNullOrWhiteSpace(stdErr) ? $"powercfg exited with code {proc.ExitCode}" : stdErr.Trim());
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to change Windows power plan.");
                return (false, ex.Message);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private static string RunPowerCfg(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("powercfg", args)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return string.Empty;
            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(3000);
            return output;
        }
        catch
        {
            return string.Empty;
        }
    }
}
