using System.Security.Cryptography;
using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using Microsoft.Extensions.Logging;

namespace APZZ.Licensing.Admin;

public sealed class LocalAuthenticationService : IAuthenticationService
{
    private const int Iterations = 310_000;
    private const string BootstrapSettingKey = "DefaultFiveAdminsBootstrapCompleted";

    private static readonly IReadOnlyDictionary<string, string> InitialDefaultCredentials = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["APZZ-ADMIN-01"] = "Apzz@101",
        ["APZZ-ADMIN-02"] = "Apzz@102",
        ["APZZ-ADMIN-03"] = "Apzz@103",
        ["APZZ-ADMIN-04"] = "Apzz@104",
        ["APZZ-ADMIN-05"] = "Apzz@105"
    };

    private readonly IUserRepository _userRepository;
    private readonly IAuditRepository _auditRepository;
    private readonly IAdminSigningService _adminSigningService;
    private readonly ILogger<LocalAuthenticationService> _logger;

    public LocalAuthenticationService(
        IUserRepository userRepository,
        IAuditRepository auditRepository,
        IAdminSigningService adminSigningService,
        ILogger<LocalAuthenticationService> logger)
    {
        _userRepository = userRepository;
        _auditRepository = auditRepository;
        _adminSigningService = adminSigningService;
        _logger = logger;
    }

    public async Task<bool> IsFirstTimeSetupRequiredAsync(CancellationToken cancellationToken = default) =>
        !await _userRepository.AnyAdminExistsAsync(cancellationToken).ConfigureAwait(false);

    public async Task<bool> AreFiveAdminsProvisionedAsync(CancellationToken cancellationToken = default)
    {
        var users = await _userRepository.GetAllUsersAsync(cancellationToken).ConfigureAwait(false);
        return AuthorizedAdmins.Definitions.All(def =>
            users.Any(u => u.Username.Equals(def.AdminId, StringComparison.OrdinalIgnoreCase)));
    }

    public async Task<(bool Success, int ProvisionedCount, string Message)> EnsureDefaultFiveAdminsProvisionedAsync(CancellationToken cancellationToken = default)
    {
        var alreadySeeded = await _userRepository.GetSettingValueAsync(BootstrapSettingKey, cancellationToken).ConfigureAwait(false);
        if (string.Equals(alreadySeeded, "true", StringComparison.OrdinalIgnoreCase))
        {
            return (true, 0, "Default administrator bootstrap already completed.");
        }

        var createdUsernames = new List<string>();
        var skippedUsernames = new List<string>();

        foreach (var def in AuthorizedAdmins.Definitions)
        {
            if (await _userRepository.UsernameExistsAnywhereAsync(def.AdminId, cancellationToken).ConfigureAwait(false))
            {
                skippedUsernames.Add(def.AdminId);
                continue;
            }

            var isPrimary = def.AdminId.Equals("APZZ-ADMIN-01", StringComparison.OrdinalIgnoreCase);
            var initialSecret = InitialDefaultCredentials.TryGetValue(def.AdminId, out var pwd) ? pwd : "Apzz@101";

            var (hash, salt) = HashPassword(initialSecret);
            await _userRepository.CreateUserAsync(new UserAccount
            {
                Username = def.AdminId,
                PasswordHash = hash,
                Salt = salt,
                Role = def.Role,
                Permissions = def.Permissions,
                IsPrimaryAdmin = isPrimary,
                MustChangePassword = false,
                IsActive = true,
                FailedLoginCount = 0,
                LockedUntilUtc = null,
                CreatedAtUtc = DateTime.UtcNow
            }, cancellationToken).ConfigureAwait(false);

            createdUsernames.Add(def.AdminId);
        }

        if (!_adminSigningService.IsSigningKeyProvisioned)
        {
            await _adminSigningService.InitializeSigningKeyVaultAsync(cancellationToken).ConfigureAwait(false);
        }

        await _userRepository.SetSettingValueAsync(BootstrapSettingKey, "true", cancellationToken).ConfigureAwait(false);

        if (createdUsernames.Count > 0)
        {
            await _auditRepository.InsertAsync(new AuditLogEntry
            {
                Category = "Security",
                Actor = "SystemBootstrap",
                Action = "DefaultAdminsProvisioned",
                Severity = "Info",
                Details = $"Provisioned default administrators: {string.Join(", ", createdUsernames)} (skipped existing: {(skippedUsernames.Count == 0 ? "none" : string.Join(", ", skippedUsernames))})."
            }, cancellationToken).ConfigureAwait(false);

            _logger.LogInformation("Bootstrapped {Count} default administrator account(s); skipped {Skipped} existing account(s).", createdUsernames.Count, skippedUsernames.Count);
        }

        return (true, createdUsernames.Count, createdUsernames.Count > 0
            ? $"Provisioned {createdUsernames.Count} default administrator account(s)."
            : "Existing administrator accounts preserved.");
    }

    public async Task<(bool Success, string Message, UserAccount? Admin)> CreatePrimaryAdminAsync(
        string username,
        string password,
        string confirmPassword,
        CancellationToken cancellationToken = default)
    {
        if (await _userRepository.AnyAdminExistsAsync(cancellationToken).ConfigureAwait(false))
        {
            return (false, "Primary administrator setup has already been completed.", null);
        }

        var (userOk, userErr) = AdminSecurityPolicy.ValidateUsername(username);
        if (!userOk) return (false, userErr, null);

        var (pwdOk, pwdErr) = ValidateNewPasswordPair(password, confirmPassword);
        if (!pwdOk) return (false, pwdErr, null);

        var trimmedUsername = username.Trim();
        if (await _userRepository.UsernameExistsAnywhereAsync(trimmedUsername, cancellationToken).ConfigureAwait(false))
        {
            return (false, $"Username '{trimmedUsername}' already exists.", null);
        }

        var (hash, salt) = HashPassword(password);
        var now = DateTime.UtcNow;
        var account = new UserAccount
        {
            Username = trimmedUsername,
            PasswordHash = hash,
            Salt = salt,
            Role = UserRole.Administrator,
            Permissions = AdminPermission.All,
            IsPrimaryAdmin = true,
            IsActive = true,
            FailedLoginCount = 0,
            LockedUntilUtc = null,
            CreatedAtUtc = now
        };

        var newId = await _userRepository.CreateUserAsync(account, cancellationToken).ConfigureAwait(false);
        await _adminSigningService.InitializeSigningKeyVaultAsync(cancellationToken).ConfigureAwait(false);

        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "Security",
            Actor = trimmedUsername,
            Action = "PrimaryAdminCreated",
            Severity = "Info",
            Details = $"Initialized primary administrator '{trimmedUsername}' and DPAPI ECDSA P-256 signing vault."
        }, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Primary administrator '{Username}' provisioned.", trimmedUsername);
        return (true, $"Primary administrator '{trimmedUsername}' created and signing vault initialized.", account with { Id = newId });
    }

    public async Task<(bool Success, string Message)> ProvisionFiveAdminsAsync(
        IReadOnlyList<AdminProvisioningEntry> entries,
        CancellationToken cancellationToken = default)
    {
        if (entries.Count != AuthorizedAdmins.Definitions.Count)
        {
            return (false, "All five administrator accounts (APZZ-ADMIN-01 through APZZ-ADMIN-05) must be configured.");
        }

        var distinctPasswords = new HashSet<string>(StringComparer.Ordinal);
        foreach (var def in AuthorizedAdmins.Definitions)
        {
            var entry = entries.FirstOrDefault(e => e.AdminId.Equals(def.AdminId, StringComparison.OrdinalIgnoreCase));
            var (pwdOk, pwdErr) = AdminSecurityPolicy.ValidatePasswordComplexity(entry?.Password);
            if (entry is null || !pwdOk)
            {
                return (false, $"{def.AdminId}: {pwdErr}");
            }

            if (!distinctPasswords.Add(entry.Password))
            {
                return (false, "Shared passwords are prohibited: each of the five administrators must have a unique password.");
            }
        }

        var existingUsers = await _userRepository.GetAllUsersAsync(cancellationToken).ConfigureAwait(false);
        foreach (var def in AuthorizedAdmins.Definitions)
        {
            var entry = entries.First(e => e.AdminId.Equals(def.AdminId, StringComparison.OrdinalIgnoreCase));
            var (hash, salt) = HashPassword(entry.Password);
            var existing = existingUsers.FirstOrDefault(u => u.Username.Equals(def.AdminId, StringComparison.OrdinalIgnoreCase));
            var isPrimary = def.AdminId.Equals("APZZ-ADMIN-01", StringComparison.OrdinalIgnoreCase);

            if (existing is null)
            {
                await _userRepository.CreateUserAsync(new UserAccount
                {
                    Username = def.AdminId,
                    PasswordHash = hash,
                    Salt = salt,
                    Role = def.Role,
                    Permissions = def.Permissions,
                    IsPrimaryAdmin = isPrimary,
                    IsActive = true,
                    CreatedAtUtc = DateTime.UtcNow
                }, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _userRepository.UpdateUserAsync(existing with
                {
                    PasswordHash = hash,
                    Salt = salt,
                    Role = def.Role,
                    Permissions = def.Permissions,
                    IsPrimaryAdmin = isPrimary || existing.IsPrimaryAdmin,
                    IsActive = true,
                    FailedLoginCount = 0,
                    LockedUntilUtc = null
                }, cancellationToken).ConfigureAwait(false);
            }
        }

        await _adminSigningService.InitializeSigningKeyVaultAsync(cancellationToken).ConfigureAwait(false);

        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "Security",
            Actor = "ProvisioningWizard",
            Action = "FiveAdminsProvisioned",
            Severity = "Info",
            Details = "Provisioned APZZ-ADMIN-01..05 with unique PBKDF2-SHA256 passwords and DPAPI ECDSA P-256 signing vault."
        }, cancellationToken).ConfigureAwait(false);

        return (true, "All five administrator accounts and DPAPI signing vault provisioned securely.");
    }

    public Task<(bool Success, string Message, UserAccount? User)> LoginAsync(
        string username,
        string password,
        CancellationToken cancellationToken = default) =>
        LoginAtAsync(username, password, DateTime.UtcNow, cancellationToken);

    public async Task<(bool Success, string Message, UserAccount? User)> LoginAtAsync(
        string username,
        string password,
        DateTime utcNow,
        CancellationToken cancellationToken = default)
    {
        var trimmed = (username ?? string.Empty).Trim();
        var utcTime = utcNow.Kind == DateTimeKind.Utc ? utcNow : utcNow.ToUniversalTime();

        if (string.IsNullOrWhiteSpace(trimmed) || string.IsNullOrEmpty(password))
        {
            return (false, "Username and password are required.", null);
        }

        var user = await _userRepository.GetByUsernameAsync(trimmed, cancellationToken).ConfigureAwait(false);
        if (user is null || !user.IsActive)
        {
            await _auditRepository.InsertAsync(new AuditLogEntry
            {
                Category = "Security",
                Actor = trimmed,
                Action = "LoginFailed",
                Severity = "Warning",
                Details = user is null ? "Unknown identity." : "Account is disabled."
            }, cancellationToken).ConfigureAwait(false);

            return (false, user is null ? "Invalid username or password." : "This administrator account is disabled.", null);
        }

        if (user.LockedUntilUtc.HasValue && user.LockedUntilUtc.Value > utcTime)
        {
            var remainingMinutes = Math.Max(1, (int)Math.Ceiling((user.LockedUntilUtc.Value - utcTime).TotalMinutes));
            await _auditRepository.InsertAsync(new AuditLogEntry
            {
                Category = "Security",
                Actor = user.Username,
                Action = "LoginBlockedLocked",
                Severity = "Warning",
                Details = $"Login blocked while account locked until {user.LockedUntilUtc:O}."
            }, cancellationToken).ConfigureAwait(false);

            return (false, $"Account temporarily locked due to too many failed attempts. Try again in {remainingMinutes} minute(s).", null);
        }

        if (!VerifyPassword(password, user.PasswordHash, user.Salt))
        {
            var priorLockExpired = user.LockedUntilUtc.HasValue && user.LockedUntilUtc.Value <= utcTime;
            var newFailedCount = priorLockExpired ? 1 : user.FailedLoginCount + 1;
            DateTime? lockedUntil = newFailedCount >= AdminSecurityPolicy.MaxFailedLoginAttempts
                ? utcTime.Add(AdminSecurityPolicy.LockoutDuration)
                : null;

            await _userRepository.RecordFailedLoginAsync(user.Id, newFailedCount, lockedUntil, cancellationToken).ConfigureAwait(false);
            await _auditRepository.InsertAsync(new AuditLogEntry
            {
                Category = "Security",
                Actor = user.Username,
                Action = lockedUntil.HasValue ? "AccountLocked" : "LoginFailed",
                Severity = "Warning",
                Details = lockedUntil.HasValue
                    ? $"Incorrect password ({newFailedCount}/{AdminSecurityPolicy.MaxFailedLoginAttempts}); account locked until {lockedUntil:O}."
                    : $"Incorrect password attempt {newFailedCount} of {AdminSecurityPolicy.MaxFailedLoginAttempts}."
            }, cancellationToken).ConfigureAwait(false);

            if (lockedUntil.HasValue)
            {
                return (false, $"Account locked for {(int)AdminSecurityPolicy.LockoutDuration.TotalMinutes} minutes after {AdminSecurityPolicy.MaxFailedLoginAttempts} failed login attempts.", null);
            }

            var attemptsLeft = AdminSecurityPolicy.MaxFailedLoginAttempts - newFailedCount;
            return (false, $"Invalid username or password ({attemptsLeft} attempt(s) remaining before temporary lockout).", null);
        }

        await _userRepository.UpdateLastLoginAsync(user.Id, utcTime, cancellationToken).ConfigureAwait(false);
        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "Security",
            Actor = user.Username,
            Action = "LoginSucceeded",
            Severity = "Info",
            Details = $"Authenticated locally as '{user.Username}' ({user.Role}, Primary={user.IsPrimaryAdmin})."
        }, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Admin {Username} authenticated locally.", user.Username);
        return (true, "Authenticated successfully.", user with
        {
            LastLoginAtUtc = utcTime,
            FailedLoginCount = 0,
            LockedUntilUtc = null
        });
    }

    public async Task<(bool Success, string Message, UserAccount? User)> AuthenticateSessionAsync(
        AdminAutoLoginSession session,
        ISecureAdminCredentialStore store,
        DateTime? utcNow = null,
        CancellationToken cancellationToken = default)
    {
        var now = (utcNow ?? DateTime.UtcNow).ToUniversalTime();
        if (!store.ValidateSessionToken(session, now))
        {
            store.ClearAutoLoginSession();
            await _auditRepository.InsertAsync(new AuditLogEntry
            {
                Category = "Security",
                Actor = session.Username,
                Action = "AutoLoginSessionRejected",
                Severity = "Warning",
                Details = "Saved Auto-Login session expired or failed cryptographic verification."
            }, cancellationToken).ConfigureAwait(false);
            return (false, "Saved Auto-Login session expired or invalid. Please sign in again.", null);
        }

        var user = await _userRepository.GetByUsernameAsync(session.Username, cancellationToken).ConfigureAwait(false);
        if (user is null || user.Id != session.AdminId || !user.IsActive)
        {
            store.ClearAutoLoginSession();
            return (false, "Administrator account unavailable or disabled. Please sign in manually.", null);
        }

        if (user.LockedUntilUtc.HasValue && user.LockedUntilUtc.Value > now)
        {
            store.ClearAutoLoginSession();
            return (false, "Administrator account is temporarily locked. Try again later.", null);
        }

        await _userRepository.UpdateLastLoginAsync(user.Id, now, cancellationToken).ConfigureAwait(false);
        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "Security",
            Actor = user.Username,
            Action = "AutoLoginSucceeded",
            Severity = "Info",
            Details = $"Authenticated via encrypted DPAPI session token for '{user.Username}'."
        }, cancellationToken).ConfigureAwait(false);

        return (true, "Auto-Login session verified.", user with { LastLoginAtUtc = now });
    }

    public async Task<(bool Success, string Message, UserAccount? CreatedUser)> CreateAdditionalAdminAsync(
        string username,
        string password,
        string confirmPassword,
        UserRole role,
        AdminPermission permissions,
        UserAccount actor,
        CancellationToken cancellationToken = default)
    {
        if (!actor.IsActive || !actor.IsPrimaryAdmin || !actor.Permissions.HasFlag(AdminPermission.ManageAdmins))
        {
            await LogUnauthorizedAsync(actor, "CreateAdmin", "Only an active Primary Administrator can create additional admin accounts.", cancellationToken).ConfigureAwait(false);
            return (false, "Unauthorized: Only the primary administrator can create additional admin accounts.", null);
        }

        var (userOk, userErr) = AdminSecurityPolicy.ValidateUsername(username);
        if (!userOk) return (false, userErr, null);

        var (pwdOk, pwdErr) = ValidateNewPasswordPair(password, confirmPassword);
        if (!pwdOk) return (false, pwdErr, null);

        var trimmedUsername = username.Trim();
        if (await _userRepository.UsernameExistsAnywhereAsync(trimmedUsername, cancellationToken).ConfigureAwait(false))
        {
            return (false, $"An account named '{trimmedUsername}' already exists.", null);
        }

        var (hash, salt) = HashPassword(password);
        var account = new UserAccount
        {
            Username = trimmedUsername,
            PasswordHash = hash,
            Salt = salt,
            Role = role,
            Permissions = permissions,
            IsPrimaryAdmin = false,
            IsActive = true,
            FailedLoginCount = 0,
            LockedUntilUtc = null,
            CreatedAtUtc = DateTime.UtcNow
        };

        var id = await _userRepository.CreateUserAsync(account, cancellationToken).ConfigureAwait(false);
        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "Admin",
            Actor = actor.Username,
            Action = "AdminAccountCreated",
            Severity = "Info",
            Details = $"Created administrator '{trimmedUsername}' with role={role}, permissions={permissions}."
        }, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Primary admin '{Actor}' created admin '{Target}'.", actor.Username, trimmedUsername);
        return (true, $"Administrator '{trimmedUsername}' created.", account with { Id = id });
    }

    public async Task<(bool Success, string Message)> UpdateAdminPermissionsAsync(
        long userId,
        UserRole role,
        AdminPermission permissions,
        UserAccount actor,
        CancellationToken cancellationToken = default)
    {
        if (!actor.IsActive || !actor.IsPrimaryAdmin || !actor.Permissions.HasFlag(AdminPermission.ManageAdmins))
        {
            await LogUnauthorizedAsync(actor, "UpdateAdminPermissions", $"Missing Primary Admin permission for userId={userId}.", cancellationToken).ConfigureAwait(false);
            return (false, "Unauthorized: Only the Primary Administrator can manage administrator permissions.");
        }

        var target = await _userRepository.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false);
        if (target is null) return (false, "Administrator not found.");

        if (target.IsPrimaryAdmin)
        {
            return (false, "Primary Administrator permissions cannot be downgraded or removed.");
        }

        await _userRepository.UpdateUserAsync(target with
        {
            Role = role,
            Permissions = permissions & ~AdminPermission.ManageAdmins
        }, cancellationToken).ConfigureAwait(false);

        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "Admin",
            Actor = actor.Username,
            Action = "AdminPermissionsUpdated",
            Severity = "Info",
            Details = $"Updated '{target.Username}' permissions to {permissions & ~AdminPermission.ManageAdmins} (Role={role})."
        }, cancellationToken).ConfigureAwait(false);

        return (true, $"Permissions updated for '{target.Username}'.");
    }

    public async Task<(bool Success, string Message)> ChangeOwnPasswordAsync(
        long userId,
        string currentPassword,
        string newPassword,
        string confirmPassword,
        CancellationToken cancellationToken = default)
    {
        var user = await _userRepository.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false);
        if (user is null || !user.IsActive)
        {
            return (false, "Administrator account is unavailable or disabled.");
        }

        if (string.IsNullOrEmpty(currentPassword) || !VerifyPassword(currentPassword, user.PasswordHash, user.Salt))
        {
            await _auditRepository.InsertAsync(new AuditLogEntry
            {
                Category = "Security",
                Actor = user.Username,
                Action = "PasswordChangeRejected",
                Severity = "Warning",
                Details = "Current password verification failed during password change."
            }, cancellationToken).ConfigureAwait(false);
            return (false, "Current password is incorrect.");
        }

        var (pwdOk, pwdErr) = ValidateNewPasswordPair(newPassword, confirmPassword);
        if (!pwdOk) return (false, pwdErr);

        if (VerifyPassword(newPassword, user.PasswordHash, user.Salt))
        {
            return (false, "New password must be different from your current password.");
        }

        var (hash, salt) = HashPassword(newPassword);
        await _userRepository.UpdateUserAsync(user with
        {
            PasswordHash = hash,
            Salt = salt,
            MustChangePassword = false,
            FailedLoginCount = 0,
            LockedUntilUtc = null
        }, cancellationToken).ConfigureAwait(false);

        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "Security",
            Actor = user.Username,
            Action = "PasswordChanged",
            Severity = "Info",
            Details = $"Administrator '{user.Username}' changed their own password."
        }, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Administrator '{Username}' changed password.", user.Username);
        return (true, "Your password has been updated securely.");
    }

    public Task<(bool Success, string Message)> CreateUserAsync(
        string username,
        string password,
        UserRole role,
        string actor,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult((false, "Use CreatePrimaryAdminAsync or CreateAdditionalAdminAsync with an authenticated primary administrator."));
    }

    public async Task<(bool Success, string Message)> ResetPasswordAsync(
        long userId,
        string newPassword,
        UserAccount actor,
        CancellationToken cancellationToken = default)
    {
        if (!actor.IsActive || !actor.Permissions.HasFlag(AdminPermission.ManageAdmins))
        {
            await LogUnauthorizedAsync(actor, "ResetPassword", $"Missing ManageAdmins permission for userId={userId}.", cancellationToken).ConfigureAwait(false);
            return (false, $"Unauthorized: '{actor.Username}' cannot reset administrator passwords.");
        }

        var target = await _userRepository.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false);
        if (target is null) return (false, "Administrator not found.");

        if (target.IsPrimaryAdmin && (!actor.IsPrimaryAdmin || actor.Id != target.Id))
        {
            await LogUnauthorizedAsync(actor, "ResetPrimaryAdminPassword", $"Blocked attempt by '{actor.Username}' to reset primary admin '{target.Username}'.", cancellationToken).ConfigureAwait(false);
            return (false, $"Unauthorized: '{actor.Username}' cannot reset the primary administrator's password.");
        }

        var (pwdOk, pwdErr) = AdminSecurityPolicy.ValidatePasswordComplexity(newPassword);
        if (!pwdOk) return (false, pwdErr);

        var (hash, salt) = HashPassword(newPassword);
        await _userRepository.UpdateUserAsync(target with
        {
            PasswordHash = hash,
            Salt = salt,
            MustChangePassword = false,
            FailedLoginCount = 0,
            LockedUntilUtc = null
        }, cancellationToken).ConfigureAwait(false);

        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "Admin",
            Actor = actor.Username,
            Action = "PasswordReset",
            Severity = "Info",
            Details = $"Reset password and cleared lockouts for '{target.Username}'."
        }, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Password reset for '{Target}' by '{Actor}'.", target.Username, actor.Username);
        return (true, $"Password updated for '{target.Username}'.");
    }

    public async Task<(bool Success, string Message)> SetUserActiveAsync(
        long userId,
        bool isActive,
        UserAccount actor,
        CancellationToken cancellationToken = default)
    {
        if (!actor.IsActive || !actor.Permissions.HasFlag(AdminPermission.ManageAdmins))
        {
            await LogUnauthorizedAsync(actor, "SetUserActive", $"Missing ManageAdmins permission for userId={userId}.", cancellationToken).ConfigureAwait(false);
            return (false, $"Unauthorized: '{actor.Username}' cannot enable or disable administrator accounts.");
        }

        var target = await _userRepository.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false);
        if (target is null) return (false, "Administrator not found.");

        if (!isActive && (target.IsPrimaryAdmin || target.Username.Equals("APZZ-ADMIN-01", StringComparison.OrdinalIgnoreCase)))
        {
            return (false, $"Primary administrator '{target.Username}' cannot be disabled.");
        }

        await _userRepository.UpdateUserAsync(target with { IsActive = isActive }, cancellationToken).ConfigureAwait(false);
        await _auditRepository.InsertAsync(new AuditLogEntry
        {
            Category = "Admin",
            Actor = actor.Username,
            Action = isActive ? "AccountEnabled" : "AccountDisabled",
            Severity = "Info",
            Details = $"Set '{target.Username}' active={isActive}."
        }, cancellationToken).ConfigureAwait(false);

        return (true, $"Account '{target.Username}' {(isActive ? "enabled" : "disabled")}.");
    }

    public async Task<(bool Success, string Message)> DeleteUserAsync(
        long userId,
        UserAccount actor,
        CancellationToken cancellationToken = default)
    {
        if (!actor.IsActive || !actor.Permissions.HasFlag(AdminPermission.ManageAdmins))
        {
            await LogUnauthorizedAsync(actor, "DeleteUser", $"Missing ManageAdmins permission for userId={userId}.", cancellationToken).ConfigureAwait(false);
            return (false, $"Unauthorized: '{actor.Username}' cannot delete accounts.");
        }

        var target = await _userRepository.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false);
        if (target is null) return (false, "Administrator not found.");

        if (target.IsPrimaryAdmin)
        {
            return (false, "Primary administrator account cannot be deleted.");
        }

        return (false, "Use account disable instead of deleting existing administrator audit history.");
    }

    private static (bool IsValid, string Error) ValidateNewPasswordPair(string password, string confirmPassword)
    {
        var (pwdOk, pwdErr) = AdminSecurityPolicy.ValidatePasswordComplexity(password);
        if (!pwdOk) return (false, pwdErr);

        if (!string.Equals(password, confirmPassword, StringComparison.Ordinal))
        {
            return (false, "Password and Confirm Password do not match.");
        }

        return (true, string.Empty);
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

    public static (string Hash, string Salt) HashPassword(string password)
    {
        var saltBytes = RandomNumberGenerator.GetBytes(32);
        var hashBytes = Rfc2898DeriveBytes.Pbkdf2(password, saltBytes, Iterations, HashAlgorithmName.SHA256, 32);
        return (Convert.ToBase64String(hashBytes), Convert.ToBase64String(saltBytes));
    }

    public static bool VerifyPassword(string password, string storedHash, string storedSalt)
    {
        try
        {
            var saltBytes = Convert.FromBase64String(storedSalt);
            var expectedBytes = Convert.FromBase64String(storedHash);
            var actualBytes = Rfc2898DeriveBytes.Pbkdf2(password, saltBytes, Iterations, HashAlgorithmName.SHA256, expectedBytes.Length);
            return CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
        }
        catch
        {
            return false;
        }
    }
}
