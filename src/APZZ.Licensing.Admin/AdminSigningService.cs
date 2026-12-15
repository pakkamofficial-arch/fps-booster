using System.Security.Cryptography;
using System.Text;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using APZZ.Infrastructure.Services;
using APZZ.Licensing;
using Microsoft.Extensions.Logging;

namespace APZZ.Licensing.Admin;

/// <summary>
/// Admin-only asymmetric ECDSA P-256 signing authority.
/// Isolated in APZZ.Licensing.Admin (never linked into the customer APZZUltimate.exe).
/// Private key is protected by Windows DPAPI (CurrentUser) and user-only NTFS ACLs.
/// </summary>
public sealed class AdminSigningService : IAdminSigningService
{
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("APZZ-ADMIN-VAULT-P256-V1");

    private readonly string _vaultDir;
    private readonly string _privateKeyVaultPath;
    private readonly string _publicKeyTrustPath;
    private readonly ILogger<AdminSigningService> _logger;

    public AdminSigningService(IAppPathProvider pathProvider, ILogger<AdminSigningService> logger)
    {
        _logger = logger;
        _vaultDir = Path.Combine(pathProvider.AppDataDirectory, "AdminVault");
        _privateKeyVaultPath = Path.Combine(_vaultDir, "apzz-admin-signing.dpapi");
        _publicKeyTrustPath = Path.Combine(pathProvider.AppDataDirectory, "trusted-authority.pub.pem");
    }

    public bool IsSigningKeyProvisioned => File.Exists(_privateKeyVaultPath) && File.Exists(_publicKeyTrustPath);

    public string PublicKeyPem => File.Exists(_publicKeyTrustPath) ? File.ReadAllText(_publicKeyTrustPath) : string.Empty;

    public string PublicKeyThumbprint => string.IsNullOrWhiteSpace(PublicKeyPem)
        ? "UNPROVISIONED"
        : CustomerLicenseVerifier.ComputeThumbprint(PublicKeyPem);

    public async Task InitializeSigningKeyVaultAsync(CancellationToken cancellationToken = default)
    {
        if (IsSigningKeyProvisioned)
        {
            return;
        }

        Directory.CreateDirectory(_vaultDir);
        SecurityAclHelper.RestrictDirectoryToCurrentUser(_vaultDir);

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var privatePkcs8 = ecdsa.ExportPkcs8PrivateKey();
        var publicPem = ecdsa.ExportSubjectPublicKeyInfoPem();

        var protectedBytes = ProtectedData.Protect(privatePkcs8, DpapiEntropy, DataProtectionScope.CurrentUser);
        Array.Clear(privatePkcs8, 0, privatePkcs8.Length);

        await File.WriteAllBytesAsync(_privateKeyVaultPath, protectedBytes, cancellationToken).ConfigureAwait(false);
        SecurityAclHelper.RestrictFileToCurrentUser(_privateKeyVaultPath);

        await File.WriteAllTextAsync(_publicKeyTrustPath, publicPem, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Initialized DPAPI-protected ECDSA P-256 admin signing vault.");
    }

    public SignedLicenseDocument SignLicensePayload(LicensePayload payload)
    {
        if (!File.Exists(_privateKeyVaultPath))
        {
            throw new InvalidOperationException("Admin signing key vault has not been provisioned.");
        }

        var protectedBytes = File.ReadAllBytes(_privateKeyVaultPath);
        var privatePkcs8 = ProtectedData.Unprotect(protectedBytes, DpapiEntropy, DataProtectionScope.CurrentUser);
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportPkcs8PrivateKey(privatePkcs8, out _);

            var enrichedPayload = payload with { IssuerKeyThumbprint = PublicKeyThumbprint };
            var canonicalBytes = CustomerLicenseVerifier.CanonicalizePayload(enrichedPayload);
            var signature = ecdsa.SignData(canonicalBytes, HashAlgorithmName.SHA256);

            return new SignedLicenseDocument
            {
                Payload = enrichedPayload,
                SignatureBase64 = Convert.ToBase64String(signature)
            };
        }
        finally
        {
            Array.Clear(privatePkcs8, 0, privatePkcs8.Length);
        }
    }
}
