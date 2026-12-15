using System.Text.Json;
using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using Microsoft.Extensions.Logging;

namespace APZZ.Licensing;

/// <summary>
/// Customer-facing offline license service.
/// Handles five-letter key activation with local rate limiting + atomic 1-PC binding,
/// asymmetric public-key verification, monotonic clock rollback checks, and revocation checks.
/// Contains zero private signing logic.
/// </summary>
public sealed class OfflineLicenseService : ILicenseService
{
    private const int MaxKeyAttemptsBeforeCooldown = 5;
    private static readonly TimeSpan KeyCooldownDuration = TimeSpan.FromSeconds(60);

    private readonly ILicenseRepository _licenseRepository;
    private readonly IIssuedLicenseRepository _issuedLicenseRepository;
    private readonly IDeviceActivationRepository _deviceActivationRepository;
    private readonly IAuditRepository _auditRepository;
    private readonly ISystemInfoService _systemInfoService;
    private readonly ICustomerLicenseVerifier _verifier;
    private readonly ILogger<OfflineLicenseService> _logger;

    private int _failedKeyAttempts;
    private DateTime? _keyCooldownUntilUtc;

    public OfflineLicenseService(
        ILicenseRepository licenseRepository,
        IIssuedLicenseRepository issuedLicenseRepository,
        IDeviceActivationRepository deviceActivationRepository,
        IAuditRepository auditRepository,
        ISystemInfoService systemInfoService,
        ICustomerLicenseVerifier verifier,
        ILogger<OfflineLicenseService> logger)
    {
        _licenseRepository = licenseRepository;
        _issuedLicenseRepository = issuedLicenseRepository;
        _deviceActivationRepository = deviceActivationRepository;
        _auditRepository = auditRepository;
        _systemInfoService = systemInfoService;
        _verifier = verifier;
        _logger = logger;
    }

    public async Task<LicenseRecord> GetCurrentStatusAsync(CancellationToken cancellationToken = default)
    {
        var result = await ValidateCurrentLicenseAsync(null, cancellationToken).ConfigureAwait(false);
        return result.Record;
    }

