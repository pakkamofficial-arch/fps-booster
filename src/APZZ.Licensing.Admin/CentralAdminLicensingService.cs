using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using Microsoft.Extensions.Logging;

namespace APZZ.Licensing.Admin;

public interface ICentralAdminSyncService
{
    Task<ServerConnectivityStatus> TestConnectionAsync(CancellationToken cancellationToken = default);
    Task<(bool Success, string Message, IReadOnlyList<IssuedLicenseRecord> Licenses, AdminDashboardMetrics? Metrics)> FetchAllLicensesAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AuditLogEntry>?> FetchAuditLogsAsync(int limit = 200, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AuditLogEntry>?>(null);
}

/// <summary>
/// Admin Console licensing backend connected to the Central PostgreSQL Licensing API.
/// Generates UNUSED 5-letter keys stored centrally (never bound to the Admin PC),
/// enforces the 5-admin RBAC permission model before API calls, and caches state locally without SQLite.
/// </summary>
public sealed class CentralAdminLicensingService : IAdminLicensingService, ICentralAdminSyncService, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: true) }
    };

    private readonly IIssuedLicenseRepository _issuedLicenseRepository;
    private readonly IAuditRepository _auditRepository;
    private readonly IAdminCentralServerConfigStore _configStore;
    private readonly AdminApiSessionContext? _sessionContext;
    private readonly AdminLicensingService _localLegacyFallback;
    private readonly ILogger<CentralAdminLicensingService> _logger;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    public CentralAdminLicensingService(
        IIssuedLicenseRepository issuedLicenseRepository,
        IAuditRepository auditRepository,
        IAdminCentralServerConfigStore configStore,
        AdminLicensingService localLegacyFallback,
        ILogger<CentralAdminLicensingService> logger,
        HttpClient? httpClient = null,
        AdminApiSessionContext? sessionContext = null)
    {
        _issuedLicenseRepository = issuedLicenseRepository;
        _auditRepository = auditRepository;
        _configStore = configStore;
        _sessionContext = sessionContext;
        _localLegacyFallback = localLegacyFallback;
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

    public async Task<ServerConnectivityStatus> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        var cfg = _configStore.Load();
        var bearer = ResolveBearerToken(cfg);
        if (string.IsNullOrWhiteSpace(cfg.ServerBaseUrl) || string.IsNullOrWhiteSpace(bearer))
        {
            return new ServerConnectivityStatus
            {
                IsConnected = false,
                Endpoint = cfg.ServerBaseUrl,
                StatusMessage = "Configure Central Server URL and Admin API Token (or sign in) in Settings."
            };
        }

        try
        {
            using var req = CreateAdminRequest(HttpMethod.Get, $"{cfg.ServerBaseUrl}/api/v1/admin/public-key", bearer);
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                return new ServerConnectivityStatus
                {
                    IsConnected = false,
                    Endpoint = cfg.ServerBaseUrl,
                    StatusMessage = "Connected to server, but Admin API Token was rejected (401 Unauthorized)."
                };
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new ServerConnectivityStatus
                {
                    IsConnected = false,
                    Endpoint = cfg.ServerBaseUrl,
                    StatusMessage = $"Server returned HTTP {(int)resp.StatusCode}."
                };
            }

            var body = await resp.Content.ReadFromJsonAsync<AdminPublicKeyResponse>(JsonOptions, cancellationToken).ConfigureAwait(false);
            return new ServerConnectivityStatus
            {
                IsConnected = true,
                Endpoint = cfg.ServerBaseUrl,
                PublicKeyThumbprint = body?.PublicKeyThumbprint ?? string.Empty,
                StatusMessage = $"Connected to Central Licensing Server ({cfg.ServerBaseUrl})"
            };
        }
        catch (Exception ex)
        {
            return new ServerConnectivityStatus
            {
                IsConnected = false,
                Endpoint = cfg.ServerBaseUrl,
                StatusMessage = $"Unreachable: {ex.Message}"
            };
        }
    }

    public async Task<(bool Success, string Message, IReadOnlyList<IssuedLicenseRecord> Licenses, AdminDashboardMetrics? Metrics)> FetchAllLicensesAsync(
        CancellationToken cancellationToken = default)
    {
        var cfg = _configStore.Load();
        var bearer = ResolveBearerToken(cfg);
        if (string.IsNullOrWhiteSpace(cfg.ServerBaseUrl) || string.IsNullOrWhiteSpace(bearer))
        {
            return (false, "Central Licensing Server not configured; showing local cache.", Array.Empty<IssuedLicenseRecord>(), null);
        }

        try
        {
            using var req = CreateAdminRequest(HttpMethod.Get, $"{cfg.ServerBaseUrl}/api/v1/admin/licenses", bearer);
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            var body = await resp.Content.ReadFromJsonAsync<AdminListLicensesResponse>(JsonOptions, cancellationToken).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode || body?.Ok != true || body.Items is null)
            {
                return (false, body?.Message ?? $"Server returned HTTP {(int)resp.StatusCode}.", Array.Empty<IssuedLicenseRecord>(), null);
            }

            var mapped = new List<IssuedLicenseRecord>(body.Items.Count);
            foreach (var dto in body.Items)
            {
                var record = MapToRecord(dto);
                mapped.Add(record);
                await _issuedLicenseRepository.UpsertAsync(record, cancellationToken).ConfigureAwait(false);
                if (record.Status == LicenseStatus.Revoked)
                {
                    await _issuedLicenseRepository.MarkRevokedLocallyAsync(record.LicenseId, record.RevocationReason, record.RevokedBy, cancellationToken).ConfigureAwait(false);
                }
            }

            return (true, $"Synchronized {mapped.Count} licenses from central server.", mapped, body.Metrics);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Central license sync unavailable: {Error}", ex.Message);
            return (false, $"Central server sync failed ({ex.Message}); showing local cache.", Array.Empty<IssuedLicenseRecord>(), null);
        }
    }

    public async Task<IReadOnlyList<AuditLogEntry>?> FetchAuditLogsAsync(int limit = 200, CancellationToken cancellationToken = default)
    {
        var cfg = _configStore.Load();
        var bearer = ResolveBearerToken(cfg);
        if (string.IsNullOrWhiteSpace(cfg.ServerBaseUrl) || string.IsNullOrWhiteSpace(bearer))
        {
            return null;
        }

        try
        {
            using var req = CreateAdminRequest(HttpMethod.Get, $"{cfg.ServerBaseUrl}/api/v1/admin/audit-logs?limit={Math.Clamp(limit, 1, 500)}", bearer);
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadFromJsonAsync<AdminAuditListResponse>(JsonOptions, cancellationToken).ConfigureAwait(false);
            return body?.Ok == true ? body.Items : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<(bool Success, string Message, IssuedLicenseRecord? Record)> GenerateFiveLetterLicenseAsync(
        UserAccount actor,
        SubscriptionType subscriptionType,
        CancellationToken cancellationToken = default)
    {
        if (!actor.IsActive || !actor.Permissions.HasFlag(AdminPermission.IssueLicense))
        {
            await LogUnauthorizedAsync(actor, "GenerateFiveLetterLicense", "Missing IssueLicense permission.", cancellationToken).ConfigureAwait(false);
            return (false, $"Unauthorized: '{actor.Username}' cannot generate licenses.", null);
        }

        var cfg = _configStore.Load();
        var bearer = ResolveBearerToken(cfg);
        if (string.IsNullOrWhiteSpace(cfg.ServerBaseUrl) || string.IsNullOrWhiteSpace(bearer))
        {
            return (false, "Central Licensing Server URL and Admin API Token are required in Settings so customer PCs can activate generated keys.", null);
        }

        try
        {
            using var req = CreateAdminRequest(HttpMethod.Post, $"{cfg.ServerBaseUrl}/api/v1/admin/licenses", bearer);
            req.Content = JsonContent.Create(new
            {
                adminId = actor.Username,
                subscriptionType = subscriptionType.ToString()
            });

            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            var body = await resp.Content.ReadFromJsonAsync<AdminSingleLicenseResponse>(JsonOptions, cancellationToken).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode || body?.Ok != true || body.License is null)
            {
                var errMsg = body?.Message ?? $"Central server rejected generation (HTTP {(int)resp.StatusCode}).";
                _logger.LogWarning("Central GenerateLicense failed for {Admin}: {Error}", actor.Username, errMsg);
                return (false, errMsg, null);
            }

            var record = MapToRecord(body.License);
            await _issuedLicenseRepository.UpsertAsync(record, cancellationToken).ConfigureAwait(false);

            await _auditRepository.InsertAsync(new AuditLogEntry
            {
                Category = "AdminLicensing",
                Actor = actor.Username,
                Action = "CentralFiveLetterLicenseGenerated",
                Severity = "Info",
                Details = $"Generated {record.ValidityDisplay} UNUSED central key '{record.LicenseKey}' ({record.LicenseId}). Device binding deferred to first customer activation."
            }, cancellationToken).ConfigureAwait(false);

            return (true, $"Generated {record.ValidityDisplay} license key: {record.LicenseKey} (Status: UNUSED — send only this 5-letter key to customer)", record);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Central GenerateLicense error for {Admin}", actor.Username);
            return (false, $"Central server communication failed: {ex.Message}", null);
        }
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

        var cfg = _configStore.Load();
        var bearer = ResolveBearerToken(cfg);
        if (string.IsNullOrWhiteSpace(cfg.ServerBaseUrl) || string.IsNullOrWhiteSpace(bearer))
        {
            return (false, "Central Licensing Server URL and Admin API Token are required to revoke keys centrally.", null);
        }

        try
        {
            using var req = CreateAdminRequest(
                HttpMethod.Post,
                $"{cfg.ServerBaseUrl}/api/v1/admin/licenses/{Uri.EscapeDataString(licenseId)}/revoke",
                bearer);
            req.Content = JsonContent.Create(new
            {
                adminId = actor.Username,
                reason = string.IsNullOrWhiteSpace(reason) ? $"Revoked by {actor.Username}" : reason.Trim()
            });

            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            var body = await resp.Content.ReadFromJsonAsync<AdminSingleLicenseResponse>(JsonOptions, cancellationToken).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode || body?.Ok != true || body.License is null)
            {
                return (false, body?.Message ?? $"Revoke failed (HTTP {(int)resp.StatusCode}).", null);
            }

            var updated = MapToRecord(body.License);
            await _issuedLicenseRepository.UpsertAsync(updated, cancellationToken).ConfigureAwait(false);
            await _issuedLicenseRepository.MarkRevokedLocallyAsync(updated.LicenseId, updated.RevocationReason, actor.Username, cancellationToken).ConfigureAwait(false);

            await _auditRepository.InsertAsync(new AuditLogEntry
            {
                Category = "AdminLicensing",
                Actor = actor.Username,
                Action = "CentralLicenseRevoked",
                Severity = "Warning",
                Details = $"Revoked license key '{updated.LicenseKey}' ({updated.LicenseId}). Reason: {updated.RevocationReason}"
            }, cancellationToken).ConfigureAwait(false);

            return (true, $"License '{updated.LicenseKey}' permanently revoked on Central Server.", updated);
        }
        catch (Exception ex)
        {
            return (false, $"Central server communication failed: {ex.Message}", null);
        }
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

        var cfg = _configStore.Load();
        var bearer = ResolveBearerToken(cfg);
        if (string.IsNullOrWhiteSpace(cfg.ServerBaseUrl) || string.IsNullOrWhiteSpace(bearer))
        {
            return (false, "Central Licensing Server URL and Admin API Token are required to reset device bindings.", null);
        }

        try
        {
            using var req = CreateAdminRequest(
                HttpMethod.Post,
                $"{cfg.ServerBaseUrl}/api/v1/admin/licenses/{Uri.EscapeDataString(licenseId)}/reset-device",
                bearer);
            req.Content = JsonContent.Create(new { adminId = actor.Username });

            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            var body = await resp.Content.ReadFromJsonAsync<AdminSingleLicenseResponse>(JsonOptions, cancellationToken).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode || body?.Ok != true || body.License is null)
            {
                return (false, body?.Message ?? $"Device reset failed (HTTP {(int)resp.StatusCode}).", null);
            }

            var updated = MapToRecord(body.License);
            await _issuedLicenseRepository.UpsertAsync(updated, cancellationToken).ConfigureAwait(false);

            await _auditRepository.InsertAsync(new AuditLogEntry
            {
                Category = "AdminLicensing",
                Actor = actor.Username,
                Action = "CentralLicenseDeviceReset",
                Severity = "Warning",
                Details = $"Cleared 1-PC binding on central license '{updated.LicenseKey}' ({updated.LicenseId}). Status is now UNUSED."
            }, cancellationToken).ConfigureAwait(false);

            return (true, body.Message ?? $"Device binding cleared for {updated.LicenseKey}.", updated);
        }
        catch (Exception ex)
        {
            return (false, $"Central server communication failed: {ex.Message}", null);
        }
    }

    public Task<(bool Success, string Message, IssuedLicenseRecord? Record)> CreateAndSignLicenseAsync(
        UserAccount actor, string customerIdentifier, string deviceFingerprint, SubscriptionType subscriptionType,
        DateTime? customExpiryUtc = null, CancellationToken cancellationToken = default)
        => _localLegacyFallback.CreateAndSignLicenseAsync(actor, customerIdentifier, deviceFingerprint, subscriptionType, customExpiryUtc, cancellationToken);

    public Task<(bool Success, string Message, IssuedLicenseRecord? Record)> UpdateLicenseExpiryAsync(
        UserAccount actor, string licenseId, SubscriptionType newSubscriptionType, DateTime? newCustomExpiryUtc,
        CancellationToken cancellationToken = default)
        => _localLegacyFallback.UpdateLicenseExpiryAsync(actor, licenseId, newSubscriptionType, newCustomExpiryUtc, cancellationToken);

    public Task<(bool Success, string Message, IssuedLicenseRecord? Record)> UpdateLicenseStatusAsync(
        UserAccount actor, string licenseId, LicenseStatus newStatus, CancellationToken cancellationToken = default)
        => _localLegacyFallback.UpdateLicenseStatusAsync(actor, licenseId, newStatus, cancellationToken);

    public Task<(bool Success, string Message, LicenseRequestDocument? Request)> ParseLicenseRequestAsync(
        UserAccount actor, string requestJson, CancellationToken cancellationToken = default)
        => _localLegacyFallback.ParseLicenseRequestAsync(actor, requestJson, cancellationToken);

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private string? ResolveBearerToken(AdminCentralServerConfig cfg) =>
        !string.IsNullOrWhiteSpace(_sessionContext?.SessionToken) ? _sessionContext.SessionToken :
        !string.IsNullOrWhiteSpace(cfg.AdminApiToken) ? cfg.AdminApiToken : null;

    private static HttpRequestMessage CreateAdminRequest(HttpMethod method, string url, string token)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    private Task LogUnauthorizedAsync(UserAccount actor, string action, string reason, CancellationToken cancellationToken)
    {
        return _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "Security",
            Actor = actor.Username,
            Action = $"Unauthorized_{action}",
            Severity = "Warning",
            Details = reason
        }, cancellationToken);
    }

    private static IssuedLicenseRecord MapToRecord(CentralLicenseDto dto)
    {
        Enum.TryParse<SubscriptionType>(dto.SubscriptionType, true, out var subType);
        Enum.TryParse<LicenseStatus>(dto.Status, true, out var status);

        return new IssuedLicenseRecord
        {
            LicenseId = dto.LicenseId ?? string.Empty,
            LicenseKey = dto.LicenseKey ?? string.Empty,
            CustomerIdentifier = string.IsNullOrWhiteSpace(dto.CustomerIdentifier) ? "Pending Activation" : dto.CustomerIdentifier,
            DeviceFingerprint = dto.DeviceFingerprint ?? string.Empty,
            IssuedAtUtc = dto.IssuedAtUtc ?? DateTime.UtcNow,
            ExpiresAtUtc = dto.ExpiresAtUtc,
            SubscriptionType = subType,
            Status = status,
            IssuedByAdminId = dto.IssuedByAdminId ?? string.Empty,
            SignedDocumentJson = dto.SignedDocumentJson ?? string.Empty,
            UpdatedAtUtc = dto.UpdatedAtUtc ?? DateTime.UtcNow,
            ActivatedAtUtc = dto.ActivatedAtUtc,
            LastValidatedUtc = dto.LastValidatedUtc,
            RevokedBy = dto.RevokedBy ?? string.Empty,
            RevokedAtUtc = dto.RevokedAtUtc,
            RevocationReason = dto.RevocationReason ?? string.Empty
        };
    }

    private sealed class AdminPublicKeyResponse
    {
        public bool Ok { get; set; }
        public string? PublicKeyThumbprint { get; set; }
    }

    private sealed class AdminSingleLicenseResponse
    {
        public bool Ok { get; set; }
        public string? DiagnosticCode { get; set; }
        public string? Message { get; set; }
        public CentralLicenseDto? License { get; set; }
    }

    private sealed class AdminListLicensesResponse
    {
        public bool Ok { get; set; }
        public string? Message { get; set; }
        public List<CentralLicenseDto>? Items { get; set; }
        public AdminDashboardMetrics? Metrics { get; set; }
    }

    private sealed class AdminAuditListResponse
    {
        public bool Ok { get; set; }
        public List<AuditLogEntry>? Items { get; set; }
    }

    private sealed class CentralLicenseDto
    {
        public string? LicenseId { get; set; }
        public string? LicenseKey { get; set; }
        public string? SubscriptionType { get; set; }
        public string? Status { get; set; }
        public string? DeviceFingerprint { get; set; }
        public string? CustomerIdentifier { get; set; }
        public string? IssuedByAdminId { get; set; }
        public DateTime? IssuedAtUtc { get; set; }
        public DateTime? ExpiresAtUtc { get; set; }
        public DateTime? ActivatedAtUtc { get; set; }
        public DateTime? LastValidatedUtc { get; set; }
        public DateTime? RevokedAtUtc { get; set; }
        public string? RevokedBy { get; set; }
        public string? RevocationReason { get; set; }
        public string? SignedDocumentJson { get; set; }
        public DateTime? UpdatedAtUtc { get; set; }
    }
}
