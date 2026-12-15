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

public sealed class AdminApiSessionContext
{
    public string? SessionToken { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
    public UserAccount? CurrentAdmin { get; set; }

    public void Clear()
    {
        SessionToken = null;
        ExpiresAtUtc = null;
        CurrentAdmin = null;
    }
}

/// <summary>
/// Central PostgreSQL-backed authentication and 5-admin RBAC service for Admin Console.
/// Authenticates via POST /api/v1/admin/auth/login when Central Server URL is configured,
/// and delegates to local JSON persistence only when no central server URL is configured yet.
/// </summary>
public sealed class CentralAdminAuthService : IAuthenticationService, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: true) }
    };

    private readonly LocalAuthenticationService _localFallback;
    private readonly IAdminCentralServerConfigStore _configStore;
    private readonly AdminApiSessionContext _sessionContext;
    private readonly ILogger<CentralAdminAuthService> _logger;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    public CentralAdminAuthService(
        LocalAuthenticationService localFallback,
        IAdminCentralServerConfigStore configStore,
        AdminApiSessionContext sessionContext,
        ILogger<CentralAdminAuthService> logger,
        HttpClient? httpClient = null)
    {
        _localFallback = localFallback;
        _configStore = configStore;
        _sessionContext = sessionContext;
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

    private bool HasServerUrl(out AdminCentralServerConfig cfg)
    {
        cfg = _configStore.Load();
        return !string.IsNullOrWhiteSpace(cfg.ServerBaseUrl) &&
               Uri.TryCreate(cfg.ServerBaseUrl, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    private string? ResolveBearerToken(AdminCentralServerConfig cfg) =>
        !string.IsNullOrWhiteSpace(_sessionContext.SessionToken) ? _sessionContext.SessionToken :
        !string.IsNullOrWhiteSpace(cfg.AdminApiToken) ? cfg.AdminApiToken : null;

    public Task<bool> IsFirstTimeSetupRequiredAsync(CancellationToken cancellationToken = default) =>
        HasServerUrl(out _) ? Task.FromResult(false) : _localFallback.IsFirstTimeSetupRequiredAsync(cancellationToken);

    public Task<bool> AreFiveAdminsProvisionedAsync(CancellationToken cancellationToken = default) =>
        HasServerUrl(out _) ? Task.FromResult(true) : _localFallback.AreFiveAdminsProvisionedAsync(cancellationToken);

    public Task<(bool Success, int ProvisionedCount, string Message)> EnsureDefaultFiveAdminsProvisionedAsync(CancellationToken cancellationToken = default) =>
        _localFallback.EnsureDefaultFiveAdminsProvisionedAsync(cancellationToken);

    public Task<(bool Success, string Message, UserAccount? Admin)> CreatePrimaryAdminAsync(
        string username, string password, string confirmPassword, CancellationToken cancellationToken = default) =>
        _localFallback.CreatePrimaryAdminAsync(username, password, confirmPassword, cancellationToken);

    public Task<(bool Success, string Message)> ProvisionFiveAdminsAsync(
        IReadOnlyList<AdminProvisioningEntry> entries, CancellationToken cancellationToken = default) =>
        _localFallback.ProvisionFiveAdminsAsync(entries, cancellationToken);

    public async Task<(bool Success, string Message, UserAccount? User)> LoginAsync(
        string username, string password, CancellationToken cancellationToken = default)
    {
        if (!HasServerUrl(out var cfg))
        {
            return await _localFallback.LoginAsync(username, password, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            using var resp = await _httpClient.PostAsJsonAsync(
                $"{cfg.ServerBaseUrl}/api/v1/admin/auth/login",
                new { username, password },
                cancellationToken).ConfigureAwait(false);

            var body = await resp.Content.ReadFromJsonAsync<LoginResponseDto>(JsonOptions, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode || body?.Ok != true || body.Admin is null)
            {
                return (false, body?.Message ?? $"Login failed (HTTP {(int)resp.StatusCode}).", null);
            }

            var user = MapAdmin(body.Admin);
            _sessionContext.SessionToken = body.SessionToken;
            _sessionContext.ExpiresAtUtc = body.ExpiresAtUtc;
            _sessionContext.CurrentAdmin = user;
            return (true, body.Message ?? $"Signed in as {user.Username}.", user);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Central admin login failed ({Error}); falling back to local cache if available.", ex.Message);
            return (false, $"Cannot reach licensing server ({ex.Message}).", null);
        }
    }

    public Task<(bool Success, string Message, UserAccount? User)> LoginAtAsync(
        string username, string password, DateTime utcNow, CancellationToken cancellationToken = default) =>
        _localFallback.LoginAtAsync(username, password, utcNow, cancellationToken);

    public async Task<(bool Success, string Message, UserAccount? User)> AuthenticateSessionAsync(
        AdminAutoLoginSession session, ISecureAdminCredentialStore store, DateTime? utcNow = null, CancellationToken cancellationToken = default)
    {
        var localRes = await _localFallback.AuthenticateSessionAsync(session, store, utcNow, cancellationToken).ConfigureAwait(false);
        return localRes;
    }

    public async Task<(bool Success, string Message, UserAccount? CreatedUser)> CreateAdditionalAdminAsync(
        string username, string password, string confirmPassword, UserRole role, AdminPermission permissions, UserAccount actor, CancellationToken cancellationToken = default)
    {
        if (!HasServerUrl(out var cfg) || ResolveBearerToken(cfg) is not { } token)
        {
            return await _localFallback.CreateAdditionalAdminAsync(username, password, confirmPassword, role, permissions, actor, cancellationToken).ConfigureAwait(false);
        }

        using var req = CreateRequest(HttpMethod.Post, $"{cfg.ServerBaseUrl}/api/v1/admin/admins", token);
        req.Content = JsonContent.Create(new
        {
            username,
            password,
            confirmPassword,
            role = role.ToString(),
            permissions = (int)permissions,
            adminId = actor.Username
        });

        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var body = await resp.Content.ReadFromJsonAsync<SingleAdminResponseDto>(JsonOptions, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode || body?.Ok != true || body.Admin is null)
        {
            return (false, body?.Message ?? $"Create admin failed (HTTP {(int)resp.StatusCode}).", null);
        }

        return (true, body.Message ?? "Administrator created.", MapAdmin(body.Admin));
    }

    public async Task<(bool Success, string Message)> UpdateAdminPermissionsAsync(
        long userId, UserRole role, AdminPermission permissions, UserAccount actor, CancellationToken cancellationToken = default)
    {
        if (!HasServerUrl(out var cfg) || ResolveBearerToken(cfg) is not { } token)
        {
            return await _localFallback.UpdateAdminPermissionsAsync(userId, role, permissions, actor, cancellationToken).ConfigureAwait(false);
        }

        using var req = CreateRequest(HttpMethod.Post, $"{cfg.ServerBaseUrl}/api/v1/admin/admins/{userId}/permissions", token);
        req.Content = JsonContent.Create(new { role = role.ToString(), permissions = (int)permissions, adminId = actor.Username });
        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var body = await resp.Content.ReadFromJsonAsync<BasicResponseDto>(JsonOptions, cancellationToken).ConfigureAwait(false);
        return (resp.IsSuccessStatusCode && body?.Ok == true, body?.Message ?? $"HTTP {(int)resp.StatusCode}");
    }

    public async Task<(bool Success, string Message)> ChangeOwnPasswordAsync(
        long userId, string currentPassword, string newPassword, string confirmPassword, CancellationToken cancellationToken = default)
    {
        if (!HasServerUrl(out var cfg) || ResolveBearerToken(cfg) is not { } token)
        {
            return await _localFallback.ChangeOwnPasswordAsync(userId, currentPassword, newPassword, confirmPassword, cancellationToken).ConfigureAwait(false);
        }

        using var req = CreateRequest(HttpMethod.Post, $"{cfg.ServerBaseUrl}/api/v1/admin/auth/change-password", token);
        req.Content = JsonContent.Create(new { currentPassword, newPassword, confirmPassword });
        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var body = await resp.Content.ReadFromJsonAsync<BasicResponseDto>(JsonOptions, cancellationToken).ConfigureAwait(false);
        return (resp.IsSuccessStatusCode && body?.Ok == true, body?.Message ?? $"HTTP {(int)resp.StatusCode}");
    }

    public Task<(bool Success, string Message)> CreateUserAsync(
        string username, string password, UserRole role, string actor, CancellationToken cancellationToken = default) =>
        _localFallback.CreateUserAsync(username, password, role, actor, cancellationToken);

    public async Task<(bool Success, string Message)> ResetPasswordAsync(
        long userId, string newPassword, UserAccount actor, CancellationToken cancellationToken = default)
    {
        if (!HasServerUrl(out var cfg) || ResolveBearerToken(cfg) is not { } token)
        {
            return await _localFallback.ResetPasswordAsync(userId, newPassword, actor, cancellationToken).ConfigureAwait(false);
        }

        using var req = CreateRequest(HttpMethod.Post, $"{cfg.ServerBaseUrl}/api/v1/admin/admins/{userId}/reset-password", token);
        req.Content = JsonContent.Create(new { newPassword, adminId = actor.Username });
        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var body = await resp.Content.ReadFromJsonAsync<BasicResponseDto>(JsonOptions, cancellationToken).ConfigureAwait(false);
        return (resp.IsSuccessStatusCode && body?.Ok == true, body?.Message ?? $"HTTP {(int)resp.StatusCode}");
    }

    public async Task<(bool Success, string Message)> SetUserActiveAsync(
        long userId, bool isActive, UserAccount actor, CancellationToken cancellationToken = default)
    {
        if (!HasServerUrl(out var cfg) || ResolveBearerToken(cfg) is not { } token)
        {
            return await _localFallback.SetUserActiveAsync(userId, isActive, actor, cancellationToken).ConfigureAwait(false);
        }

        using var req = CreateRequest(HttpMethod.Post, $"{cfg.ServerBaseUrl}/api/v1/admin/admins/{userId}/status", token);
        req.Content = JsonContent.Create(new { isActive, adminId = actor.Username });
        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var body = await resp.Content.ReadFromJsonAsync<BasicResponseDto>(JsonOptions, cancellationToken).ConfigureAwait(false);
        return (resp.IsSuccessStatusCode && body?.Ok == true, body?.Message ?? $"HTTP {(int)resp.StatusCode}");
    }

    public Task<(bool Success, string Message)> DeleteUserAsync(long userId, UserAccount actor, CancellationToken cancellationToken = default) =>
        _localFallback.DeleteUserAsync(userId, actor, cancellationToken);

    public async Task<IReadOnlyList<UserAccount>?> FetchRemoteAdminsAsync(CancellationToken cancellationToken = default)
    {
        if (!HasServerUrl(out var cfg) || ResolveBearerToken(cfg) is not { } token)
        {
            return null;
        }

        try
        {
            using var req = CreateRequest(HttpMethod.Get, $"{cfg.ServerBaseUrl}/api/v1/admin/admins", token);
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadFromJsonAsync<AdminListDto>(JsonOptions, cancellationToken).ConfigureAwait(false);
            return body?.Ok == true && body.Items is not null ? body.Items.Select(MapAdmin).ToList() : null;
        }
        catch
        {
            return null;
        }
    }

    public void LogoutRemote()
    {
        var token = _sessionContext.SessionToken;
        _sessionContext.Clear();
        if (!string.IsNullOrWhiteSpace(token) && HasServerUrl(out var cfg))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var req = CreateRequest(HttpMethod.Post, $"{cfg.ServerBaseUrl}/api/v1/admin/auth/logout", token);
                    await _httpClient.SendAsync(req).ConfigureAwait(false);
                }
                catch { }
            });
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient) _httpClient.Dispose();
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string token)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    private static UserAccount MapAdmin(AdminDto dto) => new()
    {
        Id = dto.Id,
        Username = dto.AdminId ?? dto.Username ?? string.Empty,
        Role = Enum.TryParse<UserRole>(dto.Role, true, out var r) ? r : UserRole.Operator,
        Permissions = (AdminPermission)dto.Permissions,
        IsPrimaryAdmin = dto.IsPrimaryAdmin,
        MustChangePassword = dto.MustChangePassword,
        IsActive = dto.IsActive,
        FailedLoginCount = dto.FailedLoginCount,
        LockedUntilUtc = dto.LockedUntilUtc,
        CreatedAtUtc = dto.CreatedAtUtc ?? DateTime.UtcNow,
        LastLoginAtUtc = dto.LastLoginAtUtc
    };

    private sealed class BasicResponseDto
    {
        public bool Ok { get; set; }
        public string? Message { get; set; }
    }

    private sealed class LoginResponseDto
    {
        public bool Ok { get; set; }
        public string? Message { get; set; }
        public string? SessionToken { get; set; }
        public DateTime? ExpiresAtUtc { get; set; }
        public AdminDto? Admin { get; set; }
    }

    private sealed class SingleAdminResponseDto
    {
        public bool Ok { get; set; }
        public string? Message { get; set; }
        public AdminDto? Admin { get; set; }
    }

    private sealed class AdminListDto
    {
        public bool Ok { get; set; }
        public List<AdminDto>? Items { get; set; }
    }

    private sealed class AdminDto
    {
        public long Id { get; set; }
        public string? AdminId { get; set; }
        public string? Username { get; set; }
        public string? Role { get; set; }
        public int Permissions { get; set; }
        public bool IsPrimaryAdmin { get; set; }
        public bool MustChangePassword { get; set; }
        public bool IsActive { get; set; }
        public int FailedLoginCount { get; set; }
        public DateTime? LockedUntilUtc { get; set; }
        public DateTime? CreatedAtUtc { get; set; }
        public DateTime? LastLoginAtUtc { get; set; }
    }
}
