using System.Text.Json;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;

namespace APZZ.Licensing;

public static class CustomerClientConfigLoader
{
    public const string ConfigFileName = "apzz-client.json";
    public const string EnvApiUrlVariable = "APZZ_LICENSING_API_URL";
    public const string EnvGraceHoursVariable = "APZZ_OFFLINE_GRACE_HOURS";
    public const string DefaultProductionApiUrl = "https://fps-booster.onrender.com";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static CustomerClientConfig Load(IAppPathProvider? pathProvider = null)
    {
        var baseUrl = DefaultProductionApiUrl;
        var graceHours = 72;

        TryReadFromFile(Path.Combine(AppContext.BaseDirectory, ConfigFileName), ref baseUrl, ref graceHours);

        if (pathProvider is not null)
        {
            TryReadFromFile(Path.Combine(pathProvider.AppDataDirectory, ConfigFileName), ref baseUrl, ref graceHours);
        }

        var envUrl = Environment.GetEnvironmentVariable(EnvApiUrlVariable);
        if (!string.IsNullOrWhiteSpace(envUrl) && IsConfiguredEndpoint(envUrl.Trim()))
        {
            baseUrl = envUrl.Trim();
        }

        var envGrace = Environment.GetEnvironmentVariable(EnvGraceHoursVariable);
        if (!string.IsNullOrWhiteSpace(envGrace) && int.TryParse(envGrace.Trim(), out var parsedHours) && parsedHours > 0)
        {
            graceHours = parsedHours;
        }

        return new CustomerClientConfig
        {
            LicensingApiBaseUrl = NormalizeBaseUrl(baseUrl),
            OfflineGraceHours = Math.Clamp(graceHours, 1, 720)
        };
    }

    public static bool IsConfiguredEndpoint(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return false;
        if (uri.Host.EndsWith(".example", StringComparison.OrdinalIgnoreCase)) return false;
        if (uri.Host.Contains("REPLACE_WITH", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private static void TryReadFromFile(string path, ref string baseUrl, ref int graceHours)
    {
        try
        {
            if (!File.Exists(path)) return;
            var json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize<CustomerClientConfig>(json, JsonOptions);
            if (parsed is null) return;
            if (IsConfiguredEndpoint(parsed.LicensingApiBaseUrl))
            {
                baseUrl = parsed.LicensingApiBaseUrl.Trim();
            }
            if (parsed.OfflineGraceHours > 0)
            {
                graceHours = parsed.OfflineGraceHours;
            }
        }
        catch
        {
            // Ignore malformed optional override; default production URL remains active.
        }
    }

    private static string NormalizeBaseUrl(string? url)
        => string.IsNullOrWhiteSpace(url) ? string.Empty : url.Trim().TrimEnd('/');
}
