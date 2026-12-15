using System.Security.Cryptography;
using APZZ.Core.Enums;

namespace APZZ.Core.Models;

public static class AuthorizedAdmins
{
    public static readonly IReadOnlyList<(string AdminId, string Title, UserRole Role, AdminPermission Permissions)> Definitions =
    [
        ("APZZ-ADMIN-01", "Primary Administrator", UserRole.Administrator, AdminPermission.All),
        ("APZZ-ADMIN-02", "License Operations Administrator", UserRole.Administrator, AdminPermission.ViewLicenses | AdminPermission.IssueLicense | AdminPermission.SuspendOrRevokeLicense | AdminPermission.ExportImportLicense | AdminPermission.ViewAuditLogs | AdminPermission.ControlledRecovery | AdminPermission.ManageExpiry),
        ("APZZ-ADMIN-03", "Customer Activation Administrator", UserRole.Administrator, AdminPermission.ViewLicenses | AdminPermission.IssueLicense | AdminPermission.SuspendOrRevokeLicense | AdminPermission.ExportImportLicense | AdminPermission.ViewAuditLogs | AdminPermission.ControlledRecovery | AdminPermission.ManageExpiry),
        ("APZZ-ADMIN-04", "Revocation & Support Administrator", UserRole.Administrator, AdminPermission.ViewLicenses | AdminPermission.IssueLicense | AdminPermission.SuspendOrRevokeLicense | AdminPermission.ExportImportLicense | AdminPermission.ViewAuditLogs | AdminPermission.ControlledRecovery | AdminPermission.ManageExpiry),
        ("APZZ-ADMIN-05", "Device Audit & License Administrator", UserRole.Administrator, AdminPermission.ViewLicenses | AdminPermission.IssueLicense | AdminPermission.SuspendOrRevokeLicense | AdminPermission.ExportImportLicense | AdminPermission.ViewAuditLogs | AdminPermission.ManageExpiry)
    ];

    public static bool IsAuthorizedAdminId(string? username) =>
        !string.IsNullOrWhiteSpace(username) &&
        Definitions.Any(d => d.AdminId.Equals(username.Trim(), StringComparison.OrdinalIgnoreCase));
}

public static class LicenseKeyGenerator
{
    // Unambiguous 24 uppercase English letters (excludes I and O to avoid confusion with 1 and 0).
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ";

    public static string GenerateFiveLetterKey()
    {
        Span<char> chars = stackalloc char[5];
        for (int i = 0; i < 5; i++)
        {
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        }
        return new string(chars);
    }

    public static bool IsValidFiveLetterFormat(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return false;
        var trimmed = NormalizeKey(input);
        if (trimmed.Length != 5) return false;
        foreach (var ch in trimmed)
        {
            if (ch is < 'A' or > 'Z') return false;
        }
        return true;
    }

    public static string NormalizeKey(string? input) => (input ?? string.Empty).Trim().ToUpperInvariant();

    public static string GetValidityDisplay(SubscriptionType type) => type switch
    {
        SubscriptionType.Days1 => "1 Day",
        SubscriptionType.Days30 => "30 Days",
        SubscriptionType.Days90 => "90 Days",
        SubscriptionType.Days180 => "180 Days",
        SubscriptionType.Days365 => "365 Days",
        SubscriptionType.Lifetime => "Lifetime",
        SubscriptionType.Custom => "Custom",
        _ => type.ToString()
    };
}

public static class SubscriptionValidityCalculator
{
    public static (bool IsValid, DateTime? ExpiresAtUtc, string Error) CalculateExpiryUtc(
        DateTime issuedAtUtc,
        SubscriptionType subscriptionType,
        DateTime? customExpiryUtc = null)
    {
        var issuedUtc = DateTime.SpecifyKind(issuedAtUtc, DateTimeKind.Utc);
        return subscriptionType switch
        {
            SubscriptionType.Days1 => (true, issuedUtc.AddDays(1), string.Empty),
            SubscriptionType.Days30 => (true, issuedUtc.AddDays(30), string.Empty),
            SubscriptionType.Days90 => (true, issuedUtc.AddDays(90), string.Empty),
            SubscriptionType.Days180 => (true, issuedUtc.AddDays(180), string.Empty),
            SubscriptionType.Days365 => (true, issuedUtc.AddDays(365), string.Empty),
            SubscriptionType.Lifetime => (true, null, string.Empty),
            SubscriptionType.Custom => ValidateCustomExpiry(issuedUtc, customExpiryUtc),
            _ => (false, null, $"Unsupported subscription type: {subscriptionType}.")
        };
    }

