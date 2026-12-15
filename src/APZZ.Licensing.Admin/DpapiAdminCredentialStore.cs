using System.Security.Cryptography;
using System.Text;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;

namespace APZZ.Licensing.Admin;

public sealed class DpapiAdminCredentialStore : ISecureAdminCredentialStore
{
    private const string CredentialPurpose = "APZZ-ADMIN-REMEMBER-ME-V1";
    private const string SessionPurpose = "APZZ-ADMIN-AUTOLOGIN-SESSION-V1";
    private const string HmacKeyPurpose = "APZZ-ADMIN-SESSION-HMAC-KEY-V1";

    private readonly string _credentialsPath;
    private readonly string _sessionPath;
    private readonly string _hmacKeyPath;

    public DpapiAdminCredentialStore(IAppPathProvider pathProvider)
    {
        var vaultDir = Path.Combine(pathProvider.AppDataDirectory, "AdminVault");
        _credentialsPath = Path.Combine(vaultDir, "remembered-admin.dpapi");
        _sessionPath = Path.Combine(vaultDir, "remembered-admin-session.dpapi");
        _hmacKeyPath = Path.Combine(vaultDir, "session-hmac.dpapi");
    }

    public void SaveCredentials(string username, string password, bool autoLoginEnabled)
    {
        var trimmed = (username ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || string.IsNullOrEmpty(password))
        {
            ClearCredentials();
            return;
        }

        DpapiSecretStorage.ProtectToFile(
            _credentialsPath,
            CredentialPurpose,
            new RememberedAdminCredentials(trimmed, password, autoLoginEnabled));
    }

    public RememberedAdminCredentials? LoadCredentials() =>
        DpapiSecretStorage.UnprotectFromFile<RememberedAdminCredentials>(_credentialsPath, CredentialPurpose);

    public void ClearCredentials()
    {
        DpapiSecretStorage.DeleteFile(_credentialsPath);
        DpapiSecretStorage.DeleteFile(_sessionPath);
    }

    public AdminAutoLoginSession CreateAndSaveSession(UserAccount admin, int lifetimeDays = 7)
    {
        var days = Math.Clamp(lifetimeDays, 1, 90);
        var now = DateTime.UtcNow;
        var tokenId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var expiresAtUtc = now.AddDays(days);
        var key = GetOrCreateHmacKey();
        var hmacHex = ComputeSessionHmac(key, tokenId, admin.Id, admin.Username, now, expiresAtUtc);

        var session = new AdminAutoLoginSession(tokenId, admin.Id, admin.Username, now, expiresAtUtc, hmacHex);
        DpapiSecretStorage.ProtectToFile(_sessionPath, SessionPurpose, session);
        return session;
    }

    public AdminAutoLoginSession? LoadSession() =>
        DpapiSecretStorage.UnprotectFromFile<AdminAutoLoginSession>(_sessionPath, SessionPurpose);

    public bool ValidateSessionToken(AdminAutoLoginSession session, DateTime? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(session.TokenId) ||
            session.AdminId <= 0 ||
            string.IsNullOrWhiteSpace(session.Username) ||
            string.IsNullOrWhiteSpace(session.HmacHex))
        {
            return false;
        }

        var now = (utcNow ?? DateTime.UtcNow).ToUniversalTime();
        var exp = session.ExpiresAtUtc.Kind == DateTimeKind.Utc ? session.ExpiresAtUtc : session.ExpiresAtUtc.ToUniversalTime();
        var issued = session.IssuedAtUtc.Kind == DateTimeKind.Utc ? session.IssuedAtUtc : session.IssuedAtUtc.ToUniversalTime();

        if (now >= exp || now < issued.AddMinutes(-5))
        {
            return false;
        }

        var storedKey = DpapiSecretStorage.UnprotectFromFile<string>(_hmacKeyPath, HmacKeyPurpose);
        if (string.IsNullOrWhiteSpace(storedKey))
        {
            return false;
        }

        try
        {
            var keyBytes = Convert.FromBase64String(storedKey);
            var expectedHex = ComputeSessionHmac(keyBytes, session.TokenId, session.AdminId, session.Username, issued, exp);
            var actualBytes = Convert.FromHexString(session.HmacHex);
            var expectedBytes = Convert.FromHexString(expectedHex);
            return actualBytes.Length == expectedBytes.Length &&
                   CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
        }
        catch
        {
            return false;
        }
    }

    public void ClearAutoLoginSession() => DpapiSecretStorage.DeleteFile(_sessionPath);

    private byte[] GetOrCreateHmacKey()
    {
        var existing = DpapiSecretStorage.UnprotectFromFile<string>(_hmacKeyPath, HmacKeyPurpose);
        if (!string.IsNullOrWhiteSpace(existing))
        {
            try { return Convert.FromBase64String(existing); } catch { }
        }

        var fresh = RandomNumberGenerator.GetBytes(32);
        DpapiSecretStorage.ProtectToFile(_hmacKeyPath, HmacKeyPurpose, Convert.ToBase64String(fresh));
        return fresh;
    }

    private static string ComputeSessionHmac(
        byte[] key,
        string tokenId,
        long adminId,
        string username,
        DateTime issuedAtUtc,
        DateTime expiresAtUtc)
    {
        var payload = $"{tokenId}|{adminId}|{username.Trim().ToUpperInvariant()}|{issuedAtUtc.Ticks}|{expiresAtUtc.Ticks}";
        var mac = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(mac);
    }
}
