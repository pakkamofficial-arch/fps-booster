using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using Microsoft.Extensions.Logging;

namespace APZZ.Licensing;

/// <summary>
/// Cross-laptop customer licensing service.
/// Communicates with the Central Licensing API, binds the license to the first customer PC,
/// verifies ECDSA P-256 server signatures strictly against the bundled public key,
/// and caches activation securely via Windows DPAPI with a bounded offline grace period.
/// Contains zero private signing keys or admin API credentials.
/// </summary>
public sealed class CentralCustomerLicenseService : ILicenseService, IDisposable
{
    private const int MaxKeyAttemptsBeforeCooldown = 5;
    private static readonly TimeSpan KeyCooldownDuration = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: true) }
    };

    private readonly ILicenseRepository _licenseRepository;
    private readonly IDeviceActivationRepository _deviceActivationRepository;
    private readonly IAuditRepository _auditRepository;
    private readonly ISystemInfoService _systemInfoService;
    private readonly ICustomerLicenseVerifier _verifier;
    private readonly ISecureLicenseKeyStore _keyStore;
    private readonly IAppPathProvider _pathProvider;
    private readonly ILogger<CentralCustomerLicenseService> _logger;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    private int _failedKeyAttempts;
    private DateTime? _keyCooldownUntilUtc;

    public CentralCustomerLicenseService(
        ILicenseRepository licenseRepository,
        IDeviceActivationRepository deviceActivationRepository,
        IAuditRepository auditRepository,
        ISystemInfoService systemInfoService,
        ICustomerLicenseVerifier verifier,
        ISecureLicenseKeyStore keyStore,
        IAppPathProvider pathProvider,
        ILogger<CentralCustomerLicenseService> logger,
        HttpClient? httpClient = null)
    {
        _licenseRepository = licenseRepository;
        _deviceActivationRepository = deviceActivationRepository;
        _auditRepository = auditRepository;
        _systemInfoService = systemInfoService;
        _verifier = verifier;
        _keyStore = keyStore;
        _pathProvider = pathProvider;
        _logger = logger;
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
            _ownsHttpClient = true;
        }
    }

    public async Task<LicenseRecord> GetCurrentStatusAsync(CancellationToken cancellationToken = default)
    {
        var result = await ValidateCurrentLicenseAsync(null, cancellationToken).ConfigureAwait(false);
        return result.Record;
    }

    public async Task<bool?> CheckRemoteLicenseRevokedOrExpiredAsync(
        string? licenseId,
        string? licenseKey,
        string deviceFingerprint,
        CancellationToken cancellationToken = default)
    {
        var config = CustomerClientConfigLoader.Load(_pathProvider);
        if (!CustomerClientConfigLoader.IsConfiguredEndpoint(config.LicensingApiBaseUrl))
        {
            return null;
        }

        var query = !string.IsNullOrWhiteSpace(licenseId)
            ? $"licenseId={Uri.EscapeDataString(licenseId)}&deviceFingerprint={Uri.EscapeDataString(deviceFingerprint)}"
            : $"licenseKey={Uri.EscapeDataString(LicenseKeyGenerator.NormalizeKey(licenseKey))}&deviceFingerprint={Uri.EscapeDataString(deviceFingerprint)}";

        try
        {
            using var resp = await _httpClient.GetAsync(
                $"{config.LicensingApiBaseUrl}/api/v1/customer/licenses/status?{query}",
                cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadFromJsonAsync<CustomerStatusApiResponse>(JsonOptions, cancellationToken).ConfigureAwait(false);
            if (body?.Ok != true || body.License is null) return null;
            return string.Equals(body.License.Status, "Revoked", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(body.License.Status, "Expired", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return null;
        }
    }

    public async Task<ServerConnectivityStatus> CheckServerHealthAsync(CancellationToken cancellationToken = default)
    {
        var config = CustomerClientConfigLoader.Load(_pathProvider);
        if (!CustomerClientConfigLoader.IsConfiguredEndpoint(config.LicensingApiBaseUrl))
        {
            return new ServerConnectivityStatus
            {
                IsConnected = false,
                Endpoint = config.LicensingApiBaseUrl,
                PublicKeyThumbprint = _verifier.PublicKeyThumbprint,
                StatusMessage = "Offline / Server URL not configured (apzz-client.json)"
            };
        }

        try
        {
            using var response = await _httpClient.GetAsync($"{config.LicensingApiBaseUrl}/health", cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new ServerConnectivityStatus
                {
                    IsConnected = false,
                    Endpoint = config.LicensingApiBaseUrl,
                    PublicKeyThumbprint = _verifier.PublicKeyThumbprint,
                    StatusMessage = $"Server unreachable (HTTP {(int)response.StatusCode})"
                };
            }

            var body = await response.Content.ReadFromJsonAsync<HealthApiResponse>(JsonOptions, cancellationToken).ConfigureAwait(false);
            if (body?.Ok != true)
            {
                return new ServerConnectivityStatus
                {
                    IsConnected = false,
                    Endpoint = config.LicensingApiBaseUrl,
                    PublicKeyThumbprint = _verifier.PublicKeyThumbprint,
                    StatusMessage = "Licensing server health check returned unexpected response."
                };
            }

            var keyMatches = string.IsNullOrWhiteSpace(body.PublicKeyThumbprint) ||
                             string.Equals(body.PublicKeyThumbprint, _verifier.PublicKeyThumbprint, StringComparison.OrdinalIgnoreCase);

            return new ServerConnectivityStatus
            {
                IsConnected = true,
                Endpoint = config.LicensingApiBaseUrl,
                ServerUtc = body.ServerUtc,
                PublicKeyThumbprint = body.PublicKeyThumbprint ?? _verifier.PublicKeyThumbprint,
                StatusMessage = keyMatches
                    ? $"Connected to Licensing Server ({config.LicensingApiBaseUrl})"
                    : $"Connected (warning: server key thumbprint mismatch {body.PublicKeyThumbprint})"
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[DiagnosticCode={Code}] Central health probe failed: {Error}",
                LicenseDiagnosticCode.SERVER_UNAVAILABLE, ex.Message);

            return new ServerConnectivityStatus
            {
                IsConnected = false,
                Endpoint = config.LicensingApiBaseUrl,
                PublicKeyThumbprint = _verifier.PublicKeyThumbprint,
                StatusMessage = "Offline / Cannot reach Licensing Server"
            };
        }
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
                DiagnosticCode = LicenseDiagnosticCode.INVALID_KEY_FORMAT,
                Message = $"Too many failed activation attempts. Wait {seconds}s before retrying.",
                Record = new LicenseRecord { Status = LicenseStatus.Unlicensed, MachineFingerprint = fingerprint }
            };
        }

        var normalized = LicenseKeyGenerator.NormalizeKey(licenseKey);
        if (!LicenseKeyGenerator.IsValidFiveLetterFormat(normalized))
        {
            await RecordFailedAttemptAsync("INVALID_KEY_FORMAT", "Entered license key does not match 5-letter format.", now, cancellationToken).ConfigureAwait(false);
            return new LicenseValidationResult
            {
                IsValid = false,
                Status = LicenseStatus.Invalid,
                DiagnosticCode = LicenseDiagnosticCode.INVALID_KEY_FORMAT,
                Message = "Enter a valid 5-letter uppercase license key (e.g. QWERT).",
                Record = new LicenseRecord { Status = LicenseStatus.Invalid, MachineFingerprint = fingerprint }
            };
        }

        var config = CustomerClientConfigLoader.Load(_pathProvider);
        if (!CustomerClientConfigLoader.IsConfiguredEndpoint(config.LicensingApiBaseUrl))
        {
            _logger.LogWarning("[DiagnosticCode={Code}] Activation attempted without configured server endpoint.",
                LicenseDiagnosticCode.SERVER_UNAVAILABLE);
            return new LicenseValidationResult
            {
                IsValid = false,
                Status = LicenseStatus.Invalid,
                DiagnosticCode = LicenseDiagnosticCode.SERVER_UNAVAILABLE,
                Message = "Central licensing server is not configured. Contact your APZZ administrator.",
                Record = new LicenseRecord { Status = LicenseStatus.Unlicensed, MachineFingerprint = fingerprint }
            };
        }

        ApiLicenseResponse? apiResponse;
        try
        {
            using var response = await _httpClient.PostAsJsonAsync(
                $"{config.LicensingApiBaseUrl}/api/v1/customer/licenses/activate",
                new
                {
                    licenseKey = normalized,
                    deviceFingerprint = fingerprint,
                    machineName = Environment.MachineName
                },
                cancellationToken).ConfigureAwait(false);

            apiResponse = await response.Content.ReadFromJsonAsync<ApiLicenseResponse>(JsonOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[DiagnosticCode={Code}] Activation request failed: {Message}",
                LicenseDiagnosticCode.SERVER_UNAVAILABLE, ex.Message);

            return new LicenseValidationResult
            {
                IsValid = false,
                Status = LicenseStatus.Invalid,
                DiagnosticCode = LicenseDiagnosticCode.SERVER_UNAVAILABLE,
                Message = "Unable to contact the licensing server. Check your internet connection and try again.",
                Record = new LicenseRecord { Status = LicenseStatus.Unlicensed, MachineFingerprint = fingerprint }
            };
        }

        if (apiResponse is null)
        {
            return new LicenseValidationResult
            {
                IsValid = false,
                Status = LicenseStatus.Invalid,
                DiagnosticCode = LicenseDiagnosticCode.SERVER_UNAVAILABLE,
                Message = "Received an invalid response from the licensing server.",
                Record = new LicenseRecord { Status = LicenseStatus.Invalid, MachineFingerprint = fingerprint }
            };
        }

        var code = ParseDiagnosticCode(apiResponse.DiagnosticCode, apiResponse.Ok);
        if (!apiResponse.Ok || apiResponse.SignedDocument is null)
        {
            if (code is LicenseDiagnosticCode.LICENSE_NOT_FOUND or LicenseDiagnosticCode.INVALID_KEY_FORMAT)
            {
                await RecordFailedAttemptAsync(code.ToString(), $"Server rejected key activation ({code}).", now, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await InsertSanitizedAuditAsync("ActivationRejected", "Warning", $"Server rejected activation [{code}].", cancellationToken).ConfigureAwait(false);
            }

            _logger.LogWarning("[DiagnosticCode={Code}] Activation rejected for device {Fingerprint}: {Message}",
                code, fingerprint, apiResponse.Message);

            return new LicenseValidationResult
            {
                IsValid = false,
                Status = MapStatusFromCode(code),
                DiagnosticCode = code,
                ServerUtc = apiResponse.ServerUtc,
                CanRequestControlledRecovery = code is LicenseDiagnosticCode.DEVICE_ALREADY_BOUND or LicenseDiagnosticCode.DEVICE_FINGERPRINT_MISMATCH,
                Message = BuildCustomerFriendlyMessage(code, apiResponse.Message),
                Record = new LicenseRecord { Status = MapStatusFromCode(code), LicenseKey = normalized, MachineFingerprint = fingerprint }
            };
        }

        var signedJson = JsonSerializer.Serialize(apiResponse.SignedDocument, new JsonSerializerOptions
        {
            Converters = { new JsonStringEnumConverter() }
        });

        var effectiveNow = utcNowOverride?.ToUniversalTime() ?? apiResponse.ServerUtc ?? now;
        var watermark = await _deviceActivationRepository.GetMonotonicClockWatermarkUtcAsync(cancellationToken).ConfigureAwait(false);
        var verifyResult = _verifier.VerifySignedDocument(signedJson, fingerprint, effectiveNow, watermark);

        if (!verifyResult.IsValid)
        {
            _logger.LogError("[DiagnosticCode={Code}] Cryptographic signature verification failed on server activation payload!",
                verifyResult.DiagnosticCode);
            await InsertSanitizedAuditAsync("ActivationRejected", "Error", $"Signature verification failed [{verifyResult.DiagnosticCode}].", cancellationToken).ConfigureAwait(false);

            return verifyResult with
            {
                ServerUtc = apiResponse.ServerUtc,
                Message = verifyResult.DiagnosticCode == LicenseDiagnosticCode.INVALID_SIGNATURE
                    ? "License activation signature failed authenticity verification."
                    : verifyResult.Message
            };
        }

        _failedKeyAttempts = 0;
        _keyCooldownUntilUtc = null;

        var graceHours = apiResponse.OfflineGraceHours > 0 ? apiResponse.OfflineGraceHours : config.OfflineGraceHours;
        var activeRecord = verifyResult.Record with
        {
            LicenseKey = normalized,
            MachineFingerprint = fingerprint,
            SignedDocumentJson = signedJson,
            ActivatedAtUtc = apiResponse.License?.ActivatedAtUtc ?? effectiveNow
        };

        await PersistActivatedStateAsync(activeRecord, signedJson, effectiveNow, graceHours, cancellationToken).ConfigureAwait(false);
        await InsertSanitizedAuditAsync("CentralLicenseActivated", "Info",
            $"Activated {activeRecord.SubscriptionType} license ({activeRecord.LicenseId}) on device {fingerprint} [DiagnosticCode=ACTIVATION_SUCCESS].",
            cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("[DiagnosticCode={Code}] Activated license {LicenseId} on {Fingerprint}",
            LicenseDiagnosticCode.ACTIVATION_SUCCESS, activeRecord.LicenseId, fingerprint);

        return new LicenseValidationResult
        {
            IsValid = true,
            Status = LicenseStatus.Activated,
            DiagnosticCode = LicenseDiagnosticCode.ACTIVATION_SUCCESS,
            ServerUtc = effectiveNow,
            OfflineGraceEndsAtUtc = ComputeEffectiveGraceEnd(effectiveNow, graceHours, activeRecord.ExpiresAtUtc),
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
        var config = CustomerClientConfigLoader.Load(_pathProvider);

        var dpapiCache = _keyStore.LoadActivationCache();
        var dbRecord = await _licenseRepository.GetActiveLicenseAsync(cancellationToken).ConfigureAwait(false);

        var signedJson = dpapiCache?.SignedDocumentJson ?? dbRecord?.SignedDocumentJson;
        if (string.IsNullOrWhiteSpace(signedJson))
        {
            return new LicenseValidationResult
            {
                IsValid = false,
                Status = LicenseStatus.Unlicensed,
                DiagnosticCode = LicenseDiagnosticCode.NONE,
                Message = "Enter your 5-letter license key and click Activate.",
                Record = new LicenseRecord { Status = LicenseStatus.Unlicensed, MachineFingerprint = fingerprint }
            };
        }

        var localVerification = _verifier.VerifySignedDocument(signedJson, fingerprint, now, watermark);
        if (!localVerification.IsValid)
        {
            _logger.LogWarning("[DiagnosticCode={Code}] Local license verification failed: {Message}",
                localVerification.DiagnosticCode, localVerification.Message);

            if (localVerification.Status == LicenseStatus.ClockRollbackDetected)
            {
                await InsertSanitizedAuditAsync("ClockRollbackDetected", "Warning", localVerification.Message, cancellationToken).ConfigureAwait(false);
            }

            return localVerification;
        }

        // Re-check with central server whenever configured to catch immediate revocations and refresh grace window
        if (CustomerClientConfigLoader.IsConfiguredEndpoint(config.LicensingApiBaseUrl))
        {
            try
            {
                using var response = await _httpClient.PostAsJsonAsync(
                    $"{config.LicensingApiBaseUrl}/api/v1/customer/licenses/validate",
                    new
                    {
                        licenseId = localVerification.Record.LicenseId,
                        licenseKey = !string.IsNullOrWhiteSpace(localVerification.Record.LicenseKey)
                            ? localVerification.Record.LicenseKey
                            : (dpapiCache?.LicenseKey ?? dbRecord?.LicenseKey ?? string.Empty),
                        deviceFingerprint = fingerprint
                    },
                    cancellationToken).ConfigureAwait(false);

                var apiResponse = await response.Content.ReadFromJsonAsync<ApiLicenseResponse>(JsonOptions, cancellationToken).ConfigureAwait(false);
                if (apiResponse is not null)
                {
                    var code = ParseDiagnosticCode(apiResponse.DiagnosticCode, apiResponse.Ok);
                    if (!apiResponse.Ok || apiResponse.SignedDocument is null)
                    {
                        _logger.LogWarning("[DiagnosticCode={Code}] Central re-validation rejected license {LicenseId}: {Message}",
                            code, localVerification.Record.LicenseId, apiResponse.Message);

                        if (code is LicenseDiagnosticCode.LICENSE_REVOKED or LicenseDiagnosticCode.LICENSE_EXPIRED or LicenseDiagnosticCode.DEVICE_ALREADY_BOUND or LicenseDiagnosticCode.DEVICE_FINGERPRINT_MISMATCH)
                        {
                            _keyStore.ClearActivationCache();
                            await _licenseRepository.SaveLicenseAsync(localVerification.Record with { Status = MapStatusFromCode(code) }, cancellationToken).ConfigureAwait(false);
                        }

                        return new LicenseValidationResult
                        {
                            IsValid = false,
                            Status = MapStatusFromCode(code),
                            DiagnosticCode = code,
                            ServerUtc = apiResponse.ServerUtc,
                            CanRequestControlledRecovery = code is LicenseDiagnosticCode.DEVICE_ALREADY_BOUND or LicenseDiagnosticCode.DEVICE_FINGERPRINT_MISMATCH,
                            Message = BuildCustomerFriendlyMessage(code, apiResponse.Message),
                            Record = localVerification.Record with { Status = MapStatusFromCode(code) }
                        };
                    }

                    var freshJson = JsonSerializer.Serialize(apiResponse.SignedDocument, new JsonSerializerOptions
                    {
                        Converters = { new JsonStringEnumConverter() }
                    });
                    var checkUtc = utcNowOverride?.ToUniversalTime() ?? apiResponse.ServerUtc ?? now;
                    var freshVerify = _verifier.VerifySignedDocument(freshJson, fingerprint, checkUtc, watermark);
                    if (!freshVerify.IsValid)
                    {
                        return freshVerify with { ServerUtc = apiResponse.ServerUtc };
                    }

                    var graceHours = apiResponse.OfflineGraceHours > 0 ? apiResponse.OfflineGraceHours : config.OfflineGraceHours;
                    var refreshed = freshVerify.Record with
                    {
                        LicenseKey = !string.IsNullOrWhiteSpace(freshVerify.Record.LicenseKey) ? freshVerify.Record.LicenseKey : (dpapiCache?.LicenseKey ?? dbRecord?.LicenseKey ?? string.Empty),
                        MachineFingerprint = fingerprint,
                        SignedDocumentJson = freshJson,
                        ActivatedAtUtc = apiResponse.License?.ActivatedAtUtc ?? dpapiCache?.LastServerVerifiedUtc ?? checkUtc
                    };

                    await PersistActivatedStateAsync(refreshed, freshJson, checkUtc, graceHours, cancellationToken).ConfigureAwait(false);
                    return new LicenseValidationResult
                    {
                        IsValid = true,
                        Status = LicenseStatus.Activated,
                        DiagnosticCode = LicenseDiagnosticCode.ACTIVATION_SUCCESS,
                        ServerUtc = checkUtc,
                        OfflineGraceEndsAtUtc = ComputeEffectiveGraceEnd(checkUtc, graceHours, refreshed.ExpiresAtUtc),
                        Message = "License Verified (Server Synced)",
                        Record = refreshed
                    };
                }
            }
            catch (Exception ex)
            {
                _logger.LogInformation("[DiagnosticCode={Code}] Central server unavailable during startup/recheck; checking bounded DPAPI offline grace window: {Error}",
                    LicenseDiagnosticCode.SERVER_UNAVAILABLE, ex.Message);
            }
        }

        // Bounded offline grace path: only valid when DPAPI cache exists AND is within LastServerVerifiedUtc + OfflineGraceHours AND not expired
        if (dpapiCache is null || !string.Equals(dpapiCache.DeviceFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return new LicenseValidationResult
            {
                IsValid = false,
                Status = LicenseStatus.Invalid,
                DiagnosticCode = LicenseDiagnosticCode.SERVER_UNAVAILABLE,
                Message = "Online verification with the licensing server is required before continuing.",
                Record = localVerification.Record with { Status = LicenseStatus.Invalid }
            };
        }

        var effectiveGraceHours = dpapiCache.OfflineGraceHours > 0 ? dpapiCache.OfflineGraceHours : config.OfflineGraceHours;
        var graceEndsUtc = ComputeEffectiveGraceEnd(dpapiCache.LastServerVerifiedUtc, effectiveGraceHours, localVerification.Record.ExpiresAtUtc);
        if (now <= graceEndsUtc)
        {
            await _deviceActivationRepository.AdvanceMonotonicClockWatermarkUtcAsync(now, cancellationToken).ConfigureAwait(false);
            return new LicenseValidationResult
            {
                IsValid = true,
                Status = LicenseStatus.Activated,
                DiagnosticCode = LicenseDiagnosticCode.ACTIVATION_SUCCESS,
                IsOfflineGraceActive = true,
                OfflineGraceEndsAtUtc = graceEndsUtc,
                Message = $"License Active (Offline Grace until {graceEndsUtc:yyyy-MM-dd HH:mm} UTC — immediate revocation checks require internet).",
                Record = localVerification.Record with
                {
                    LicenseKey = !string.IsNullOrWhiteSpace(localVerification.Record.LicenseKey) ? localVerification.Record.LicenseKey : dpapiCache.LicenseKey,
                    MachineFingerprint = fingerprint
                }
            };
        }

        return new LicenseValidationResult
        {
            IsValid = false,
            Status = LicenseStatus.Invalid,
            DiagnosticCode = LicenseDiagnosticCode.SERVER_UNAVAILABLE,
            OfflineGraceEndsAtUtc = graceEndsUtc,
            Message = "Offline grace period expired. Connect to the internet so APZZ ULTIMATE can re-verify your license.",
            Record = localVerification.Record with { Status = LicenseStatus.Invalid }
        };
    }

    public async Task<LicenseValidationResult> ImportSignedLicenseAsync(
        string signedLicenseJson,
        DateTime? utcNowOverride = null,
        CancellationToken cancellationToken = default)
    {
        var now = utcNowOverride?.ToUniversalTime() ?? DateTime.UtcNow;
        var fingerprint = _systemInfoService.GetMachineFingerprint();
        var watermark = await _deviceActivationRepository.GetMonotonicClockWatermarkUtcAsync(cancellationToken).ConfigureAwait(false);
        var verify = _verifier.VerifySignedDocument(signedLicenseJson, fingerprint, now, watermark);
        if (!verify.IsValid)
        {
            return verify;
        }

        var config = CustomerClientConfigLoader.Load(_pathProvider);
        await PersistActivatedStateAsync(verify.Record with { SignedDocumentJson = signedLicenseJson }, signedLicenseJson, now, config.OfflineGraceHours, cancellationToken).ConfigureAwait(false);
        return verify with
        {
            DiagnosticCode = LicenseDiagnosticCode.ACTIVATION_SUCCESS,
            OfflineGraceEndsAtUtc = ComputeEffectiveGraceEnd(now, config.OfflineGraceHours, verify.Record.ExpiresAtUtc)
        };
    }

    public Task<string> ExportLicenseRequestAsync(
        string customerIdentifier,
        SubscriptionType requestedType,
        DateTime? customExpiryUtc = null,
        bool isRecovery = false,
        string previousLicenseId = "",
        CancellationToken cancellationToken = default)
    {
        var request = new LicenseRequestDocument
        {
            CustomerIdentifier = string.IsNullOrWhiteSpace(customerIdentifier) ? Environment.MachineName : customerIdentifier.Trim(),
            DeviceFingerprint = _systemInfoService.GetMachineFingerprint(),
            RequestedSubscription = requestedType,
            RequestedCustomExpiryUtc = customExpiryUtc?.ToUniversalTime(),
            IsRecoveryRequest = isRecovery,
            PreviousLicenseId = previousLicenseId,
            CreatedAtUtc = DateTime.UtcNow
        };
        return Task.FromResult(JsonSerializer.Serialize(request, new JsonSerializerOptions { WriteIndented = true, Converters = { new JsonStringEnumConverter() } }));
    }

    public async Task DeactivateAsync(CancellationToken cancellationToken = default)
    {
        _keyStore.ClearActivationCache();
        await _licenseRepository.ClearLicenseAsync(cancellationToken).ConfigureAwait(false);
        await InsertSanitizedAuditAsync("LicenseDeactivated", "Info", "Cleared local device activation cache.", cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private async Task PersistActivatedStateAsync(
        LicenseRecord activeRecord,
        string signedJson,
        DateTime verifiedAtUtc,
        int graceHours,
        CancellationToken cancellationToken)
    {
        _keyStore.SaveActivationCache(new SealedCustomerActivationCache
        {
            LicenseId = activeRecord.LicenseId,
            LicenseKey = activeRecord.LicenseKey,
            DeviceFingerprint = activeRecord.MachineFingerprint,
            SignedDocumentJson = signedJson,
            LastServerVerifiedUtc = verifiedAtUtc,
            ExpiresAtUtc = activeRecord.ExpiresAtUtc,
            OfflineGraceHours = graceHours,
            IssuedByAdminId = activeRecord.IssuedByAdminId,
            SubscriptionType = activeRecord.SubscriptionType
        });

        await _licenseRepository.SaveLicenseAsync(activeRecord, cancellationToken).ConfigureAwait(false);
        await _deviceActivationRepository.AdvanceMonotonicClockWatermarkUtcAsync(verifiedAtUtc, cancellationToken).ConfigureAwait(false);
        await _deviceActivationRepository.UpsertActivationAsync(new DeviceActivationRecord
        {
            LicenseId = activeRecord.LicenseId,
            DeviceFingerprint = activeRecord.MachineFingerprint,
            ActivatedAtUtc = activeRecord.ActivatedAtUtc == default ? verifiedAtUtc : activeRecord.ActivatedAtUtc,
            LastValidatedUtc = verifiedAtUtc,
            LastObservedUtc = verifiedAtUtc,
            Status = LicenseStatus.Activated,
            ValidationMessage = "License Activated Successfully"
        }, cancellationToken).ConfigureAwait(false);
    }

    private static DateTime ComputeEffectiveGraceEnd(DateTime lastVerifiedUtc, int graceHours, DateTime? expiresAtUtc)
    {
        var graceEnd = lastVerifiedUtc.AddHours(Math.Max(1, graceHours));
        if (expiresAtUtc.HasValue && expiresAtUtc.Value < graceEnd)
        {
            return expiresAtUtc.Value;
        }
        return graceEnd;
    }

    private async Task RecordFailedAttemptAsync(string diagnosticCode, string details, DateTime now, CancellationToken cancellationToken)
    {
        _failedKeyAttempts++;
        if (_failedKeyAttempts >= MaxKeyAttemptsBeforeCooldown)
        {
            _failedKeyAttempts = 0;
            _keyCooldownUntilUtc = now.Add(KeyCooldownDuration);
        }

        await InsertSanitizedAuditAsync("ActivationRejected", "Warning", $"[DiagnosticCode={diagnosticCode}] {details}", cancellationToken).ConfigureAwait(false);
    }

    private Task InsertSanitizedAuditAsync(string action, string severity, string details, CancellationToken cancellationToken)
    {
        return _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "Licensing",
            Actor = Environment.MachineName,
            Action = action,
            Severity = severity,
            Details = details
        }, cancellationToken);
    }

    private static LicenseDiagnosticCode ParseDiagnosticCode(string? raw, bool ok)
    {
        if (ok) return LicenseDiagnosticCode.ACTIVATION_SUCCESS;
        if (string.IsNullOrWhiteSpace(raw)) return LicenseDiagnosticCode.DATABASE_ERROR;
        return Enum.TryParse<LicenseDiagnosticCode>(raw.Trim(), ignoreCase: true, out var parsed)
            ? parsed
            : LicenseDiagnosticCode.DATABASE_ERROR;
    }

    private static LicenseStatus MapStatusFromCode(LicenseDiagnosticCode code) => code switch
    {
        LicenseDiagnosticCode.ACTIVATION_SUCCESS => LicenseStatus.Activated,
        LicenseDiagnosticCode.LICENSE_EXPIRED => LicenseStatus.Expired,
        LicenseDiagnosticCode.LICENSE_REVOKED => LicenseStatus.Revoked,
        LicenseDiagnosticCode.DEVICE_ALREADY_BOUND => LicenseStatus.DeviceMismatch,
        LicenseDiagnosticCode.DEVICE_FINGERPRINT_MISMATCH => LicenseStatus.DeviceMismatch,
        LicenseDiagnosticCode.INVALID_SIGNATURE => LicenseStatus.InvalidSignature,
        _ => LicenseStatus.Invalid
    };

    private static string BuildCustomerFriendlyMessage(LicenseDiagnosticCode code, string? serverMessage) => code switch
    {
        LicenseDiagnosticCode.LICENSE_NOT_FOUND => "License key not found. Verify the 5-letter key sent by your administrator.",
        LicenseDiagnosticCode.INVALID_KEY_FORMAT => "Enter a valid 5-letter uppercase license key (e.g. QWERT).",
        LicenseDiagnosticCode.INVALID_SIGNATURE => "License verification failed signature authenticity checks.",
        LicenseDiagnosticCode.LICENSE_EXPIRED => "This license has expired. Contact your administrator for renewal.",
        LicenseDiagnosticCode.LICENSE_REVOKED => "This license has been revoked by an administrator.",
        LicenseDiagnosticCode.DEVICE_ALREADY_BOUND => "This license key is already activated on another computer.",
        LicenseDiagnosticCode.DEVICE_FINGERPRINT_MISMATCH => "This license is bound to a different computer.",
        LicenseDiagnosticCode.SERVER_UNAVAILABLE => "Unable to reach the licensing server right now. Check your internet connection.",
        LicenseDiagnosticCode.DATABASE_ERROR => "The licensing server encountered a temporary error. Please try again.",
        LicenseDiagnosticCode.ACTIVATION_SUCCESS => "License Activated Successfully",
        _ => string.IsNullOrWhiteSpace(serverMessage) ? "Activation Failed" : serverMessage
    };

    private sealed class HealthApiResponse
    {
        public bool Ok { get; set; }
        public DateTime? ServerUtc { get; set; }
        public string? PublicKeyThumbprint { get; set; }
    }

    private sealed class ApiLicenseResponse
    {
        public bool Ok { get; set; }
        public string? DiagnosticCode { get; set; }
        public string? Message { get; set; }
        public DateTime? ServerUtc { get; set; }
        public int OfflineGraceHours { get; set; }
        public SignedLicenseDocument? SignedDocument { get; set; }
        public ApiLicenseSummary? License { get; set; }
    }

    private sealed class ApiLicenseSummary
    {
        public string? LicenseId { get; set; }
        public string? LicenseKey { get; set; }
        public DateTime? ActivatedAtUtc { get; set; }
    }

    private sealed class CustomerStatusApiResponse
    {
        public bool Ok { get; set; }
        public CustomerStatusDto? License { get; set; }
    }

    private sealed class CustomerStatusDto
    {
        public string? LicenseId { get; set; }
        public string? Status { get; set; }
        public bool DeviceBound { get; set; }
    }
}
