using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;

namespace APZZ.Licensing.Admin;

public interface IAdminCentralServerConfigStore
{
    AdminCentralServerConfig Load();
    void Save(AdminCentralServerConfig config);
    void Clear();
}

/// <summary>
/// DPAPI-protected store for Admin Console Central Licensing Server URL &amp; Bearer API token.
/// Keeps admin credentials out of SQLite, logs, and customer distributions.
/// </summary>
public sealed class AdminCentralServerConfigStore : IAdminCentralServerConfigStore
{
    public const string EnvUrlVariable = "APZZ_LICENSING_API_URL";
    public const string EnvTokenVariable = "APZZ_ADMIN_API_TOKEN";

    private readonly string _vaultFilePath;

    public AdminCentralServerConfigStore(IAppPathProvider pathProvider)
    {
        var vaultDir = Path.Combine(pathProvider.AppDataDirectory, "AdminVault");
        Directory.CreateDirectory(vaultDir);
        _vaultFilePath = Path.Combine(vaultDir, "central-api.dpapi");
    }

    public AdminCentralServerConfig Load()
    {
        var url = string.Empty;
        var token = string.Empty;

        try
        {
            if (File.Exists(_vaultFilePath))
            {
                var protectedBytes = File.ReadAllBytes(_vaultFilePath);
                var clearBytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
                var parsed = JsonSerializer.Deserialize<AdminCentralServerConfig>(Encoding.UTF8.GetString(clearBytes));
                if (parsed is not null)
                {
                    url = (parsed.ServerBaseUrl ?? string.Empty).Trim().TrimEnd('/');
                    token = (parsed.AdminApiToken ?? string.Empty).Trim();
                }
            }
        }
        catch
        {
            // Ignore unreadable vault; environment variables or fresh Settings entry will apply.
        }

        var envUrl = Environment.GetEnvironmentVariable(EnvUrlVariable);
        if (!string.IsNullOrWhiteSpace(envUrl))
        {
            url = envUrl.Trim().TrimEnd('/');
        }

        var envToken = Environment.GetEnvironmentVariable(EnvTokenVariable);
        if (!string.IsNullOrWhiteSpace(envToken))
        {
            token = envToken.Trim();
        }

        return new AdminCentralServerConfig(url, token);
    }

    public void Save(AdminCentralServerConfig config)
    {
        var clean = new AdminCentralServerConfig(
            (config.ServerBaseUrl ?? string.Empty).Trim().TrimEnd('/'),
            (config.AdminApiToken ?? string.Empty).Trim());

        var json = JsonSerializer.Serialize(clean);
        var clearBytes = Encoding.UTF8.GetBytes(json);
        var protectedBytes = ProtectedData.Protect(clearBytes, null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(_vaultFilePath, protectedBytes);
    }

    public void Clear()
    {
        if (File.Exists(_vaultFilePath))
        {
            File.Delete(_vaultFilePath);
        }
    }
}