    public static bool IsExpired(DateTime? expiresAtUtc, DateTime utcNow)
    {
        if (!expiresAtUtc.HasValue) return false;
        var expUtc = expiresAtUtc.Value.Kind == DateTimeKind.Utc ? expiresAtUtc.Value : expiresAtUtc.Value.ToUniversalTime();
        var nowUtc = utcNow.Kind == DateTimeKind.Utc ? utcNow : utcNow.ToUniversalTime();
        return nowUtc >= expUtc;
    }

    private static (bool, DateTime?, string) ValidateCustomExpiry(DateTime issuedUtc, DateTime? customExpiryUtc)
    {
        if (!customExpiryUtc.HasValue)
        {
            return (false, null, "Custom subscription requires an explicit UTC expiration date.");
        }

        var expUtc = customExpiryUtc.Value.Kind == DateTimeKind.Utc
            ? customExpiryUtc.Value
            : customExpiryUtc.Value.ToUniversalTime();

        if (expUtc <= issuedUtc)
        {
            return (false, null, "Custom expiration timestamp must be strictly in the future relative to issuance.");
        }

        return (true, expUtc, string.Empty);
    }
}

public sealed record AdminRolePreset(string Name, UserRole Role, AdminPermission Permissions);

public static class AdminSecurityPolicy
{
    public const int MinimumUsernameLength = 3;
    public const int MaximumUsernameLength = 32;
    public const int MinimumPasswordLength = 8;
    public const int MaxFailedLoginAttempts = 5;
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);

    public static readonly IReadOnlyList<AdminRolePreset> RolePresets =
    [
        new("Senior License Administrator", UserRole.Administrator, AdminPermission.ViewLicenses | AdminPermission.IssueLicense | AdminPermission.SuspendOrRevokeLicense | AdminPermission.ExportImportLicense | AdminPermission.ViewAuditLogs | AdminPermission.ControlledRecovery | AdminPermission.ManageExpiry),
        new("Operations License Administrator", UserRole.Administrator, AdminPermission.ViewLicenses | AdminPermission.IssueLicense | AdminPermission.ExportImportLicense | AdminPermission.ViewAuditLogs | AdminPermission.ManageExpiry),
        new("Recovery & Support Administrator", UserRole.Administrator, AdminPermission.ViewLicenses | AdminPermission.ExportImportLicense | AdminPermission.ControlledRecovery | AdminPermission.ViewAuditLogs),
        new("Compliance & Audit Administrator (Read-Only)", UserRole.Operator, AdminPermission.ViewLicenses | AdminPermission.ViewAuditLogs),
        new("Delegated Admin Manager", UserRole.Administrator, AdminPermission.All)
    ];

    public static (bool IsValid, string Error) ValidateUsername(string? username)
    {
        var trimmed = (username ?? string.Empty).Trim();
        if (trimmed.Length < MinimumUsernameLength || trimmed.Length > MaximumUsernameLength)
        {
            return (false, $"Username must be between {MinimumUsernameLength} and {MaximumUsernameLength} characters.");
        }

        if (!char.IsLetterOrDigit(trimmed[0]))
        {
            return (false, "Username must start with a letter or number.");
        }

        foreach (var ch in trimmed)
        {
            if (!(char.IsLetterOrDigit(ch) || ch == '.' || ch == '_' || ch == '-'))
            {
                return (false, "Username may contain only letters, numbers, '.', '_', or '-'.");
            }
        }

        return (true, string.Empty);
    }

    public static (bool IsValid, string Error) ValidatePasswordComplexity(string? password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinimumPasswordLength)
        {
            return (false, $"Password must be at least {MinimumPasswordLength} characters long.");
        }

        bool hasUpper = false, hasLower = false, hasDigit = false, hasSpecial = false;
        foreach (var ch in password)
        {
            if (char.IsControl(ch))
            {
                return (false, "Password cannot contain control characters.");
            }
            if (char.IsUpper(ch)) hasUpper = true;
            else if (char.IsLower(ch)) hasLower = true;
            else if (char.IsDigit(ch)) hasDigit = true;
            else if (!char.IsWhiteSpace(ch)) hasSpecial = true;
        }

        var missing = new List<string>();
        if (!hasUpper) missing.Add("an uppercase letter");
        if (!hasLower) missing.Add("a lowercase letter");
        if (!hasDigit) missing.Add("a number");
        if (!hasSpecial) missing.Add("a special character");

        return missing.Count == 0
            ? (true, string.Empty)
            : (false, $"Password must include {string.Join(", ", missing)}.");
    }
}

