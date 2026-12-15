using APZZ.Core.Enums;
using APZZ.Core.Models;
using APZZ.Data;
using APZZ.Data.Repositories;
using APZZ.Infrastructure.Services;
using APZZ.Licensing;
using APZZ.Licensing.Admin;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace APZZ.IntegrationTests;

public sealed class Prompt3SecurityAndLicensingTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AppPathProvider _pathProvider;
    private readonly LocalJsonStore _store;

    public Prompt3SecurityAndLicensingTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"apzz-p3-test-{Guid.NewGuid():N}");
        _pathProvider = new AppPathProvider(_tempDir);
        _store = new LocalJsonStore(_pathProvider);
    }

    [Fact]
    public async Task FiveAdminsProvisioning_RejectsSharedPasswords_AndLogsFailedAndUnauthorizedAttempts()
    {
        var init = new LocalDataInitializer(_store, NullLogger<LocalDataInitializer>.Instance);
        await init.InitializeAsync();

        var userRepo = new UserRepository(_store);
        var issuedRepo = new IssuedLicenseRepository(_store);
        var auditRepo = new AuditRepository(_store);
        var signingSvc = new AdminSigningService(_pathProvider, NullLogger<AdminSigningService>.Instance);
        var authSvc = new LocalAuthenticationService(userRepo, auditRepo, signingSvc, NullLogger<LocalAuthenticationService>.Instance);
        var adminLicSvc = new AdminLicensingService(signingSvc, issuedRepo, auditRepo, NullLogger<AdminLicensingService>.Instance);

        var sharedEntries = AuthorizedAdmins.Definitions
            .Select(d => new AdminProvisioningEntry(d.AdminId, "SameShared#2026"))
            .ToList();
        var (sharedOk, sharedMsg) = await authSvc.ProvisionFiveAdminsAsync(sharedEntries);
        Assert.False(sharedOk);
        Assert.Contains("Shared passwords are prohibited", sharedMsg);

        var uniqueEntries = new[]
        {
            new AdminProvisioningEntry("APZZ-ADMIN-01", "Alpha#Key2026!"),
            new AdminProvisioningEntry("APZZ-ADMIN-02", "Bravo#Key2026!"),
            new AdminProvisioningEntry("APZZ-ADMIN-03", "Charlie#Key2026!"),
            new AdminProvisioningEntry("APZZ-ADMIN-04", "Delta#Key2026!"),
            new AdminProvisioningEntry("APZZ-ADMIN-05", "Echo#Key2026!")
        };
        var (provOk, _) = await authSvc.ProvisionFiveAdminsAsync(uniqueEntries);
        Assert.True(provOk);
        Assert.True(signingSvc.IsSigningKeyProvisioned);

        var (badOk, _, badUser) = await authSvc.LoginAsync("APZZ-ADMIN-02", "WrongPassword#2026");
        Assert.False(badOk);
        Assert.Null(badUser);
        var admin02Record = await userRepo.GetByUsernameAsync("APZZ-ADMIN-02");
        Assert.Equal(1, admin02Record!.FailedLoginCount);

        var (ok5, _, admin05) = await authSvc.LoginAsync("APZZ-ADMIN-05", "Echo#Key2026!");
        Assert.True(ok5);

        // APZZ-ADMIN-05 can now create licenses cleanly, while still blocked from resetting passwords (Primary Admin ManageAdmins only)
        var (issue5Ok, _, lic5Rec) = await adminLicSvc.GenerateFiveLetterLicenseAsync(admin05!, SubscriptionType.Days30);
        Assert.True(issue5Ok);
        Assert.NotNull(lic5Rec);

        var (unauthResetOk, _) = await authSvc.ResetPasswordAsync(admin02Record.Id, "Hacked#Pass2026!", admin05!);
        Assert.False(unauthResetOk);

        var logs = await auditRepo.GetRecentAsync(20);
        Assert.Contains(logs, l => l.Action == "LoginFailed");
        Assert.Contains(logs, l => l.Action == "UnauthorizedOperationBlocked");
    }

    [Fact]
    public async Task OfflineSignedLicenseWorkflow_ValidatesValid_AndRejectsMismatchExpiredTamperedRevokedRollback()
    {
        var init = new LocalDataInitializer(_store, NullLogger<LocalDataInitializer>.Instance);
        await init.InitializeAsync();

        var userRepo = new UserRepository(_store);
        var licenseRepo = new LicenseRepository(_store);
        var issuedRepo = new IssuedLicenseRepository(_store);
        var devActRepo = new DeviceActivationRepository(_store);
        var auditRepo = new AuditRepository(_store);
        var sysInfo = new SystemInfoService();
        var signingSvc = new AdminSigningService(_pathProvider, NullLogger<AdminSigningService>.Instance);
        var authSvc = new LocalAuthenticationService(userRepo, auditRepo, signingSvc, NullLogger<LocalAuthenticationService>.Instance);
        var adminLicSvc = new AdminLicensingService(signingSvc, issuedRepo, auditRepo, NullLogger<AdminLicensingService>.Instance);

        await authSvc.ProvisionFiveAdminsAsync([
            new("APZZ-ADMIN-01", "Alpha#Key2026!"),
            new("APZZ-ADMIN-02", "Bravo#Key2026!"),
            new("APZZ-ADMIN-03", "Charlie#Key2026!"),
            new("APZZ-ADMIN-04", "Delta#Key2026!"),
            new("APZZ-ADMIN-05", "Echo#Key2026!")
        ]);
        var (_, _, admin01) = await authSvc.LoginAsync("APZZ-ADMIN-01", "Alpha#Key2026!");

        var verifier = new CustomerLicenseVerifier(_pathProvider);
        var customerLicSvc = new OfflineLicenseService(licenseRepo, issuedRepo, devActRepo, auditRepo, sysInfo, verifier, NullLogger<OfflineLicenseService>.Instance);

        // 1. Valid 365-day signed activation
        var reqJson = await customerLicSvc.ExportLicenseRequestAsync("EsportsPlayer", SubscriptionType.Days365);
        var (parseOk, _, parsedReq) = await adminLicSvc.ParseLicenseRequestAsync(admin01!, reqJson);
        Assert.True(parseOk);

        var (issueOk, _, issued) = await adminLicSvc.CreateAndSignLicenseAsync(
            admin01!,
            parsedReq!.CustomerIdentifier,
            parsedReq.DeviceFingerprint,
            parsedReq.RequestedSubscription);
        Assert.True(issueOk);

        var validImport = await customerLicSvc.ImportSignedLicenseAsync(issued!.SignedDocumentJson);
        Assert.True(validImport.IsValid);
        Assert.Equal(LicenseStatus.Activated, validImport.Status);

        // 2. Clock rollback detection: rolling clock backward by 2 hours must fail!
        var rollbackCheck = await customerLicSvc.ValidateCurrentLicenseAsync(DateTime.UtcNow.AddHours(-2));
        Assert.False(rollbackCheck.IsValid);
        Assert.Equal(LicenseStatus.ClockRollbackDetected, rollbackCheck.Status);

        // 3. Tampered license payload must be rejected
        var tamperedJson = issued.SignedDocumentJson.Replace("EsportsPlayer", "TamperedUser");
        var tamperedRes = await customerLicSvc.ImportSignedLicenseAsync(tamperedJson);
        Assert.False(tamperedRes.IsValid);
        Assert.Equal(LicenseStatus.InvalidSignature, tamperedRes.Status);

        // 4. Different-device activation must be rejected with DeviceMismatch
        var (_, _, otherDeviceIssued) = await adminLicSvc.CreateAndSignLicenseAsync(
            admin01!,
            "OtherCustomer",
            "APZZ-DEV-FFFFFF-EEEEEE-DDDDDD-CCCCCC",
            SubscriptionType.Days30);
        var mismatchRes = await customerLicSvc.ImportSignedLicenseAsync(otherDeviceIssued!.SignedDocumentJson);
        Assert.False(mismatchRes.IsValid);
        Assert.Equal(LicenseStatus.DeviceMismatch, mismatchRes.Status);
        Assert.True(mismatchRes.CanRequestControlledRecovery);

        // 5. Expired license must be rejected by verifier
        var expiredPayload = new LicensePayload
        {
            LicenseId = "LIC-EXPIRED-01",
            LicenseKey = "APZZ-0000-0000-0000-0001",
            CustomerIdentifier = "ExpiredUser",
            DeviceFingerprint = sysInfo.GetMachineFingerprint(),
            IssuedAtUtc = DateTime.UtcNow.AddDays(-60),
            ExpiresAtUtc = DateTime.UtcNow.AddDays(-1),
            SubscriptionType = SubscriptionType.Days30,
            Status = LicenseStatus.Activated,
            IssuedByAdminId = "APZZ-ADMIN-01"
        };
        var expiredSigned = signingSvc.SignLicensePayload(expiredPayload);
        var expiredJson = System.Text.Json.JsonSerializer.Serialize(expiredSigned);
        var expiredRes = verifier.VerifySignedDocument(expiredJson, sysInfo.GetMachineFingerprint());
        Assert.False(expiredRes.IsValid);
        Assert.Equal(LicenseStatus.Expired, expiredRes.Status);

        // 6. Lifetime license remains valid far in the future
        var (_, _, lifetimeIssued) = await adminLicSvc.CreateAndSignLicenseAsync(
            admin01!, "LifetimeCustomer", sysInfo.GetMachineFingerprint(), SubscriptionType.Lifetime);
        var lifeRes = verifier.VerifySignedDocument(lifetimeIssued!.SignedDocumentJson, sysInfo.GetMachineFingerprint(), DateTime.UtcNow.AddYears(25));
        Assert.True(lifeRes.IsValid);
        Assert.Null(lifeRes.Record.ExpiresAtUtc);

        // 7. Revoked license update must be rejected on device
        var (revOk, _, revokedRecord) = await adminLicSvc.UpdateLicenseStatusAsync(admin01!, issued.LicenseId, LicenseStatus.Revoked);
        Assert.True(revOk);
        var revokedRes = await customerLicSvc.ImportSignedLicenseAsync(revokedRecord!.SignedDocumentJson);
        Assert.False(revokedRes.IsValid);
        Assert.Equal(LicenseStatus.Revoked, revokedRes.Status);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
        }
        catch { }
    }
}
