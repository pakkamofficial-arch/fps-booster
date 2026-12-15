using System.Security.Cryptography;
using System.Text.Json;
using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using Microsoft.Extensions.Logging;

namespace APZZ.Licensing.Admin;

public sealed class AdminLicensingService : IAdminLicensingService
{
    private readonly IAdminSigningService _signingService;
    private readonly IIssuedLicenseRepository _issuedLicenseRepository;
    private readonly IAuditRepository _auditRepository;
    private readonly ILogger<AdminLicensingService> _logger;

    public AdminLicensingService(
        IAdminSigningService signingService,
        IIssuedLicenseRepository issuedLicenseRepository,
        IAuditRepository auditRepository,
        ILogger<AdminLicensingService> logger)
    {
        _signingService = signingService;
        _issuedLicenseRepository = issuedLicenseRepository;
        _auditRepository = auditRepository;
        _logger = logger;
    }

    public async Task<(bool Success, string Message, IssuedLicenseRecord? Record)> GenerateFiveLetterLicenseAsync(
        UserAccount actor,
        SubscriptionType subscriptionType,
        CancellationToken cancellationToken = default)
    {
        if (!actor.IsActive || !actor.Permissions.HasFlag(AdminPermission.IssueLicense))
        {
            await LogUnauthorizedAsync(actor, "GenerateLicense", "Missing IssueLicense permission.", cancellationToken).ConfigureAwait(false);
            return (false, $"Unauthorized: '{actor.Username}' cannot create licenses.", null);
        }

        if (subscriptionType == SubscriptionType.Custom)
        {
            return (false, "Select one of 1 Day, 30 Days, 90 Days, 180 Days, 365 Days, or Lifetime.", null);
        }

        var now = DateTime.UtcNow;
        var (calcOk, expiresAtUtc, calcError) = SubscriptionValidityCalculator.CalculateExpiryUtc(now, subscriptionType, null);
        if (!calcOk)
        {
            return (false, calcError, null);
        }

        if (!_signingService.IsSigningKeyProvisioned)
        {
            await _signingService.InitializeSigningKeyVaultAsync(cancellationToken).ConfigureAwait(false);
        }

        string uniqueKey = string.Empty;
        for (int attempt = 0; attempt < 64; attempt++)
        {
            var candidate = LicenseKeyGenerator.GenerateFiveLetterKey();
            if (!await _issuedLicenseRepository.KeyExistsOrWasRevokedAsync(candidate, cancellationToken).ConfigureAwait(false))
            {
                uniqueKey = candidate;
                break;
            }
        }

        if (string.IsNullOrEmpty(uniqueKey))
        {
            return (false, "Unable to allocate a unique five-letter license key. Retry.", null);
        }

        var licenseId = $"LIC-{now:yyyyMMdd}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(3))}";
        var payload = new LicensePayload
        {
            LicenseId = licenseId,
            LicenseKey = uniqueKey,
            CustomerIdentifier = "Pending Activation",
            DeviceFingerprint = string.Empty,
            IssuedAtUtc = now,
            ExpiresAtUtc = expiresAtUtc,
            SubscriptionType = subscriptionType,
            Status = LicenseStatus.Unused,
            IssuedByAdminId = actor.Username
        };

        var signedDoc = _signingService.SignLicensePayload(payload);
        var signedJson = JsonSerializer.Serialize(signedDoc, new JsonSerializerOptions { WriteIndented = true });

        var record = new IssuedLicenseRecord
        {
            LicenseId = licenseId,
            LicenseKey = uniqueKey,
            CustomerIdentifier = "Pending Activation",
            DeviceFingerprint = string.Empty,
            IssuedAtUtc = now,
            ExpiresAtUtc = expiresAtUtc,
            SubscriptionType = subscriptionType,
            Status = LicenseStatus.Unused,
            IssuedByAdminId = actor.Username,
            SignedDocumentJson = signedJson,
            ActivatedAtUtc = null,
            LastValidatedUtc = null,
            UpdatedAtUtc = now
        };

        var id = await _issuedLicenseRepository.UpsertAsync(record, cancellationToken).ConfigureAwait(false);
        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "AdminLicensing",
            Actor = actor.Username,
            Action = "LicenseGenerated",
            Severity = "Info",
            Details = $"Generated {LicenseKeyGenerator.GetValidityDisplay(subscriptionType)} key '{uniqueKey}' ({licenseId}), expires {(expiresAtUtc?.ToString("yyyy-MM-dd HH:mm") ?? "Lifetime")} UTC."
        }, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Admin {Admin} generated {Validity} license key {Key} ({LicenseId}).", actor.Username, subscriptionType, uniqueKey, licenseId);
        return (true, $"Generated {LicenseKeyGenerator.GetValidityDisplay(subscriptionType)} license key: {uniqueKey}", record with { Id = id });
    }

    public async Task<(bool Success, string Message, IssuedLicenseRecord? Record)> RevokeLicenseAsync(
        UserAccount actor,
        string licenseId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        if (!actor.IsActive || !actor.Permissions.HasFlag(AdminPermission.SuspendOrRevokeLicense))
        {
            await LogUnauthorizedAsync(actor, "RevokeLicense", $"Missing SuspendOrRevokeLicense permission on {licenseId}.", cancellationToken).ConfigureAwait(false);
            return (false, $"Unauthorized: '{actor.Username}' cannot revoke licenses.", null);
        }

        var existing = await _issuedLicenseRepository.GetByLicenseIdAsync(licenseId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return (false, "License record not found.", null);
        }

        if (existing.Status == LicenseStatus.Revoked)
        {
            return (false, $"License '{existing.LicenseKey}' is already revoked.", existing);
        }

        var normalizedReason = string.IsNullOrWhiteSpace(reason) ? $"Revoked by {actor.Username}" : reason.Trim();
        var now = DateTime.UtcNow;

        var payload = new LicensePayload
        {
            LicenseId = existing.LicenseId,
            LicenseKey = existing.LicenseKey,
            CustomerIdentifier = existing.CustomerIdentifier,
            DeviceFingerprint = existing.DeviceFingerprint,
            IssuedAtUtc = existing.IssuedAtUtc,
            ExpiresAtUtc = existing.ExpiresAtUtc,
            SubscriptionType = existing.SubscriptionType,
            Status = LicenseStatus.Revoked,
            IssuedByAdminId = actor.Username
        };

        if (!_signingService.IsSigningKeyProvisioned)
        {
            await _signingService.InitializeSigningKeyVaultAsync(cancellationToken).ConfigureAwait(false);
        }

        var signedDoc = _signingService.SignLicensePayload(payload);
        var updatedJson = JsonSerializer.Serialize(signedDoc, new JsonSerializerOptions { WriteIndented = true });

        var updated = existing with
        {
            Status = LicenseStatus.Revoked,
            SignedDocumentJson = updatedJson,
            UpdatedAtUtc = now,
            RevokedBy = actor.Username,
            RevokedAtUtc = now,
            RevocationReason = normalizedReason
        };

        await _issuedLicenseRepository.UpsertAsync(updated, cancellationToken).ConfigureAwait(false);
        await _issuedLicenseRepository.MarkRevokedLocallyAsync(existing.LicenseId, normalizedReason, actor.Username, cancellationToken).ConfigureAwait(false);

        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "AdminLicensing",
            Actor = actor.Username,
            Action = "LicenseRevoked",
            Severity = "Warning",
            Details = $"Revoked license key '{existing.LicenseKey}' ({existing.LicenseId}). Reason: {normalizedReason}"
        }, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Admin {Admin} revoked license {Key} ({LicenseId}). Reason: {Reason}", actor.Username, existing.LicenseKey, existing.LicenseId, normalizedReason);
        return (true, $"License '{existing.LicenseKey}' has been permanently revoked.", updated);
    }

    public async Task<(bool Success, string Message, IssuedLicenseRecord? Record)> ResetLicenseDeviceAsync(
        UserAccount actor,
        string licenseId,
        CancellationToken cancellationToken = default)
    {
        if (!actor.IsActive || !actor.Permissions.HasFlag(AdminPermission.ControlledRecovery))
        {
            await LogUnauthorizedAsync(actor, "ResetLicenseDevice", $"Missing ControlledRecovery permission on {licenseId}.", cancellationToken).ConfigureAwait(false);
            return (false, $"Unauthorized: '{actor.Username}' cannot reset device bindings.", null);
        }

        var existing = await _issuedLicenseRepository.GetByLicenseIdAsync(licenseId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return (false, "License record not found.", null);
        }

        if (existing.Status == LicenseStatus.Revoked || await _issuedLicenseRepository.IsRevokedLocallyAsync(existing.LicenseId, cancellationToken).ConfigureAwait(false))
        {
            return (false, "Revoked licenses cannot be reset or reactivated.", existing);
        }

        if (string.IsNullOrWhiteSpace(existing.DeviceFingerprint))
        {
            return (false, $"License '{existing.LicenseKey}' is not bound to any device.", existing);
        }

        if (!_signingService.IsSigningKeyProvisioned)
        {
            await _signingService.InitializeSigningKeyVaultAsync(cancellationToken).ConfigureAwait(false);
        }

        var previousDevice = existing.DeviceFingerprint;
        var now = DateTime.UtcNow;
        var payload = new LicensePayload
        {
            LicenseId = existing.LicenseId,
            LicenseKey = existing.LicenseKey,
            CustomerIdentifier = "Pending Activation",
            DeviceFingerprint = string.Empty,
            IssuedAtUtc = existing.IssuedAtUtc,
            ExpiresAtUtc = existing.ExpiresAtUtc,
            SubscriptionType = existing.SubscriptionType,
            Status = LicenseStatus.Unused,
            IssuedByAdminId = existing.IssuedByAdminId
        };

        var signedDoc = _signingService.SignLicensePayload(payload);
        var updatedJson = JsonSerializer.Serialize(signedDoc, new JsonSerializerOptions { WriteIndented = true });

        var updated = existing with
        {
            CustomerIdentifier = "Pending Activation",
            DeviceFingerprint = string.Empty,
            Status = LicenseStatus.Unused,
            SignedDocumentJson = updatedJson,
            ActivatedAtUtc = null,
            LastValidatedUtc = null,
            UpdatedAtUtc = now
        };

        await _issuedLicenseRepository.UpsertAsync(updated, cancellationToken).ConfigureAwait(false);
        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "AdminLicensing",
            Actor = actor.Username,
            Action = "LicenseDeviceReset",
            Severity = "Warning",
            Details = $"Controlled device reset on key '{existing.LicenseKey}' ({existing.LicenseId}); cleared binding to {previousDevice}."
        }, cancellationToken).ConfigureAwait(false);

        return (true, $"Cleared device binding ({previousDevice}) for key '{existing.LicenseKey}'. Key is now Unused and ready for replacement PC.", updated);
    }

    public async Task<(bool Success, string Message, LicenseRequestDocument? Request)> ParseLicenseRequestAsync(
        UserAccount actor,
        string requestJson,
        CancellationToken cancellationToken = default)
    {
        if (!actor.IsActive || !actor.Permissions.HasFlag(AdminPermission.ExportImportLicense))
        {
            await LogUnauthorizedAsync(actor, "ImportLicenseRequest", "Missing ExportImportLicense permission.", cancellationToken).ConfigureAwait(false);
            return (false, "Unauthorized: Your admin identity lacks Import/Export License permission.", null);
        }

        if (string.IsNullOrWhiteSpace(requestJson) || requestJson.Length > 128 * 1024)
        {
            return (false, "Invalid license request file: empty or oversized.", null);
        }

        try
        {
            var req = JsonSerializer.Deserialize<LicenseRequestDocument>(requestJson);
            if (req is null || string.IsNullOrWhiteSpace(req.DeviceFingerprint) || string.IsNullOrWhiteSpace(req.CustomerIdentifier))
            {
                return (false, "Invalid license request: missing CustomerIdentifier or DeviceFingerprint.", null);
            }

            await _auditRepository.InsertAsync(new AuditLogEntry
            {
                Category = "AdminLicensing",
                Actor = actor.Username,
                Action = "ImportLicenseRequest",
                Severity = "Info",
                Details = $"Imported request {req.RequestId} for '{req.CustomerIdentifier}' ({req.DeviceFingerprint})."
            }, cancellationToken).ConfigureAwait(false);

            return (true, $"Imported license request {req.RequestId}.", req);
        }
        catch (Exception ex)
        {
            return (false, $"Malformed license request JSON: {ex.Message}", null);
        }
    }

    public async Task<(bool Success, string Message, IssuedLicenseRecord? Record)> CreateAndSignLicenseAsync(
        UserAccount actor,
        string customerIdentifier,
        string deviceFingerprint,
        SubscriptionType subscriptionType,
        DateTime? customExpiryUtc = null,
        CancellationToken cancellationToken = default)
    {
        if (!actor.IsActive || !actor.Permissions.HasFlag(AdminPermission.IssueLicense))
        {
            await LogUnauthorizedAsync(actor, "CreateAndSignLicense", "Missing IssueLicense permission.", cancellationToken).ConfigureAwait(false);
            return (false, $"Unauthorized: '{actor.Username}' is not permitted to create or sign licenses.", null);
        }

        var cust = (customerIdentifier ?? string.Empty).Trim();
        var fp = (deviceFingerprint ?? string.Empty).Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(cust) || string.IsNullOrWhiteSpace(fp))
        {
            return (false, "Customer identifier and device fingerprint are required.", null);
        }

        var now = DateTime.UtcNow;
        var (calcOk, expiresAtUtc, calcError) = SubscriptionValidityCalculator.CalculateExpiryUtc(now, subscriptionType, customExpiryUtc);
        if (!calcOk)
        {
            return (false, calcError, null);
        }

        if (!_signingService.IsSigningKeyProvisioned)
        {
            await _signingService.InitializeSigningKeyVaultAsync(cancellationToken).ConfigureAwait(false);
        }

        string uniqueKey = string.Empty;
        for (int attempt = 0; attempt < 64; attempt++)
        {
            var candidate = LicenseKeyGenerator.GenerateFiveLetterKey();
            if (!await _issuedLicenseRepository.KeyExistsOrWasRevokedAsync(candidate, cancellationToken).ConfigureAwait(false))
            {
                uniqueKey = candidate;
                break;
            }
        }
        if (string.IsNullOrEmpty(uniqueKey)) return (false, "Failed to allocate unique key.", null);

        var licenseId = $"LIC-{now:yyyyMMdd}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(3))}";
        var payload = new LicensePayload
        {
            LicenseId = licenseId,
            LicenseKey = uniqueKey,
            CustomerIdentifier = cust,
            DeviceFingerprint = fp,
            IssuedAtUtc = now,
            ExpiresAtUtc = expiresAtUtc,
            SubscriptionType = subscriptionType,
            Status = LicenseStatus.Activated,
            IssuedByAdminId = actor.Username
        };

        var signedDoc = _signingService.SignLicensePayload(payload);
        var signedJson = JsonSerializer.Serialize(signedDoc, new JsonSerializerOptions { WriteIndented = true });

        var record = new IssuedLicenseRecord
        {
            LicenseId = licenseId,
            LicenseKey = uniqueKey,
            CustomerIdentifier = cust,
            DeviceFingerprint = fp,
            IssuedAtUtc = payload.IssuedAtUtc,
            ExpiresAtUtc = payload.ExpiresAtUtc,
            SubscriptionType = subscriptionType,
            Status = LicenseStatus.Activated,
            IssuedByAdminId = actor.Username,
            SignedDocumentJson = signedJson,
            ActivatedAtUtc = now,
            LastValidatedUtc = now,
            UpdatedAtUtc = now
        };

        var id = await _issuedLicenseRepository.UpsertAsync(record, cancellationToken).ConfigureAwait(false);
        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "AdminLicensing",
            Actor = actor.Username,
            Action = "LicenseIssued",
            Severity = "Info",
            Details = $"Issued {subscriptionType} key '{uniqueKey}' ({licenseId}) for '{cust}' bound to {fp}, expires {(expiresAtUtc?.ToString("O") ?? "Lifetime")}."
        }, cancellationToken).ConfigureAwait(false);

        return (true, $"Created and digitally signed {subscriptionType} license {licenseId} ({uniqueKey}).", record with { Id = id });
    }

    public async Task<(bool Success, string Message, IssuedLicenseRecord? Record)> UpdateLicenseExpiryAsync(
        UserAccount actor,
        string licenseId,
        SubscriptionType newSubscriptionType,
        DateTime? newCustomExpiryUtc,
        CancellationToken cancellationToken = default)
    {
        if (!actor.IsActive || !actor.Permissions.HasFlag(AdminPermission.ManageExpiry))
        {
            await LogUnauthorizedAsync(actor, "UpdateLicenseExpiry", $"Missing ManageExpiry permission on {licenseId}.", cancellationToken).ConfigureAwait(false);
            return (false, $"Unauthorized: '{actor.Username}' lacks ManageExpiry permission.", null);
        }

        var existing = await _issuedLicenseRepository.GetByLicenseIdAsync(licenseId, cancellationToken).ConfigureAwait(false);
        if (existing is null) return (false, "License record not found.", null);
        if (existing.Status == LicenseStatus.Revoked) return (false, "Revoked licenses cannot be modified or reactivated.", existing);

        var now = DateTime.UtcNow;
        var (calcOk, expiresAtUtc, calcError) = SubscriptionValidityCalculator.CalculateExpiryUtc(now, newSubscriptionType, newCustomExpiryUtc);
        if (!calcOk) return (false, calcError, null);

        var payload = new LicensePayload
        {
            LicenseId = existing.LicenseId,
            LicenseKey = existing.LicenseKey,
            CustomerIdentifier = existing.CustomerIdentifier,
            DeviceFingerprint = existing.DeviceFingerprint,
            IssuedAtUtc = existing.IssuedAtUtc,
            ExpiresAtUtc = expiresAtUtc,
            SubscriptionType = newSubscriptionType,
            Status = existing.Status,
            IssuedByAdminId = actor.Username
        };

        var signedDoc = _signingService.SignLicensePayload(payload);
        var updatedJson = JsonSerializer.Serialize(signedDoc, new JsonSerializerOptions { WriteIndented = true });

        var updated = existing with
        {
            SubscriptionType = newSubscriptionType,
            ExpiresAtUtc = expiresAtUtc,
            SignedDocumentJson = updatedJson,
            UpdatedAtUtc = now
        };

        await _issuedLicenseRepository.UpsertAsync(updated, cancellationToken).ConfigureAwait(false);
        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "AdminLicensing",
            Actor = actor.Username,
            Action = "LicenseExpiryUpdated",
            Severity = "Info",
            Details = $"Updated '{existing.LicenseKey}' ({existing.LicenseId}) validity to {newSubscriptionType}, expires {(expiresAtUtc?.ToString("O") ?? "Lifetime")}."
        }, cancellationToken).ConfigureAwait(false);

        return (true, $"Updated expiry for {existing.LicenseKey}.", updated);
    }

    public async Task<(bool Success, string Message, IssuedLicenseRecord? Record)> UpdateLicenseStatusAsync(
        UserAccount actor,
        string licenseId,
        LicenseStatus newStatus,
        CancellationToken cancellationToken = default)
    {
        if (newStatus == LicenseStatus.Revoked)
        {
            return await RevokeLicenseAsync(actor, licenseId, $"Revoked by {actor.Username}", cancellationToken).ConfigureAwait(false);
        }

        if (newStatus == LicenseStatus.Suspended)
        {
            if (!actor.IsActive || !actor.Permissions.HasFlag(AdminPermission.SuspendOrRevokeLicense))
            {
                await LogUnauthorizedAsync(actor, "SuspendLicense", $"Missing SuspendOrRevokeLicense permission on {licenseId}.", cancellationToken).ConfigureAwait(false);
                return (false, $"Unauthorized: '{actor.Username}' cannot suspend licenses.", null);
            }
        }
        else if (!actor.IsActive || !actor.Permissions.HasFlag(AdminPermission.IssueLicense))
        {
            await LogUnauthorizedAsync(actor, $"SetLicenseStatus:{newStatus}", $"Missing IssueLicense permission on {licenseId}.", cancellationToken).ConfigureAwait(false);
            return (false, $"Unauthorized: '{actor.Username}' cannot modify license status.", null);
        }

        var existing = await _issuedLicenseRepository.GetByLicenseIdAsync(licenseId, cancellationToken).ConfigureAwait(false);
        if (existing is null) return (false, "License record not found.", null);

        // Enforce permanent revocation: never allow a revoked key to become active again.
        if (existing.Status == LicenseStatus.Revoked || await _issuedLicenseRepository.IsRevokedLocallyAsync(existing.LicenseId, cancellationToken).ConfigureAwait(false))
        {
            await LogUnauthorizedAsync(actor, $"ReactivateRevoked:{existing.LicenseId}", "Attempted to reactivate a permanently revoked license.", cancellationToken).ConfigureAwait(false);
            return (false, "Revoked licenses cannot be reactivated.", existing);
        }

        var now = DateTime.UtcNow;
        var payload = new LicensePayload
        {
            LicenseId = existing.LicenseId,
            LicenseKey = existing.LicenseKey,
            CustomerIdentifier = existing.CustomerIdentifier,
            DeviceFingerprint = existing.DeviceFingerprint,
            IssuedAtUtc = existing.IssuedAtUtc,
            ExpiresAtUtc = existing.ExpiresAtUtc,
            SubscriptionType = existing.SubscriptionType,
            Status = newStatus,
            IssuedByAdminId = actor.Username
        };

        var signedDoc = _signingService.SignLicensePayload(payload);
        var updatedJson = JsonSerializer.Serialize(signedDoc, new JsonSerializerOptions { WriteIndented = true });

        var updated = existing with
        {
            Status = newStatus,
            SignedDocumentJson = updatedJson,
            UpdatedAtUtc = now
        };

        await _issuedLicenseRepository.UpsertAsync(updated, cancellationToken).ConfigureAwait(false);
        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "AdminLicensing",
            Actor = actor.Username,
            Action = $"License{newStatus}",
            Severity = "Info",
            Details = $"Updated license '{existing.LicenseKey}' ({existing.LicenseId}) status to {newStatus}."
        }, cancellationToken).ConfigureAwait(false);

        return (true, $"License '{existing.LicenseKey}' status set to {newStatus}.", updated);
    }

    private async Task LogUnauthorizedAsync(UserAccount actor, string action, string detail, CancellationToken ct)
    {
        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "Security",
            Actor = actor.Username,
            Action = "UnauthorizedOperationBlocked",
            Severity = "Warning",
            Details = $"Blocked {action}: {detail}"
        }, ct).ConfigureAwait(false);
    }
}