public sealed record AdminProvisioningEntry(string AdminId, string Password);

public sealed record LicenseRequestDocument
{
    public string RequestId { get; init; } = Guid.NewGuid().ToString("N").ToUpperInvariant();
    public string CustomerIdentifier { get; init; } = string.Empty;
    public string DeviceFingerprint { get; init; } = string.Empty;
    public SubscriptionType RequestedSubscription { get; init; } = SubscriptionType.Days365;
    public DateTime? RequestedCustomExpiryUtc { get; init; }
    public bool IsRecoveryRequest { get; init; }
    public string PreviousLicenseId { get; init; } = string.Empty;
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
    public string AppVersion { get; init; } = "1.0.0";
}

public sealed record LicensePayload
{
    public string LicenseId { get; init; } = string.Empty;
    public string LicenseKey { get; init; } = string.Empty;
    public string CustomerIdentifier { get; init; } = string.Empty;
    public string DeviceFingerprint { get; init; } = string.Empty;
    public DateTime IssuedAtUtc { get; init; }
    public DateTime? ExpiresAtUtc { get; init; }
    public SubscriptionType SubscriptionType { get; init; } = SubscriptionType.Days365;
    public LicenseStatus Status { get; init; } = LicenseStatus.Activated;
    public string IssuedByAdminId { get; init; } = string.Empty;
    public string IssuerKeyThumbprint { get; init; } = string.Empty;
}

public sealed record SignedLicenseDocument
{
    public LicensePayload Payload { get; init; } = new();
    public string? CanonicalPayloadJson { get; init; }
    public string SignatureBase64 { get; init; } = string.Empty;
}

public sealed record IssuedLicenseRecord
{
    public long Id { get; init; }
    public string LicenseId { get; init; } = string.Empty;
    public string LicenseKey { get; init; } = string.Empty;
    public string CustomerIdentifier { get; init; } = string.Empty;
    public string DeviceFingerprint { get; init; } = string.Empty;
    public DateTime IssuedAtUtc { get; init; }
    public DateTime? ExpiresAtUtc { get; init; }
    public SubscriptionType SubscriptionType { get; init; }
    public LicenseStatus Status { get; init; }
    public string IssuedByAdminId { get; init; } = string.Empty;
    public string SignedDocumentJson { get; init; } = string.Empty;
    public DateTime UpdatedAtUtc { get; init; }
    public DateTime? ActivatedAtUtc { get; init; }
    public DateTime? LastValidatedUtc { get; init; }
    public string RevokedBy { get; init; } = string.Empty;
    public DateTime? RevokedAtUtc { get; init; }
    public string RevocationReason { get; init; } = string.Empty;

    public LicenseStatus EffectiveStatus =>
        Status == LicenseStatus.Revoked ? LicenseStatus.Revoked :
        Status == LicenseStatus.Suspended ? LicenseStatus.Suspended :
        SubscriptionValidityCalculator.IsExpired(ExpiresAtUtc, DateTime.UtcNow) ? LicenseStatus.Expired :
        Status;

    public string ValidityDisplay => LicenseKeyGenerator.GetValidityDisplay(SubscriptionType);