    public async Task<LicenseValidationResult> ActivateByKeyAsync(
        string licenseKey,
        DateTime? utcNowOverride = null,
        CancellationToken cancellationToken = default)
    {
        var now = utcNowOverride?.ToUniversalTime() ?? DateTime.UtcNow;
        var fingerprint = _systemInfoService.GetMachineFingerprint();

        if (_keyCooldownUntilUtc.HasValue && _keyCooldownUntilUtc.Value > now)
        {
            var seconds = Math.Max(1, (int)Math.Ceiling((_keyCooldownUntilUtc.Value - now).TotalSeconds));
            return new LicenseValidationResult
            {
                IsValid = false,
                Status = LicenseStatus.Invalid,
                Message = $"Activation Failed — Too many invalid key attempts. Try again in {seconds}s.",
                Record = new LicenseRecord { Status = LicenseStatus.Unlicensed, MachineFingerprint = fingerprint }
            };
        }

        var normalized = LicenseKeyGenerator.NormalizeKey(licenseKey);
        if (!LicenseKeyGenerator.IsValidFiveLetterFormat(normalized))
        {
            await RecordInvalidKeyAttemptAsync(normalized, "Invalid five-letter key format.", now, cancellationToken).ConfigureAwait(false);
            return new LicenseValidationResult
            {
                IsValid = false,
                Status = LicenseStatus.Invalid,
                Message = "Invalid License Key",
                Record = new LicenseRecord { Status = LicenseStatus.Invalid, MachineFingerprint = fingerprint }
            };
        }

        var issued = await _issuedLicenseRepository.GetByLicenseKeyAsync(normalized, cancellationToken).ConfigureAwait(false);
        if (issued is null)
        {
            await RecordInvalidKeyAttemptAsync(normalized, "License key does not exist in local authority store.", now, cancellationToken).ConfigureAwait(false);
            return new LicenseValidationResult
            {
                IsValid = false,
                Status = LicenseStatus.Invalid,
                Message = "Invalid License Key",
                Record = new LicenseRecord { Status = LicenseStatus.Invalid, MachineFingerprint = fingerprint }
            };
        }

        if (issued.Status == LicenseStatus.Revoked ||
            !string.IsNullOrWhiteSpace(issued.RevokedBy) ||
            await _issuedLicenseRepository.IsRevokedLocallyAsync(issued.LicenseId, cancellationToken).ConfigureAwait(false))
        {
            await LogKeyFailureAsync(normalized, "LicenseRevoked", "Attempted activation of revoked license key.", cancellationToken).ConfigureAwait(false);
            return new LicenseValidationResult
            {
                IsValid = false,
                Status = LicenseStatus.Revoked,
                Message = "License Revoked",
                Record = new LicenseRecord { LicenseId = issued.LicenseId, LicenseKey = issued.LicenseKey, Status = LicenseStatus.Revoked, MachineFingerprint = issued.DeviceFingerprint }
            };
        }

        var watermark = await _deviceActivationRepository.GetMonotonicClockWatermarkUtcAsync(cancellationToken).ConfigureAwait(false);
        var issuanceCheck = _verifier.VerifySignedIssuance(issued.SignedDocumentJson, now, watermark);
        if (!issuanceCheck.IsValid)
        {
            var friendly = issuanceCheck.Status switch
            {
                LicenseStatus.Expired => "License Expired",
                LicenseStatus.Revoked => "License Revoked",
                _ => $"Activation Failed: {issuanceCheck.Message}"
            };

            await LogKeyFailureAsync(normalized, $"SignedCheckFailed:{issuanceCheck.Status}", issuanceCheck.Message, cancellationToken).ConfigureAwait(false);
            return issuanceCheck with { Message = friendly };
        }

        // Atomic One License = One PC binding inside SQLite transaction
        var (bound, bindMessage, updated) = await _issuedLicenseRepository
            .TryBindDeviceOnFirstActivationAsync(issued.LicenseId, fingerprint, Environment.MachineName, now, cancellationToken)
            .ConfigureAwait(false);

        if (!bound || updated is null)
        {
            var status = bindMessage switch
            {
                "License Revoked" => LicenseStatus.Revoked,
                "License Expired" => LicenseStatus.Expired,
                "License Already Used on Another PC" => LicenseStatus.DeviceMismatch,
                _ => LicenseStatus.Invalid
            };
            await LogKeyFailureAsync(normalized, status.ToString(), bindMessage, cancellationToken).ConfigureAwait(false);
            return new LicenseValidationResult
            {
                IsValid = false,
                Status = status,
                Message = bindMessage,
                CanRequestControlledRecovery = status == LicenseStatus.DeviceMismatch,
                Record = new LicenseRecord
                {
                    LicenseId = issued.LicenseId,
                    LicenseKey = issued.LicenseKey,
                    Status = status,
                    SubscriptionType = issued.SubscriptionType,
                    MachineFingerprint = issued.DeviceFingerprint,
                    ExpiresAtUtc = issued.ExpiresAtUtc
                }
            };
        }

        _failedKeyAttempts = 0;
        _keyCooldownUntilUtc = null;

        var activeRecord = new LicenseRecord
        {
            LicenseId = updated.LicenseId,
            LicenseKey = updated.LicenseKey,
            Status = LicenseStatus.Activated,
            SubscriptionType = updated.SubscriptionType,
            Edition = updated.SubscriptionType.ToString(),
            MachineFingerprint = fingerprint,
            LicenseeName = updated.CustomerIdentifier,
            IssuedByAdminId = updated.IssuedByAdminId,
            SignedDocumentJson = updated.SignedDocumentJson,
            ActivatedAtUtc = updated.ActivatedAtUtc ?? now,
            ExpiresAtUtc = updated.ExpiresAtUtc
        };

        await _licenseRepository.SaveLicenseAsync(activeRecord, cancellationToken).ConfigureAwait(false);
        await _deviceActivationRepository.AdvanceMonotonicClockWatermarkUtcAsync(now, cancellationToken).ConfigureAwait(false);
        await _deviceActivationRepository.UpsertActivationAsync(new DeviceActivationRecord
        {
            LicenseId = updated.LicenseId,
            DeviceFingerprint = fingerprint,
            ActivatedAtUtc = updated.ActivatedAtUtc ?? now,
            LastValidatedUtc = now,
            LastObservedUtc = now,
            Status = LicenseStatus.Activated,
            ValidationMessage = "License Activated Successfully"
        }, cancellationToken).ConfigureAwait(false);

        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "Licensing",
            Actor = updated.CustomerIdentifier,
            Action = "KeyLicenseActivated",
            Severity = "Info",
            Details = $"Activated {updated.SubscriptionType} key '{updated.LicenseKey}' ({updated.LicenseId}) on device {fingerprint}."
        }, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Activated five-letter key {Key} ({LicenseId}) on {Fingerprint}", updated.LicenseKey, updated.LicenseId, fingerprint);
        return new LicenseValidationResult
        {
            IsValid = true,
            Status = LicenseStatus.Activated,
            Message = "License Activated Successfully",
            Record = activeRecord
        };
    }

    public async Task<LicenseValidationResult> ValidateCurrentLicenseAsync(
        DateTime? utcNowOverride = null,
        CancellationToken cancellationToken = default)
    {
        var now = utcNowOverride?.ToUniversalTime() ?? DateTime.UtcNow;
        var fingerprint = _systemInfoService.GetMachineFingerprint();
        var watermark = await _deviceActivationRepository.GetMonotonicClockWatermarkUtcAsync(cancellationToken).ConfigureAwait(false);

        var existing = await _licenseRepository.GetActiveLicenseAsync(cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return new LicenseValidationResult
            {
                IsValid = false,
                Status = LicenseStatus.Unlicensed,
                Message = "Enter a 5-letter license key or import a signed license file.",
                Record = new LicenseRecord { Status = LicenseStatus.Unlicensed, MachineFingerprint = fingerprint }
            };
        }

        if (!string.IsNullOrWhiteSpace(existing.LicenseId) &&
            await _issuedLicenseRepository.IsRevokedLocallyAsync(existing.LicenseId, cancellationToken).ConfigureAwait(false))
        {
            return new LicenseValidationResult
            {
                IsValid = false,
                Status = LicenseStatus.Revoked,
                Message = "License Revoked",
                Record = existing with { Status = LicenseStatus.Revoked }
            };
        }

        // Check authoritative IssuedLicenses binding/status if present in shared local database.
        IssuedLicenseRecord? issued = !string.IsNullOrWhiteSpace(existing.LicenseId)
            ? await _issuedLicenseRepository.GetByLicenseIdAsync(existing.LicenseId, cancellationToken).ConfigureAwait(false)
            : null;

        if (issued is not null)
        {
            if (issued.Status == LicenseStatus.Revoked)
            {
                await _licenseRepository.SaveLicenseAsync(existing with { Status = LicenseStatus.Revoked }, cancellationToken).ConfigureAwait(false);
                return new LicenseValidationResult
                {
                    IsValid = false,
                    Status = LicenseStatus.Revoked,
                    Message = "License Revoked",
                    Record = existing with { Status = LicenseStatus.Revoked }
                };
            }

            if (string.IsNullOrWhiteSpace(issued.DeviceFingerprint))
            {
                // Device binding was cleared by an authorized administrator (Controlled Device Reset).
                await _licenseRepository.ClearLicenseAsync(cancellationToken).ConfigureAwait(false);
                return new LicenseValidationResult
                {
                    IsValid = false,
                    Status = LicenseStatus.Unlicensed,
                    Message = "License device binding was reset by an administrator. Re-activate to bind this PC.",
                    Record = new LicenseRecord { Status = LicenseStatus.Unlicensed, MachineFingerprint = fingerprint }
                };
            }

            if (!string.Equals(issued.DeviceFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                return new LicenseValidationResult
                {
                    IsValid = false,
                    Status = LicenseStatus.DeviceMismatch,
                    Message = "License Already Used on Another PC",
                    CanRequestControlledRecovery = true,
                    Record = existing with { Status = LicenseStatus.DeviceMismatch }
                };
            }
        }

        if (string.IsNullOrWhiteSpace(existing.SignedDocumentJson))
        {
            return new LicenseValidationResult
            {
                IsValid = false,
                Status = LicenseStatus.InvalidSignature,
                Message = "Activation Failed: Stored license lacks a verifiable digital signature.",
                Record = existing with { Status = LicenseStatus.InvalidSignature }
            };
        }

        // For licenses activated via 5-letter key (IssuedLicenses stores bound fingerprint while SignedDocumentJson signs issuance),
        // verify signature + expiry + clock rollback cleanly while device binding was verified against issued/local record above.
        var result = issued is not null
            ? _verifier.VerifySignedIssuance(existing.SignedDocumentJson, now, watermark)
            : _verifier.VerifySignedDocument(existing.SignedDocumentJson, fingerprint, now, watermark);

        if (result.IsValid)
        {
            var boundRecord = result.Record with
            {
                MachineFingerprint = fingerprint,
                LicenseeName = string.IsNullOrWhiteSpace(existing.LicenseeName) ? result.Record.LicenseeName : existing.LicenseeName,
                ActivatedAtUtc = existing.ActivatedAtUtc == default ? result.Record.ActivatedAtUtc : existing.ActivatedAtUtc
            };

            await _deviceActivationRepository.AdvanceMonotonicClockWatermarkUtcAsync(now, cancellationToken).ConfigureAwait(false);
            await _deviceActivationRepository.UpsertActivationAsync(new DeviceActivationRecord
            {
                LicenseId = boundRecord.LicenseId,
                DeviceFingerprint = fingerprint,
                ActivatedAtUtc = boundRecord.ActivatedAtUtc,
                LastValidatedUtc = now,
                LastObservedUtc = now,
                Status = LicenseStatus.Activated,
                ValidationMessage = result.Message
            }, cancellationToken).ConfigureAwait(false);

            if (issued is not null)
            {
                await _issuedLicenseRepository.RecordValidationTimestampAsync(issued.LicenseId, now, cancellationToken).ConfigureAwait(false);
            }

            return result with { Record = boundRecord };
        }

        if (result.Status == LicenseStatus.ClockRollbackDetected)
        {
            await _auditRepository.InsertAsync(new AuditLogEntry
            {
                Category = "Security",
                Actor = Environment.UserName,
                Action = "ClockRollbackDetected",
                Severity = "Warning",
                Details = result.Message
            }, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    public async Task<LicenseValidationResult> ImportSignedLicenseAsync(
        string signedLicenseJson,
        DateTime? utcNowOverride = null,
        CancellationToken cancellationToken = default)
    {
        var now = utcNowOverride?.ToUniversalTime() ?? DateTime.UtcNow;
        var fingerprint = _systemInfoService.GetMachineFingerprint();
        var watermark = await _deviceActivationRepository.GetMonotonicClockWatermarkUtcAsync(cancellationToken).ConfigureAwait(false);
        var validation = _verifier.VerifySignedDocument(signedLicenseJson, fingerprint, now, watermark);

        if (validation.IsValid && !string.IsNullOrWhiteSpace(validation.Record.LicenseId) &&
            await _issuedLicenseRepository.IsRevokedLocallyAsync(validation.Record.LicenseId, cancellationToken).ConfigureAwait(false))
        {
            validation = new LicenseValidationResult
            {
                IsValid = false,
                Status = LicenseStatus.Revoked,
                Message = "License Revoked",
                Record = validation.Record with { Status = LicenseStatus.Revoked }
            };
        }

        if (!validation.IsValid)
        {
            if (validation.Status == LicenseStatus.Revoked && !string.IsNullOrWhiteSpace(validation.Record.LicenseId))
            {
                await _issuedLicenseRepository.MarkRevokedLocallyAsync(validation.Record.LicenseId, "Revoked via imported signed license update", validation.Record.IssuedByAdminId, cancellationToken).ConfigureAwait(false);
                await _licenseRepository.SaveLicenseAsync(validation.Record, cancellationToken).ConfigureAwait(false);
            }

            await _auditRepository.InsertAsync(new AuditLogEntry
            {
                Category = "Licensing",
                Actor = Environment.UserName,
                Action = $"SignedLicenseRejected:{validation.Status}",
                Severity = "Warning",
                Details = validation.Message
            }, cancellationToken).ConfigureAwait(false);

            return validation;
        }

        await _licenseRepository.SaveLicenseAsync(validation.Record, cancellationToken).ConfigureAwait(false);
        await _deviceActivationRepository.AdvanceMonotonicClockWatermarkUtcAsync(now, cancellationToken).ConfigureAwait(false);
        await _deviceActivationRepository.UpsertActivationAsync(new DeviceActivationRecord
        {
            LicenseId = validation.Record.LicenseId,
            DeviceFingerprint = fingerprint,
            ActivatedAtUtc = validation.Record.ActivatedAtUtc,
            LastValidatedUtc = now,
            LastObservedUtc = now,
            Status = LicenseStatus.Activated,
            ValidationMessage = validation.Message
        }, cancellationToken).ConfigureAwait(false);

        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "Licensing",
            Actor = validation.Record.LicenseeName,
            Action = "SignedLicenseActivated",
            Severity = "Info",
            Details = $"Activated signed license {validation.Record.LicenseId} ({validation.Record.SubscriptionType}) issued by {validation.Record.IssuedByAdminId} on {fingerprint}."
        }, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Activated signed license {LicenseId} on {Fingerprint}", validation.Record.LicenseId, fingerprint);
        return validation;
    }

    public async Task<string> ExportLicenseRequestAsync(
        string customerIdentifier,
        SubscriptionType requestedType,
        DateTime? customExpiryUtc = null,
        bool isRecovery = false,
        string previousLicenseId = "",
        CancellationToken cancellationToken = default)
    {
        var fingerprint = _systemInfoService.GetMachineFingerprint();
        var req = new LicenseRequestDocument
        {
            CustomerIdentifier = string.IsNullOrWhiteSpace(customerIdentifier) ? Environment.UserName : customerIdentifier.Trim(),
            DeviceFingerprint = fingerprint,
            RequestedSubscription = requestedType,
            RequestedCustomExpiryUtc = customExpiryUtc?.ToUniversalTime(),
            IsRecoveryRequest = isRecovery,
            PreviousLicenseId = previousLicenseId,
            CreatedAtUtc = DateTime.UtcNow
        };

        var json = JsonSerializer.Serialize(req, new JsonSerializerOptions { WriteIndented = true });
        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "Licensing",
            Actor = req.CustomerIdentifier,
            Action = isRecovery ? "ExportRecoveryRequest" : "ExportLicenseRequest",
            Severity = "Info",
            Details = $"Exported request {req.RequestId} for {fingerprint}."
        }, cancellationToken).ConfigureAwait(false);

        return json;
    }

    public async Task DeactivateAsync(CancellationToken cancellationToken = default)
    {
        await _licenseRepository.ClearLicenseAsync(cancellationToken).ConfigureAwait(false);
        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "Licensing",
            Actor = Environment.UserName,
            Action = "LicenseDeactivated",
            Severity = "Info",
            Details = "Cleared active local license on workstation."
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task RecordInvalidKeyAttemptAsync(string key, string reason, DateTime now, CancellationToken ct)
    {
        _failedKeyAttempts++;
        if (_failedKeyAttempts >= MaxKeyAttemptsBeforeCooldown)
        {
            _keyCooldownUntilUtc = now.Add(KeyCooldownDuration);
            _failedKeyAttempts = 0;
        }
        await LogKeyFailureAsync(key, "InvalidKeyAttempt", reason, ct).ConfigureAwait(false);
    }

    private async Task LogKeyFailureAsync(string key, string action, string detail, CancellationToken ct)
    {
        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "Licensing",
            Actor = Environment.MachineName,
            Action = action,
            Severity = "Warning",
            Details = $"Key '{key}': {detail}"
        }, ct).ConfigureAwait(false);
    }
}
