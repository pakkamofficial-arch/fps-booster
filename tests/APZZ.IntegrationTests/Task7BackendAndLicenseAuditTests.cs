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

public sealed class Task7BackendAndLicenseAuditTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AppPathProvider _pathProvider;
    private readonly LocalJsonStore _store;

    public Task7BackendAndLicenseAuditTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"apzz-t7-test-{Guid.NewGuid():N}");
        _pathProvider = new AppPathProvider(_tempDir);
        _store = new LocalJsonStore(_pathProvider);
    }

    [Fact]
    public async Task LocalPersistenceInitialization_PersistsAllStoresAndPassesValidation_WithoutSqlite()
    {
        var initializer = new LocalDataInitializer(_store, NullLogger<LocalDataInitializer>.Instance);
        await initializer.InitializeAsync();

        var (valid, missing) = await initializer.ValidateSchemaAsync();
        Assert.True(valid, string.Join(",", missing));

        var settingsRepo = new SettingsRepository(_store);
        await settingsRepo.SaveSettingsAsync(new AppSettingsModel { PollingIntervalMs = 2500 });
        Assert.Equal(2500, (await settingsRepo.GetSettingsAsync()).PollingIntervalMs);

        var optRepo = new OptimizationRepository(_store);
        await optRepo.InsertRunAsync(new OptimizationRunRecord
        {
            Mode = PerformanceMode.Balanced,
            ActionType = "StartBoost",
            Status = OptimizationStatus.Active,
            Summary = "Persisted run",
            DetailsJson = "[]",
            StartedAtUtc = DateTime.UtcNow
        });
        Assert.Single(await optRepo.GetRecentRunsAsync());

        var backupRepo = new BackupRepository(_store);
        await backupRepo.InsertBackupAsync(new RestoreBackupRecord
        {
            Name = "PersistedSnap",
            TriggerType = "Manual",
            SnapshotJson = "{}",
            FilePath = "",
            CreatedAtUtc = DateTime.UtcNow
        });
        Assert.Single(await backupRepo.GetBackupsAsync());
    }

    [Fact]
    public async Task CustomerVerifier_DefaultEmbeddedKey_IsValidAsn1Spki_WithoutAdminVault()
    {
        var verifier = new CustomerLicenseVerifier(_pathProvider);
        Assert.Equal(16, verifier.PublicKeyThumbprint.Length);

        var res = verifier.VerifySignedDocument("{\"Payload\":{\"LicenseId\":\"X\",\"DeviceFingerprint\":\"Y\"},\"SignatureBase64\":\"AAAA\"}", "Y");
        Assert.False(res.IsValid);
        Assert.Equal(LicenseStatus.InvalidSignature, res.Status);

        var licSvc = new OfflineLicenseService(
            new LicenseRepository(_store),
            new IssuedLicenseRepository(_store),
            new DeviceActivationRepository(_store),
            new AuditRepository(_store),
            new SystemInfoService(),
            verifier,
            NullLogger<OfflineLicenseService>.Instance);

        await new LocalDataInitializer(_store, NullLogger<LocalDataInitializer>.Instance).InitializeAsync();
        var status = await licSvc.ValidateCurrentLicenseAsync();
        Assert.False(status.IsValid);
        Assert.Equal(LicenseStatus.Unlicensed, status.Status);
    }

    [Fact]
    public void CustomerDesktopProject_DoesNotExposeLicenseManagementOrMoreNav_AndHasNoAdminSigningOrSqliteReference()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var mainWindowXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "APZZ.Desktop", "MainWindow.xaml"));
        var desktopCsproj = File.ReadAllText(Path.Combine(repoRoot, "src", "APZZ.Desktop", "APZZ.Desktop.csproj"));
        var dataCsproj = File.ReadAllText(Path.Combine(repoRoot, "src", "APZZ.Data", "APZZ.Data.csproj"));
        var appCs = File.ReadAllText(Path.Combine(repoRoot, "src", "APZZ.Desktop", "App.xaml.cs"));

        Assert.DoesNotContain("License Management", mainWindowXaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("License Activation", mainWindowXaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Admin Management", mainWindowXaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(">More<", mainWindowXaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Content=\"More\"", mainWindowXaml, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("Content=\"Dashboard\"", mainWindowXaml);
        Assert.Contains("Content=\"Optimization Center\"", mainWindowXaml);
        Assert.Contains("Content=\"Live Performance Monitor\"", mainWindowXaml);
        Assert.Contains("Content=\"MSI Integration\"", mainWindowXaml);
        Assert.Contains("Content=\"Safety Center\"", mainWindowXaml);
        Assert.Contains("Content=\"Settings\"", mainWindowXaml);

        Assert.DoesNotContain("APZZ.Licensing.Admin", desktopCsproj);
        Assert.DoesNotContain("AdminSigningService", appCs);
        Assert.DoesNotContain("AdminLicensingService", appCs);
        Assert.DoesNotContain("Microsoft.Data.Sqlite", dataCsproj);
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
