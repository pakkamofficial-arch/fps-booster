using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using APZZ.Infrastructure.Services;

namespace APZZ.Licensing;

/// <summary>
/// Shared Windows DPAPI (CurrentUser + machine/user-bound entropy) sealed storage helper.
/// Zero plaintext secrets are ever persisted to disk, SQLite, configuration files, or logs.
/// </summary>
public static class DpapiSecretStorage
{
    public static void ProtectToFile<T>(string filePath, string purpose, T value)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
            SecurityAclHelper.RestrictDirectoryToCurrentUser(dir);
        }

        var jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value));
        var protectedBytes = ProtectedData.Protect(jsonBytes, BuildEntropy(purpose), DataProtectionScope.CurrentUser);
        Array.Clear(jsonBytes, 0, jsonBytes.Length);

        File.WriteAllBytes(filePath, protectedBytes);
        SecurityAclHelper.RestrictFileToCurrentUser(filePath);
    }

    public static T? UnprotectFromFile<T>(string filePath, string purpose) where T : class
    {
        if (!File.Exists(filePath)) return null;

        try
        {
            var protectedBytes = File.ReadAllBytes(filePath);
            var jsonBytes = ProtectedData.Unprotect(protectedBytes, BuildEntropy(purpose), DataProtectionScope.CurrentUser);
            try
            {
                return JsonSerializer.Deserialize<T>(jsonBytes);
            }
            finally
            {
                Array.Clear(jsonBytes, 0, jsonBytes.Length);
            }
        }
        catch
        {
            return null;
        }
    }

    public static void DeleteFile(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch { }
    }

    private static byte[] BuildEntropy(string purpose)
    {
        var binding = $"{Environment.MachineName}|{Environment.UserDomainName}\\{Environment.UserName}|{purpose}";
        return SHA256.HashData(Encoding.UTF8.GetBytes(binding));
    }
}

public sealed class DpapiLicenseKeyStore : ISecureLicenseKeyStore
{
    private const string KeyPurpose = "APZZ-REMEMBER-LICENSE-KEY-V1";
    private const string CachePurpose = "APZZ-ACTIVATION-CACHE-V1";
    private readonly string _keyFilePath;
    private readonly string _cacheFilePath;

    public DpapiLicenseKeyStore(IAppPathProvider pathProvider)
    {
        _keyFilePath = Path.Combine(pathProvider.AppDataDirectory, "remembered-license.dpapi");
        _cacheFilePath = Path.Combine(pathProvider.AppDataDirectory, "activated-license.dpapi");
    }

    public void SaveLicenseKey(string licenseKey)
    {
        var normalized = (licenseKey ?? string.Empty).Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            ClearSavedLicenseKey();
            return;
        }

        DpapiSecretStorage.ProtectToFile(_keyFilePath, KeyPurpose, new SavedKeyEnvelope(normalized));
    }

    public string? LoadSavedLicenseKey() =>
        DpapiSecretStorage.UnprotectFromFile<SavedKeyEnvelope>(_keyFilePath, KeyPurpose)?.Key;

    public void ClearSavedLicenseKey() => DpapiSecretStorage.DeleteFile(_keyFilePath);

    public void SaveActivationCache(SealedCustomerActivationCache cache)
    {
        DpapiSecretStorage.ProtectToFile(_cacheFilePath, CachePurpose, cache);
    }

    public SealedCustomerActivationCache? LoadActivationCache() =>
        DpapiSecretStorage.UnprotectFromFile<SealedCustomerActivationCache>(_cacheFilePath, CachePurpose);

    public void ClearActivationCache() => DpapiSecretStorage.DeleteFile(_cacheFilePath);

    private sealed record SavedKeyEnvelope(string Key);
}
