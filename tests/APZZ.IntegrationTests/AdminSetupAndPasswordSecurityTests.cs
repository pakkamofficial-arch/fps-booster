using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using APZZ.Data;
using APZZ.Data.Repositories;
using APZZ.Infrastructure.Services;
using APZZ.Licensing;
using APZZ.Licensing.Admin;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace APZZ.IntegrationTests;

public sealed class AdminSetupAndPasswordSecurityTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AppPathProvider _pathProvider;
    private readonly LocalJsonStore _store;

    public AdminSetupAndPasswordSecurityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"apzz-adminsec-{Guid.NewGuid():N}");
        _pathProvider = new AppPathProvider(_tempDir);
        _store = new LocalJsonStore(_pathProvider);
    }

    [Fact]
    public async Task FirstTimeSetup_LoginLockout_PasswordChange_Permissions_AndRestartPersistence_WorkEndToEnd()
    {
        var init = new LocalDataInitializer(_store, NullLogger<LocalDataInitializer>.Instance);
        await init.InitializeAsync();

        var userRepo = new UserRepository(_store);
        var auditRepo = new AuditRepository(_store);
        var signingSvc = new AdminSigningService(_pathProvider, NullLogger<AdminSigningService>.Instance);
        var authSvc = new LocalAuthenticationService(userRepo, auditRepo, signingSvc, NullLogger<LocalAuthenticationService>.Instance);

        // 1. Fresh DB requires first-time custom primary admin setup
        Assert.True(await authSvc.IsFirstTimeSetupRequiredAsync());

        // Reject weak password & mismatch
        var (weakOk, _, _) = await authSvc.CreatePrimaryAdminAsync("customRoot", "Weak1!", "Weak1!");
        Assert.False(weakOk);
        var (mismatchOk, _, _) = await authSvc.CreatePrimaryAdminAsync("customRoot", "RootStrong#2026", "OtherStrong#2026");
        Assert.False(mismatchOk);

        // Succeed with custom username and strong >= 12 char password
        const string initialPrimaryPass = "RootMaster#2026!";
        var (createOk, _, primaryAdmin) = await authSvc.CreatePrimaryAdminAsync("customRoot", initialPrimaryPass, initialPrimaryPass);
        Assert.True(createOk);
        Assert.NotNull(primaryAdmin);
        Assert.True(primaryAdmin!.IsPrimaryAdmin);
        Assert.Equal("customRoot", primaryAdmin.Username);
        Assert.False(await authSvc.IsFirstTimeSetupRequiredAsync());

        // Prevent creating a second primary admin after setup
        var (secondPrimaryOk, _, _) = await authSvc.CreatePrimaryAdminAsync("secondRoot", "OtherRoot#2026!", "OtherRoot#2026!");
        Assert.False(secondPrimaryOk);

        // 2. Login with created credentials
        var (loginOk, _, signedInPrimary) = await authSvc.LoginAsync("customRoot", initialPrimaryPass);
        Assert.True(loginOk);
        Assert.NotNull(signedInPrimary);

        // 3. Create secondary admins with distinct permissions
        const string delegatedPass = "DelegatedMgr#2026";
        var (secOk, _, delegatedMgr) = await authSvc.CreateAdditionalAdminAsync(
            "opsManager",
            delegatedPass,
            delegatedPass,
            UserRole.Administrator,
            AdminPermission.All,
            signedInPrimary!);
        Assert.True(secOk);
        Assert.NotNull(delegatedMgr);
        Assert.False(delegatedMgr!.IsPrimaryAdmin);

        // Reject duplicate username (case-insensitive)
        var (dupOk, _, _) = await authSvc.CreateAdditionalAdminAsync(
            "OPSMANAGER",
            "UniquePass#2026!",
            "UniquePass#2026!",
            UserRole.Operator,
            AdminPermission.ViewLicenses,
            signedInPrimary!);
        Assert.False(dupOk);

        const string auditorPass = "AuditViewer#2026";
        var (audOk, _, auditor) = await authSvc.CreateAdditionalAdminAsync(
            "auditViewer",
            auditorPass,
            auditorPass,
            UserRole.Operator,
            AdminPermission.ViewLicenses | AdminPermission.ViewAuditLogs,
            signedInPrimary!);
        Assert.True(audOk);
        Assert.NotNull(auditor);

        // Non-primary admin cannot create additional admins
        var (unauthCreateOk, _, _) = await authSvc.CreateAdditionalAdminAsync(
            "rogueAdmin",
            "RoguePass#2026!",
            "RoguePass#2026!",
            UserRole.Operator,
            AdminPermission.ViewAuditLogs,
            delegatedMgr);
        Assert.False(unauthCreateOk);

        // 4. Password reset protections: neither delegatedMgr nor auditor can reset primary admin password!
        var (delegatedResetPrimaryOk, delegatedResetPrimaryMsg) = await authSvc.ResetPasswordAsync(primaryAdmin.Id, "HijackedRoot#2026", delegatedMgr);
        Assert.False(delegatedResetPrimaryOk);
        Assert.Contains("Unauthorized", delegatedResetPrimaryMsg);

        // Read-only auditor cannot reset opsManager's password, while primary admin can
        var (audResetOk, _) = await authSvc.ResetPasswordAsync(delegatedMgr.Id, "AuditorReset#2026", auditor!);
        Assert.False(audResetOk);

        // 5. Login attempt limit & temporary lockout on auditViewer
        var baseUtc = new DateTime(2026, 12, 13, 18, 0, 0, DateTimeKind.Utc);
        for (int attempt = 1; attempt <= AdminSecurityPolicy.MaxFailedLoginAttempts; attempt++)
        {
            var (failOk, failMsg, _) = await authSvc.LoginAtAsync("auditViewer", "WrongPassword#2026", baseUtc.AddSeconds(attempt));
            Assert.False(failOk);
            if (attempt == AdminSecurityPolicy.MaxFailedLoginAttempts)
            {
                Assert.Contains("locked", failMsg, StringComparison.OrdinalIgnoreCase);
            }
        }

        // Valid password must remain blocked while inside 15-minute lockout
        var (blockedOk, blockedMsg, _) = await authSvc.LoginAtAsync("auditViewer", auditorPass, baseUtc.AddMinutes(5));
        Assert.False(blockedOk);
        Assert.Contains("locked", blockedMsg, StringComparison.OrdinalIgnoreCase);

        // After lockout window expires, login succeeds and resets FailedLoginCount
        var (unlockedOk, _, unlockedUser) = await authSvc.LoginAtAsync("auditViewer", auditorPass, baseUtc.AddMinutes(16));
        Assert.True(unlockedOk);
        Assert.Equal(0, unlockedUser!.FailedLoginCount);
        Assert.Null(unlockedUser.LockedUntilUtc);

        // 6. Change own password requires current password
        var (wrongCurrOk, _) = await authSvc.ChangeOwnPasswordAsync(primaryAdmin.Id, "WrongCurrent#2026", "NewPrimary#2026!", "NewPrimary#2026!");
        Assert.False(wrongCurrOk);

        const string updatedPrimaryPass = "UpdatedPrimary#2026!";
        var (changeOk, _) = await authSvc.ChangeOwnPasswordAsync(primaryAdmin.Id, initialPrimaryPass, updatedPrimaryPass, updatedPrimaryPass);
        Assert.True(changeOk);

        // Old password must fail; new password must succeed
        var (oldLoginOk, _, _) = await authSvc.LoginAsync("customRoot", initialPrimaryPass);
        Assert.False(oldLoginOk);

        // 7. Simulate application restart with fresh instances pointing at the same local store
        var freshStore = new LocalJsonStore(_pathProvider);
        var freshInit = new LocalDataInitializer(freshStore, NullLogger<LocalDataInitializer>.Instance);
        await freshInit.InitializeAsync();
        var freshUserRepo = new UserRepository(freshStore);
        var freshAuditRepo = new AuditRepository(freshStore);
        var freshSigning = new AdminSigningService(_pathProvider, NullLogger<AdminSigningService>.Instance);
        var freshAuth = new LocalAuthenticationService(freshUserRepo, freshAuditRepo, freshSigning, NullLogger<LocalAuthenticationService>.Instance);

        Assert.False(await freshAuth.IsFirstTimeSetupRequiredAsync());
        var (restartLoginOk, _, restartedUser) = await freshAuth.LoginAsync("customRoot", updatedPrimaryPass);
        Assert.True(restartLoginOk);
        Assert.True(restartedUser!.IsPrimaryAdmin);

        // 8. Verify no plaintext passwords appear in audit logs
        var logs = await freshAuditRepo.GetRecentAsync(100);
        Assert.DoesNotContain(logs, l => l.Details.Contains(initialPrimaryPass, StringComparison.Ordinal) ||
                                         l.Details.Contains(updatedPrimaryPass, StringComparison.Ordinal) ||
                                         l.Details.Contains("WrongPassword#2026", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExistingLocalStateInitialization_IsIdempotent_AndPreservesAllRecords()
    {
        var initializer = new LocalDataInitializer(_store, NullLogger<LocalDataInitializer>.Instance);
        await initializer.InitializeAsync();

        var userRepo = new UserRepository(_store);
        await userRepo.CreateUserAsync(new UserAccount
        {
            Username = "legacyAdmin",
            PasswordHash = "hash1",
            Salt = "salt1",
            Role = UserRole.Administrator,
            Permissions = AdminPermission.All,
            IsPrimaryAdmin = true,
            IsActive = true
        });
        await userRepo.CreateUserAsync(new UserAccount
        {
            Username = "legacyExtraUser",
            PasswordHash = "hash2",
            Salt = "salt2",
            Role = UserRole.Operator,
            IsActive = true
        });

        var settingsRepo = new SettingsRepository(_store);
        await settingsRepo.SaveSettingsAsync(new AppSettingsModel { PollingIntervalMs = 1750 });

        await new LicenseRepository(_store).SaveLicenseAsync(new LicenseRecord
        {
            LicenseId = "LIC-KEEP-01",
            LicenseKey = "KEY-KEEP",
            Status = LicenseStatus.Activated,
            SubscriptionType = SubscriptionType.Days365,
            Edition = "Pro",
            MachineFingerprint = "DEV-FP",
            LicenseeName = "ExistingCustomer",
            IssuedByAdminId = "legacyAdmin",
            SignedDocumentJson = "{}",
            ActivatedAtUtc = DateTime.UtcNow
        });

        await new OptimizationRepository(_store).InsertRunAsync(new OptimizationRunRecord
        {
            Mode = PerformanceMode.SmoothGaming,
            ActionType = "StartBoost",
            Status = OptimizationStatus.Restored,
            Summary = "ExistingRun",
            DetailsJson = "[]",
            StartedAtUtc = DateTime.UtcNow
        });

        await new BackupRepository(_store).InsertBackupAsync(new RestoreBackupRecord
        {
            Name = "ExistingBackup",
            TriggerType = "PreBoost",
            SnapshotJson = "{}",
            FilePath = "snap.json",
            CreatedAtUtc = DateTime.UtcNow
        });

        await new LocalDataInitializer(new LocalJsonStore(_pathProvider), NullLogger<LocalDataInitializer>.Instance).InitializeAsync();

        var admins = await userRepo.GetAllUsersAsync();
        Assert.Equal(2, admins.Count);
        Assert.Single(admins, a => a.Username == "legacyAdmin");
        Assert.True(admins.First(a => a.Username == "legacyAdmin").IsPrimaryAdmin);
        Assert.Contains(admins, a => a.Username == "legacyExtraUser");

        var settings = await settingsRepo.GetSettingsAsync();
        Assert.Equal(1750, settings.PollingIntervalMs);

        var license = await new LicenseRepository(_store).GetActiveLicenseAsync();
        Assert.Equal("LIC-KEEP-01", license!.LicenseId);

        var runs = await new OptimizationRepository(_store).GetRecentRunsAsync();
        Assert.Single(runs);

        var hist = await new BackupRepository(_store).GetBackupsAsync();
        Assert.Single(hist);
    }

    [Fact]
    public async Task DefaultFiveAdminsBootstrap_UsesSharedDefaultPasswordWithUniqueSalts_DoesNotForceChange_AndPreservesExistingRecords()
    {
        var init = new LocalDataInitializer(_store, NullLogger<LocalDataInitializer>.Instance);
        await init.InitializeAsync();

        var userRepo = new UserRepository(_store);
        var auditRepo = new AuditRepository(_store);
        var signingSvc = new AdminSigningService(_pathProvider, NullLogger<AdminSigningService>.Instance);
        var authSvc = new LocalAuthenticationService(userRepo, auditRepo, signingSvc, NullLogger<LocalAuthenticationService>.Instance);

        // Preserve existing custom user & license before bootstrap runs
        var (customHash, customSalt) = LocalAuthenticationService.HashPassword("ExistingCustom#2026!");
        await userRepo.CreateUserAsync(new UserAccount
        {
            Username = "existingCustomUser",
            PasswordHash = customHash,
            Salt = customSalt,
            Role = UserRole.Operator,
            Permissions = AdminPermission.ViewLicenses,
            IsPrimaryAdmin = false,
            IsActive = true
        });

        // Pre-seed APZZ-ADMIN-02 with an existing custom hash to prove bootstrap NEVER overwrites an existing admin account!
        var (existingAdmin2Hash, existingAdmin2Salt) = LocalAuthenticationService.HashPassword("AlreadyChanged#2026!");
        await userRepo.CreateUserAsync(new UserAccount
        {
            Username = "APZZ-ADMIN-02",
            PasswordHash = existingAdmin2Hash,
            Salt = existingAdmin2Salt,
            Role = UserRole.Administrator,
            Permissions = AdminPermission.ViewLicenses | AdminPermission.IssueLicense,
            IsPrimaryAdmin = false,
            MustChangePassword = false,
            IsActive = true
        });

        var licRepo = new LicenseRepository(_store);
        await licRepo.SaveLicenseAsync(new LicenseRecord
        {
            LicenseId = "LIC-PRESERVED-01",
            LicenseKey = "KEY-PRESERVED",
            Status = LicenseStatus.Activated,
            Edition = "Pro",
            MachineFingerprint = "FP-KEEP",
            ActivatedAtUtc = DateTime.UtcNow
        });

        // 1. First-launch bootstrap provisions missing default accounts (01, 03, 04, 05) without overwriting APZZ-ADMIN-02
        var (ok1, count1, _) = await authSvc.EnsureDefaultFiveAdminsProvisionedAsync();
        Assert.True(ok1);
        Assert.Equal(4, count1);

        var allAdmins = await userRepo.GetAllUsersAsync();
        Assert.Equal(6, allAdmins.Count); // existingCustomUser + 5 APZZ-ADMIN-01..05

        // Existing APZZ-ADMIN-02 must NOT have been overwritten
        var admin02 = await userRepo.GetByUsernameAsync("APZZ-ADMIN-02");
        Assert.Equal(existingAdmin2Hash, admin02!.PasswordHash);
        Assert.Equal(existingAdmin2Salt, admin02.Salt);
        Assert.False(admin02.MustChangePassword);
        var (oldAdmin02LoginOk, _, _) = await authSvc.LoginAsync("APZZ-ADMIN-02", "AlreadyChanged#2026!");
        Assert.True(oldAdmin02LoginOk);

        // Newly seeded accounts have unique salts AND distinct hashes, distinct roles/permissions, PrimaryAdmin=01 only, and MustChangePassword=false
        var a1 = await userRepo.GetByUsernameAsync("APZZ-ADMIN-01");
        var a3 = await userRepo.GetByUsernameAsync("APZZ-ADMIN-03");
        var a4 = await userRepo.GetByUsernameAsync("APZZ-ADMIN-04");
        var a5 = await userRepo.GetByUsernameAsync("APZZ-ADMIN-05");
        Assert.True(a1!.IsPrimaryAdmin);
        Assert.Equal(AdminPermission.All, a1.Permissions);
        Assert.False(a1.MustChangePassword);
        Assert.False(a3!.IsPrimaryAdmin);
        Assert.False(a3.MustChangePassword);
        Assert.False(a4!.MustChangePassword);
        Assert.Equal(UserRole.Administrator, a5!.Role);
        Assert.True(a5.Permissions.HasFlag(AdminPermission.IssueLicense | AdminPermission.SuspendOrRevokeLicense | AdminPermission.ViewLicenses));
        Assert.False(a5.MustChangePassword);

        var distinctSalts = new[] { a1.Salt, a3.Salt, a4.Salt, a5.Salt }.Distinct().Count();
        var distinctHashes = new[] { a1.PasswordHash, a3.PasswordHash, a4.PasswordHash, a5.PasswordHash }.Distinct().Count();
        Assert.Equal(4, distinctSalts);
        Assert.Equal(4, distinctHashes);
        Assert.NotEqual("Apzz@101", a1.PasswordHash);

        // Verify login with Apzz@101..105 credentials works without forcing change
        var (l1, _, u1) = await authSvc.LoginAsync("APZZ-ADMIN-01", "Apzz@101");
        var (l3, _, u3) = await authSvc.LoginAsync("APZZ-ADMIN-03", "Apzz@103");
        var (l4, _, u4) = await authSvc.LoginAsync("APZZ-ADMIN-04", "Apzz@104");
        var (l5, _, u5) = await authSvc.LoginAsync("APZZ-ADMIN-05", "Apzz@105");
        Assert.True(l1 && !u1!.MustChangePassword);
        Assert.True(l3 && !u3!.MustChangePassword);
        Assert.True(l4 && !u4!.MustChangePassword);
        Assert.True(l5 && !u5!.MustChangePassword);

        // 2. Subsequent launches create 0 duplicates and preserve any optional password changes
        var (chgOk, _) = await authSvc.ChangeOwnPasswordAsync(u1!.Id, "Apzz@101", "OwnerNewPass#2026!", "OwnerNewPass#2026!");
        Assert.True(chgOk);

        var (ok2, count2, _) = await authSvc.EnsureDefaultFiveAdminsProvisionedAsync();
        Assert.True(ok2);
        Assert.Equal(0, count2);
        Assert.Equal(6, (await userRepo.GetAllUsersAsync()).Count);
        Assert.True((await authSvc.LoginAsync("APZZ-ADMIN-01", "OwnerNewPass#2026!")).Success);
        Assert.False((await authSvc.LoginAsync("APZZ-ADMIN-01", "Apzz@101")).Success);

        // 3. Existing licenses preserved and no plaintext initial passwords in AuditLogs
        Assert.Equal("LIC-PRESERVED-01", (await licRepo.GetActiveLicenseAsync())!.LicenseId);
        var logs = await auditRepo.GetRecentAsync(50);
        Assert.DoesNotContain(logs, l => l.Details.Contains("Apzz@101", StringComparison.Ordinal) ||
                                         l.Details.Contains("OwnerNewPass#2026!", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EndToEndFiveLetterLicensing_AllFiveAdmins_OnePcBinding_Revocation_Expiry_Reset_AndPersistence()
    {
        var init = new LocalDataInitializer(_store, NullLogger<LocalDataInitializer>.Instance);
        await init.InitializeAsync();

        var userRepo = new UserRepository(_store);
        var issuedRepo = new IssuedLicenseRepository(_store);
        var licRepo = new LicenseRepository(_store);
        var devRepo = new DeviceActivationRepository(_store);
        var auditRepo = new AuditRepository(_store);
        var signingSvc = new AdminSigningService(_pathProvider, NullLogger<AdminSigningService>.Instance);
        var authSvc = new LocalAuthenticationService(userRepo, auditRepo, signingSvc, NullLogger<LocalAuthenticationService>.Instance);
        var adminLicSvc = new AdminLicensingService(signingSvc, issuedRepo, auditRepo, NullLogger<AdminLicensingService>.Instance);

        await authSvc.EnsureDefaultFiveAdminsProvisionedAsync();

        // 1. Login all five admin accounts with exact Apzz@101..Apzz@105 credentials
        var admins = new List<UserAccount>();
        for (int i = 1; i <= 5; i++)
        {
            var (ok, _, admin) = await authSvc.LoginAsync($"APZZ-ADMIN-0{i}", $"Apzz@10{i}");
            Assert.True(ok, $"APZZ-ADMIN-0{i} failed login");
            admins.Add(admin!);
        }
        Assert.True(admins[0].IsPrimaryAdmin);
        Assert.False(admins[1].IsPrimaryAdmin);

        // 2. Generate 30-day, 90-day, and Lifetime 5-letter keys across different admins + verify no duplicates
        var (ok30, _, rec30) = await adminLicSvc.GenerateFiveLetterLicenseAsync(admins[1], SubscriptionType.Days30);
        var (ok90, _, rec90) = await adminLicSvc.GenerateFiveLetterLicenseAsync(admins[2], SubscriptionType.Days90);
        var (okLife, _, recLife) = await adminLicSvc.GenerateFiveLetterLicenseAsync(admins[4], SubscriptionType.Lifetime);
        Assert.True(ok30 && ok90 && okLife);

        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rec30!.LicenseKey, rec90!.LicenseKey, recLife!.LicenseKey };
        Assert.Equal(3, keys.Count);
        foreach (var k in keys) Assert.True(LicenseKeyGenerator.IsValidFiveLetterFormat(k));

        for (int i = 0; i < 20; i++)
        {
            var (okB, _, recB) = await adminLicSvc.GenerateFiveLetterLicenseAsync(admins[0], SubscriptionType.Days180);
            Assert.True(okB);
            Assert.True(keys.Add(recB!.LicenseKey));
        }

        // 3. Activate 30-day license on PC 1
        var verifier = new CustomerLicenseVerifier(_pathProvider);
        var pc1Svc = new OfflineLicenseService(licRepo, issuedRepo, devRepo, auditRepo, new FakeSystemInfo("APZZ-DEV-PC01-AAAA-BBBB-CCCC"), verifier, NullLogger<OfflineLicenseService>.Instance);
        var actPc1 = await pc1Svc.ActivateByKeyAsync(rec30.LicenseKey);
        Assert.True(actPc1.IsValid);
        Assert.Equal("License Activated Successfully", actPc1.Message);

        // 4. Reject activation of SAME 30-day key on PC 2
        var pc2Svc = new OfflineLicenseService(licRepo, issuedRepo, devRepo, auditRepo, new FakeSystemInfo("APZZ-DEV-PC02-DDDD-EEEE-FFFF"), verifier, NullLogger<OfflineLicenseService>.Instance);
        var actPc2 = await pc2Svc.ActivateByKeyAsync(rec30.LicenseKey);
        Assert.False(actPc2.IsValid);
        Assert.Equal("License Already Used on Another PC", actPc2.Message);

        // 5. Activate 90-day license on PC 1, then revoke with reason and verify permanent rejection
        var act90 = await pc1Svc.ActivateByKeyAsync(rec90.LicenseKey);
        Assert.True(act90.IsValid);

        var (revOk, _, revRec) = await adminLicSvc.RevokeLicenseAsync(admins[3], rec90.LicenseId, "Key compromised");
        Assert.True(revOk);
        Assert.Equal(LicenseStatus.Revoked, revRec!.Status);

        var postRevokeVal = await pc1Svc.ValidateCurrentLicenseAsync();
        Assert.False(postRevokeVal.IsValid);
        Assert.Equal("License Revoked", postRevokeVal.Message);

        var postRevokeReActivate = await pc2Svc.ActivateByKeyAsync(rec90.LicenseKey);
        Assert.False(postRevokeReActivate.IsValid);
        Assert.Equal("License Revoked", postRevokeReActivate.Message);

        var (reactivateOk, _, _) = await adminLicSvc.UpdateLicenseStatusAsync(admins[0], rec90.LicenseId, LicenseStatus.Activated);
        Assert.False(reactivateOk);

        // 6. Activate Lifetime on PC 2, then Controlled Device Reset clears binding so PC 1 can re-activate
        var actLifePc2 = await pc2Svc.ActivateByKeyAsync(recLife.LicenseKey);
        Assert.True(actLifePc2.IsValid);

        var (resetOk, _, resetRec) = await adminLicSvc.ResetLicenseDeviceAsync(admins[0], recLife.LicenseId);
        Assert.True(resetOk);
        Assert.Equal(LicenseStatus.Unused, resetRec!.Status);
        Assert.Equal(string.Empty, resetRec.DeviceFingerprint);

        var rebindPc1 = await pc1Svc.ActivateByKeyAsync(recLife.LicenseKey);
        Assert.True(rebindPc1.IsValid);

        // 7. Invalid key check
        var invalidRes = await pc1Svc.ActivateByKeyAsync("123AB");
        Assert.False(invalidRes.IsValid);
        Assert.Equal("Invalid License Key", invalidRes.Message);

        // 8. Monotonically advancing future expiry handling (30-day expires after +31 days; Lifetime stays valid +50 years)
        var expiredRes = await pc1Svc.ActivateByKeyAsync(rec30.LicenseKey, DateTime.UtcNow.AddDays(31));
        Assert.False(expiredRes.IsValid);
        Assert.Equal(LicenseStatus.Expired, expiredRes.Status);
        Assert.Equal("License Expired", expiredRes.Message);

        var lifeFarFuture = await pc1Svc.ValidateCurrentLicenseAsync(DateTime.UtcNow.AddYears(50));
        Assert.True(lifeFarFuture.IsValid);

        // 9. Restart persistence + real dashboard metrics + audit trail attribution
        var freshStore = new LocalJsonStore(_pathProvider);
        var freshIssued = new IssuedLicenseRepository(freshStore);
        var metrics = await freshIssued.GetDashboardMetricsAsync();
        Assert.Equal(23, metrics.TotalLicenses);
        Assert.Equal(1, metrics.RevokedLicenses);

        var auditEntries = await new AuditRepository(freshStore).GetRecentAsync(50);
        Assert.Contains(auditEntries, a => a.Action == "LicenseGenerated" && a.Actor == "APZZ-ADMIN-05");
        Assert.Contains(auditEntries, a => a.Action == "LicenseRevoked" && a.Actor == "APZZ-ADMIN-04");
        Assert.Contains(auditEntries, a => a.Action == "LicenseDeviceReset" && a.Actor == "APZZ-ADMIN-01");
    }

    private sealed class FakeSystemInfo(string fingerprint) : ISystemInfoService
    {
        public HardwareStaticInfo GetStaticInfo() => new();
        public bool IsAdministrator() => false;
        public string GetMachineFingerprint() => fingerprint;
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }
}
