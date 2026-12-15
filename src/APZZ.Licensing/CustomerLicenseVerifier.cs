using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;

namespace APZZ.Licensing;

/// <summary>
/// Customer-facing asymmetric ECDSA P-256 license verifier.
/// Holds ONLY public verification keys; never accesses private signing keys or DPAPI vaults.
/// </summary>
public sealed class CustomerLicenseVerifier : ICustomerLicenseVerifier
{
    private static readonly TimeSpan ClockSkewTolerance = TimeSpan.FromMinutes(5);

    public static readonly JsonSerializerOptions CanonicalJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = null,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public static readonly JsonSerializerOptions FlexibleReadJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private const string DefaultEmbeddedPublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE5FZbkChPrQnL5upZkHnjsuuhagVe
        OOHRTx8YY5iUpKu5avYc9Ik638ixAhhF66XRaUvvoVng7FZPlF7ULVtmsg==
        -----END PUBLIC KEY-----
        """;

    private readonly string _trustStorePath;
    private string _activePublicKeyPem;

    public CustomerLicenseVerifier(IAppPathProvider pathProvider)
    {
        _trustStorePath = Path.Combine(pathProvider.AppDataDirectory, "trusted-authority.pub.pem");
        var portableTrustPath = Path.Combine(AppContext.BaseDirectory, "trusted-authority.pub.pem");

        if (File.Exists(_trustStorePath))
        {
            _activePublicKeyPem = File.ReadAllText(_trustStorePath);
        }
        else if (File.Exists(portableTrustPath))
        {
            _activePublicKeyPem = File.ReadAllText(portableTrustPath);
        }
        else
        {
            _activePublicKeyPem = DefaultEmbeddedPublicKeyPem;
        }
    }

    public string PublicKeyThumbprint => ComputeThumbprint(_activePublicKeyPem);

    public bool TryLoadPublicKeyPem(string publicKeyPem)
    {
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(publicKeyPem);
            _activePublicKeyPem = publicKeyPem.Trim();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public LicenseValidationResult VerifySignedDocument(
        string signedLicenseJson,
        string expectedDeviceFingerprint,
        DateTime? utcNow = null,
        DateTime? lastObservedUtc = null)
    {
        return VerifyCore(signedLicenseJson, expectedDeviceFingerprint, requireBoundDevice: true, utcNow, lastObservedUtc);
    }

    public LicenseValidationResult VerifySignedIssuance(
        string signedLicenseJson,
        DateTime? utcNow = null,
        DateTime? lastObservedUtc = null)
    {
        return VerifyCore(signedLicenseJson, expectedDeviceFingerprint: null, requireBoundDevice: false, utcNow, lastObservedUtc);
    }

    private LicenseValidationResult VerifyCore(
        string signedLicenseJson,
        string? expectedDeviceFingerprint,
        bool requireBoundDevice,
        DateTime? utcNow,
        DateTime? lastObservedUtc)
    {
        var now = utcNow.HasValue
            ? (utcNow.Value.Kind == DateTimeKind.Utc ? utcNow.Value : utcNow.Value.ToUniversalTime())
            : DateTime.UtcNow;

        if (string.IsNullOrWhiteSpace(signedLicenseJson) || signedLicenseJson.Length > 256 * 1024)
        {
            return Fail(LicenseStatus.Tampered, LicenseDiagnosticCode.INVALID_SIGNATURE, "License file is empty or exceeds maximum allowed size.");
        }

        if (File.Exists(_trustStorePath))
        {
            try
            {
                var diskPem = File.ReadAllText(_trustStorePath);
                if (!string.IsNullOrWhiteSpace(diskPem))
                {
                    TryLoadPublicKeyPem(diskPem);
                }
            }
            catch { }
        }

        SignedLicenseDocument? doc;
        try
        {
            doc = JsonSerializer.Deserialize<SignedLicenseDocument>(signedLicenseJson, FlexibleReadJsonOptions);
        }
        catch
        {
            return Fail(LicenseStatus.Tampered, LicenseDiagnosticCode.INVALID_SIGNATURE, "License payload JSON is malformed or tampered.");
        }

        if (doc is null || doc.Payload is null || string.IsNullOrWhiteSpace(doc.SignatureBase64) ||
            string.IsNullOrWhiteSpace(doc.Payload.LicenseId) ||
            (requireBoundDevice && string.IsNullOrWhiteSpace(doc.Payload.DeviceFingerprint)))
        {
            return Fail(LicenseStatus.Tampered, LicenseDiagnosticCode.INVALID_SIGNATURE, "License payload is incomplete or tampered.");
        }

        var payload = doc.Payload;
        byte[] payloadBytes;
        if (!string.IsNullOrWhiteSpace(doc.CanonicalPayloadJson))
        {
            try
            {
                var canonicalPayload = JsonSerializer.Deserialize<LicensePayload>(doc.CanonicalPayloadJson, FlexibleReadJsonOptions);
                if (canonicalPayload is null ||
                    !string.Equals(canonicalPayload.LicenseId, payload.LicenseId, StringComparison.Ordinal) ||
                    !string.Equals(canonicalPayload.LicenseKey, payload.LicenseKey, StringComparison.Ordinal) ||
                    !string.Equals(canonicalPayload.DeviceFingerprint, payload.DeviceFingerprint, StringComparison.OrdinalIgnoreCase) ||
                    canonicalPayload.Status != payload.Status ||
                    canonicalPayload.SubscriptionType != payload.SubscriptionType)
                {
                    return Fail(LicenseStatus.Tampered, LicenseDiagnosticCode.INVALID_SIGNATURE, "Signed payload mismatch detected.");
                }
                payload = canonicalPayload;
                payloadBytes = Encoding.UTF8.GetBytes(doc.CanonicalPayloadJson);
            }
            catch
            {
                return Fail(LicenseStatus.Tampered, LicenseDiagnosticCode.INVALID_SIGNATURE, "Canonical payload could not be parsed safely.");
            }
        }
        else
        {
            payloadBytes = CanonicalizePayload(payload);
        }

        bool signatureValid = false;
        try
        {
            var sigBytes = Convert.FromBase64String(doc.SignatureBase64);
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(_activePublicKeyPem);
            signatureValid = ecdsa.VerifyData(payloadBytes, sigBytes, HashAlgorithmName.SHA256);
        }
        catch
        {
            signatureValid = false;
        }

        if (!signatureValid)
        {
            return Fail(LicenseStatus.InvalidSignature, LicenseDiagnosticCode.INVALID_SIGNATURE, "Digital signature verification failed. The license may be forged, tampered, or signed by an untrusted authority.");
        }

        var issuedUtc = payload.IssuedAtUtc.Kind == DateTimeKind.Utc ? payload.IssuedAtUtc : payload.IssuedAtUtc.ToUniversalTime();
        var expiresUtc = payload.ExpiresAtUtc.HasValue
            ? (payload.ExpiresAtUtc.Value.Kind == DateTimeKind.Utc ? payload.ExpiresAtUtc.Value : payload.ExpiresAtUtc.Value.ToUniversalTime())
            : (DateTime?)null;

        var baseRecord = new LicenseRecord
        {
            LicenseId = payload.LicenseId,
            LicenseKey = payload.LicenseKey,
            Status = payload.Status,
            SubscriptionType = payload.SubscriptionType,
            Edition = payload.SubscriptionType.ToString(),
            MachineFingerprint = payload.DeviceFingerprint,
            LicenseeName = payload.CustomerIdentifier,
            IssuedByAdminId = payload.IssuedByAdminId,
            SignedDocumentJson = signedLicenseJson,
            ActivatedAtUtc = issuedUtc,
            ExpiresAtUtc = expiresUtc
        };

        if (payload.Status == LicenseStatus.Revoked)
        {
            return new LicenseValidationResult
            {
                IsValid = false,
                Status = LicenseStatus.Revoked,
                DiagnosticCode = LicenseDiagnosticCode.LICENSE_REVOKED,
                Message = $"License {payload.LicenseId} has been revoked by {payload.IssuedByAdminId}.",
                Record = baseRecord with { Status = LicenseStatus.Revoked }
            };
        }

        if (payload.Status == LicenseStatus.Suspended)
        {
            return new LicenseValidationResult
            {
                IsValid = false,
                Status = LicenseStatus.Suspended,
                DiagnosticCode = LicenseDiagnosticCode.LICENSE_REVOKED,
                Message = $"License {payload.LicenseId} is currently suspended.",
                Record = baseRecord with { Status = LicenseStatus.Suspended }
            };
        }

        if (requireBoundDevice && !string.Equals(payload.DeviceFingerprint, expectedDeviceFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return new LicenseValidationResult
            {
                IsValid = false,
                Status = LicenseStatus.DeviceMismatch,
                DiagnosticCode = LicenseDiagnosticCode.DEVICE_FINGERPRINT_MISMATCH,
                Message = $"Device mismatch: license is bound to {payload.DeviceFingerprint}, current device is {expectedDeviceFingerprint}.",
                Record = baseRecord with { Status = LicenseStatus.DeviceMismatch },
                CanRequestControlledRecovery = true
            };
        }

        if (lastObservedUtc.HasValue)
        {
            var obsUtc = lastObservedUtc.Value.Kind == DateTimeKind.Utc ? lastObservedUtc.Value : lastObservedUtc.Value.ToUniversalTime();
            if (now < obsUtc - ClockSkewTolerance)
            {
                return new LicenseValidationResult
                {
                    IsValid = false,
                    Status = LicenseStatus.ClockRollbackDetected,
                    DiagnosticCode = LicenseDiagnosticCode.LICENSE_EXPIRED,
                    Message = $"System clock rollback detected (current UTC {now:yyyy-MM-dd HH:mm} < last observed UTC {obsUtc:yyyy-MM-dd HH:mm}).",
                    Record = baseRecord with { Status = LicenseStatus.ClockRollbackDetected }
                };
            }
        }

        if (now < issuedUtc - ClockSkewTolerance)
        {
            return new LicenseValidationResult
            {
                IsValid = false,
                Status = LicenseStatus.ClockRollbackDetected,
                DiagnosticCode = LicenseDiagnosticCode.LICENSE_EXPIRED,
                Message = $"System clock is earlier than license issuance timestamp ({issuedUtc:yyyy-MM-dd HH:mm} UTC).",
                Record = baseRecord with { Status = LicenseStatus.ClockRollbackDetected }
            };
        }

        if (SubscriptionValidityCalculator.IsExpired(expiresUtc, now))
        {
            return new LicenseValidationResult
            {
                IsValid = false,
                Status = LicenseStatus.Expired,
                DiagnosticCode = LicenseDiagnosticCode.LICENSE_EXPIRED,
                Message = $"License {payload.LicenseId} expired on {expiresUtc!.Value:yyyy-MM-dd HH:mm} UTC.",
                Record = baseRecord with { Status = LicenseStatus.Expired }
            };
        }

        return new LicenseValidationResult
        {
            IsValid = true,
            Status = LicenseStatus.Activated,
            DiagnosticCode = LicenseDiagnosticCode.ACTIVATION_SUCCESS,
            Message = expiresUtc.HasValue
                ? $"Signed {payload.SubscriptionType} license ({payload.LicenseId}) active until {expiresUtc.Value:yyyy-MM-dd HH:mm} UTC."
                : $"Signed Lifetime license ({payload.LicenseId}) verified for this device.",
            Record = baseRecord with { Status = LicenseStatus.Activated }
        };
    }

    public static byte[] CanonicalizePayload(LicensePayload payload)
    {
        var json = JsonSerializer.Serialize(payload, CanonicalJsonOptions);
        return Encoding.UTF8.GetBytes(json);
    }

    public static string ComputeThumbprint(string pem)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(pem.Trim()));
        return Convert.ToHexString(hash)[..16];
    }

    private static LicenseValidationResult Fail(LicenseStatus status, LicenseDiagnosticCode code, string message) => new()
    {
        IsValid = false,
        Status = status,
        DiagnosticCode = code,
        Message = message,
        Record = new LicenseRecord { Status = status }
    };
}