    public string StatusDisplay => EffectiveStatus switch
    {
        LicenseStatus.Activated => "Active",
        LicenseStatus.Unused => "Unused",
        LicenseStatus.Expired => "Expired",
        LicenseStatus.Revoked => "Revoked",
        LicenseStatus.Suspended => "Suspended",
        _ => EffectiveStatus.ToString()
    };

    public string DeviceDisplay => string.IsNullOrWhiteSpace(DeviceFingerprint)
        ? "Unbound (Unused)"
        : string.IsNullOrWhiteSpace(CustomerIdentifier) || CustomerIdentifier == "Pending Activation"
            ? DeviceFingerprint
            : $"{CustomerIdentifier} ({DeviceFingerprint})";

    public string ExpiryDisplay => ExpiresAtUtc.HasValue
        ? ExpiresAtUtc.Value.ToString("yyyy-MM-dd HH:mm") + " UTC"
        : "Lifetime";

    public bool CanRevoke => EffectiveStatus != LicenseStatus.Revoked;
    public bool CanResetDevice => !string.IsNullOrWhiteSpace(DeviceFingerprint) && EffectiveStatus != LicenseStatus.Revoked;
}

public sealed record RememberedAdminCredentials(string Username, string Password, bool AutoLoginEnabled);

public sealed record AdminAutoLoginSession(
    string TokenId,
    long AdminId,
    string Username,
    DateTime IssuedAtUtc,
    DateTime ExpiresAtUtc,
    string HmacHex);

public sealed record AdminDashboardMetrics
{
    public int TotalLicenses { get; init; }
    public int ActiveLicenses { get; init; }
    public int UnusedLicenses { get; init; }
    public int ExpiredLicenses { get; init; }
    public int RevokedLicenses { get; init; }
    public int TotalActivatedDevices { get; init; }
}

public sealed record DeviceActivationRecord
{
    public long Id { get; init; }
    public string LicenseId { get; init; } = string.Empty;
    public string DeviceFingerprint { get; init; } = string.Empty;
    public DateTime ActivatedAtUtc { get; init; }
    public DateTime LastValidatedUtc { get; init; }
    public DateTime LastObservedUtc { get; init; }
    public LicenseStatus Status { get; init; }
    public string ValidationMessage { get; init; } = string.Empty;
}

public sealed record LicenseValidationResult
{
    public bool IsValid { get; init; }
    public LicenseStatus Status { get; init; } = LicenseStatus.Unlicensed;
    public LicenseDiagnosticCode DiagnosticCode { get; init; } = LicenseDiagnosticCode.NONE;
    public string Message { get; init; } = string.Empty;
    public LicenseRecord Record { get; init; } = new();
    public bool CanRequestControlledRecovery { get; init; }
    public DateTime? ServerUtc { get; init; }
    public DateTime? OfflineGraceEndsAtUtc { get; init; }
    public bool IsOfflineGraceActive { get; init; }
}

public sealed record CustomerClientConfig
{
    public string LicensingApiBaseUrl { get; init; } = string.Empty;
    public int OfflineGraceHours { get; init; } = 72;
}

public sealed record SealedCustomerActivationCache
{
    public string LicenseId { get; init; } = string.Empty;
    public string LicenseKey { get; init; } = string.Empty;
    public string DeviceFingerprint { get; init; } = string.Empty;
    public string SignedDocumentJson { get; init; } = string.Empty;
    public DateTime LastServerVerifiedUtc { get; init; }
    public DateTime? ExpiresAtUtc { get; init; }
    public int OfflineGraceHours { get; init; } = 72;
    public string IssuedByAdminId { get; init; } = string.Empty;
    public SubscriptionType SubscriptionType { get; init; }
}

public sealed record ServerConnectivityStatus
{
    public bool IsConnected { get; init; }
    public string Endpoint { get; init; } = string.Empty;
    public DateTime? ServerUtc { get; init; }
    public string PublicKeyThumbprint { get; init; } = string.Empty;
    public string StatusMessage { get; init; } = "Checking connection...";
}

public sealed record AdminCentralServerConfig(string ServerBaseUrl, string AdminApiToken);
