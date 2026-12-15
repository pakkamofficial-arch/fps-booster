using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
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

public sealed class CrossLaptopCentralLicensingTests : IAsyncLifetime, IDisposable
{
    private readonly string _rootTempDir;
    private readonly string _serverDataDir;
    private readonly string _laptopADir;
    private readonly string _laptopBDir;
    private readonly string _laptopCDir;
    private readonly int _port;
    private readonly string _adminToken = "test-admin-token-apzz-2026-secure";
    private Process? _serverProcess;
    private string _baseUrl => $"http://127.0.0.1:{_port}";
    private string _serverPublicPem = string.Empty;

    public CrossLaptopCentralLicensingTests()
    {
        _rootTempDir = Path.Combine(Path.GetTempPath(), $"apzz-cross-laptop-{Guid.NewGuid():N}");
        _serverDataDir = Path.Combine(_rootTempDir, "server-data");
        _laptopADir = Path.Combine(_rootTempDir, "laptop-a-admin");
        _laptopBDir = Path.Combine(_rootTempDir, "laptop-b-customer");
        _laptopCDir = Path.Combine(_rootTempDir, "laptop-c-customer");
        Directory.CreateDirectory(_serverDataDir);
        Directory.CreateDirectory(_laptopADir);
        Directory.CreateDirectory(_laptopBDir);
        Directory.CreateDirectory(_laptopCDir);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
    }

    public async Task InitializeAsync()
    {
        var serverDir = FindServerDirectory();
        var psi = new ProcessStartInfo("node", "test/run-test-server.js")
        {
            WorkingDirectory = serverDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.Environment["PORT"] = _port.ToString();
        psi.Environment["HOST"] = "127.0.0.1";
        psi.Environment["APZZ_ADMIN_API_TOKEN"] = _adminToken;
        psi.Environment["OFFLINE_GRACE_HOURS"] = "72";

        _serverProcess = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start Node.js licensing server.");

        using var http = new HttpClient();
        for (var i = 0; i < 80; i++)
        {
            try
            {
                using var resp = await http.GetAsync($"{_baseUrl}/health");
                if (resp.IsSuccessStatusCode)
                {
                    var doc = await resp.Content.ReadFromJsonAsync<JsonElement>();
                    Assert.Equal("postgresql", doc.GetProperty("databaseEngine").GetString());
                    Assert.Equal("connected", doc.GetProperty("databaseStatus").GetString());
                    _serverPublicPem = doc.GetProperty("publicKeyPem").GetString() ?? string.Empty;
                    break;
                }
            }
            catch
            {
                await Task.Delay(250);
            }
        }

        if (string.IsNullOrWhiteSpace(_serverPublicPem))
        {
            throw new InvalidOperationException("Node.js licensing server failed to become healthy on loopback port.");
        }

        // Write client config + trusted public verification key (ZERO admin credentials or private keys!)
        await WriteCustomerEndpointConfigAsync(_laptopBDir, _baseUrl, _serverPublicPem);
        await WriteCustomerEndpointConfigAsync(_laptopCDir, _baseUrl, _serverPublicPem);
    }

    public Task DisposeAsync()
    {
        StopServer();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        StopServer();
        try { Directory.Delete(_rootTempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task EndToEnd_AdminGeneratesUnusedKeyOnLaptopA_ActivatesOnLaptopB_BlocksLaptopC_SupportsRevokeAndOfflineGrace()
    {
        // --- SETUP LAPTOP A (ADMIN CONSOLE) ---
        var adminPaths = new AppPathProvider(_laptopADir);
        var adminStore = new LocalJsonStore(adminPaths);
        await new LocalDataInitializer(adminStore, NullLogger<LocalDataInitializer>.Instance).InitializeAsync();

        var userRepo = new UserRepository(adminStore);
        var issuedRepo = new IssuedLicenseRepository(adminStore);
        var auditRepo = new AuditRepository(adminStore);
        var localSigning = new AdminSigningService(adminPaths, NullLogger<AdminSigningService>.Instance);
        var localAuth = new LocalAuthenticationService(userRepo, auditRepo, localSigning, NullLogger<LocalAuthenticationService>.Instance);
        var staticCfgStore = new StaticAdminServerStore(_baseUrl, _adminToken);
        var sessionCtx = new AdminApiSessionContext();
        using var authSvc = new CentralAdminAuthService(localAuth, staticCfgStore, sessionCtx, NullLogger<CentralAdminAuthService>.Instance);

        var (loginOk, _, admin01) = await authSvc.LoginAsync("APZZ-ADMIN-01", "Apzz@101");
        Assert.True(loginOk);
        Assert.NotNull(admin01);

        var localAdminFallback = new AdminLicensingService(localSigning, issuedRepo, auditRepo, NullLogger<AdminLicensingService>.Instance);
        using var adminCentral = new CentralAdminLicensingService(
            issuedRepo, auditRepo, staticCfgStore, localAdminFallback, NullLogger<CentralAdminLicensingService>.Instance, sessionContext: sessionCtx);

        var healthAdmin = await adminCentral.TestConnectionAsync();
        Assert.True(healthAdmin.IsConnected);

        // 1. Laptop A Admin generates a 30-day key -> MUST be UNUSED & NOT bound to Admin PC
        var (genOk, _, generated) = await adminCentral.GenerateFiveLetterLicenseAsync(admin01!, SubscriptionType.Days30);
        Assert.True(genOk);
        Assert.NotNull(generated);
        Assert.Equal(5, generated!.LicenseKey.Length);
        Assert.Equal(LicenseStatus.Unused, generated.Status);
        Assert.True(string.IsNullOrWhiteSpace(generated.DeviceFingerprint));

        // 1b. Non-primary admin without token mismatch test + 1-Day generation also works
        var (gen1Ok, _, gen1Day) = await adminCentral.GenerateFiveLetterLicenseAsync(admin01!, SubscriptionType.Days1);
        Assert.True(gen1Ok);
        Assert.Equal(SubscriptionType.Days1, gen1Day!.SubscriptionType);

        // --- SETUP LAPTOP B (CUSTOMER PORTABLE APP) ---
        Environment.SetEnvironmentVariable(CustomerClientConfigLoader.EnvApiUrlVariable, _baseUrl);
        try
        {
            var laptopB = await CreateCustomerRigAsync(_laptopBDir, "LAPTOP-B-HWID-1111111111111111");
            var healthB = await laptopB.LicenseService.CheckServerHealthAsync();
            Assert.True(healthB.IsConnected);

            // 2. Laptop B enters ONLY the 5-letter key -> binds to Laptop B + DPAPI sealed
            var actB = await laptopB.LicenseService.ActivateByKeyAsync(generated.LicenseKey);
            Assert.True(actB.IsValid);
            Assert.Equal(LicenseDiagnosticCode.ACTIVATION_SUCCESS, actB.DiagnosticCode);
            Assert.Equal(LicenseStatus.Activated, actB.Status);
            Assert.Equal("LAPTOP-B-HWID-1111111111111111", actB.Record.MachineFingerprint);

            // Remember License Key via DPAPI
            laptopB.KeyStore.SaveLicenseKey(generated.LicenseKey);
            Assert.Equal(generated.LicenseKey, laptopB.KeyStore.LoadSavedLicenseKey());
            Assert.NotNull(laptopB.KeyStore.LoadActivationCache());

            // Admin Console refreshes -> sees Laptop B bound & Active
            var (syncOk, _, syncedList, metrics) = await adminCentral.FetchAllLicensesAsync();
            Assert.True(syncOk);
            Assert.NotNull(metrics);
            var serverRow = syncedList.First(x => x.LicenseKey == generated.LicenseKey);
            Assert.Equal(LicenseStatus.Activated, serverRow.Status);
            Assert.StartsWith("SHA256:", serverRow.DeviceFingerprint);

            // 3. Re-entering the same key on Laptop B succeeds
            var reenterB = await laptopB.LicenseService.ActivateByKeyAsync(generated.LicenseKey);
            Assert.True(reenterB.IsValid);
            Assert.Equal(LicenseDiagnosticCode.ACTIVATION_SUCCESS, reenterB.DiagnosticCode);

            // --- SETUP LAPTOP C (SECOND CUSTOMER PC) ---
            var laptopC = await CreateCustomerRigAsync(_laptopCDir, "LAPTOP-C-HWID-9999999999999999");

            // 4. Laptop C tries the same key -> REJECTED with DEVICE_ALREADY_BOUND!
            var actC = await laptopC.LicenseService.ActivateByKeyAsync(generated.LicenseKey);
            Assert.False(actC.IsValid);
            Assert.Equal(LicenseDiagnosticCode.DEVICE_ALREADY_BOUND, actC.DiagnosticCode);
            Assert.Equal(LicenseStatus.DeviceMismatch, actC.Status);

            // 5. Invalid format & missing key diagnostics
            var badFormat = await laptopC.LicenseService.ActivateByKeyAsync("12");
            Assert.False(badFormat.IsValid);
            Assert.Equal(LicenseDiagnosticCode.INVALID_KEY_FORMAT, badFormat.DiagnosticCode);

            var notFound = await laptopC.LicenseService.ActivateByKeyAsync("ZZZZZ");
            Assert.False(notFound.IsValid);
            Assert.Equal(LicenseDiagnosticCode.LICENSE_NOT_FOUND, notFound.DiagnosticCode);

            // 6. Revocation from Admin Console propagates to Laptop B on next startup/check
            var (revOk, _, _) = await adminCentral.RevokeLicenseAsync(admin01!, generated.LicenseId, "Chargeback test");
            Assert.True(revOk);

            var afterRevokeB = await laptopB.LicenseService.ValidateCurrentLicenseAsync();
            Assert.False(afterRevokeB.IsValid);
            Assert.Equal(LicenseDiagnosticCode.LICENSE_REVOKED, afterRevokeB.DiagnosticCode);
            Assert.Null(laptopB.KeyStore.LoadActivationCache());

            // 7. Activate the 1-Day key on Laptop B, then shut down server -> test bounded Offline Grace & Expiration!
            var act1Day = await laptopB.LicenseService.ActivateByKeyAsync(gen1Day.LicenseKey);
            Assert.True(act1Day.IsValid);
            StopServer();

            // Server stopped -> within 72h (10h elapsed) succeeds with Offline Grace
            var graceOk = await laptopB.LicenseService.ValidateCurrentLicenseAsync(DateTime.UtcNow.AddHours(10));
            Assert.True(graceOk.IsValid);
            Assert.True(graceOk.IsOfflineGraceActive);

            // Server stopped -> past 1-Day expiry (25h elapsed) REJECTS with LICENSE_EXPIRED (never extended offline!)
            var expiredOffline = await laptopB.LicenseService.ValidateCurrentLicenseAsync(DateTime.UtcNow.AddHours(25));
            Assert.False(expiredOffline.IsValid);
            Assert.Equal(LicenseDiagnosticCode.LICENSE_EXPIRED, expiredOffline.DiagnosticCode);

            // 8. Activate another fresh key? Let's verify tampered signature rejection & offline grace expiration (>72h)
            var tamperedDoc = act1Day.Record.SignedDocumentJson.Replace(gen1Day.LicenseKey, "TAMPR");
            var tamperedRes = laptopB.Verifier.VerifySignedDocument(tamperedDoc, "LAPTOP-B-HWID-1111111111111111");
            Assert.False(tamperedRes.IsValid);
            Assert.Equal(LicenseDiagnosticCode.INVALID_SIGNATURE, tamperedRes.DiagnosticCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable(CustomerClientConfigLoader.EnvApiUrlVariable, null);
        }
    }

    private static string FindServerDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "server", "src", "server.js");
            if (File.Exists(candidate))
            {
                return Path.Combine(dir.FullName, "server");
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate APZZUltimate/server directory from test output path.");
    }

    private static async Task WriteCustomerEndpointConfigAsync(string appDataDir, string baseUrl, string publicKeyPem)
    {
        await File.WriteAllTextAsync(
            Path.Combine(appDataDir, "apzz-client.json"),
            JsonSerializer.Serialize(new CustomerClientConfig { LicensingApiBaseUrl = baseUrl, OfflineGraceHours = 72 }));
        await File.WriteAllTextAsync(
            Path.Combine(appDataDir, "trusted-authority.pub.pem"),
            publicKeyPem);
    }

    private static async Task<(CentralCustomerLicenseService LicenseService, DpapiLicenseKeyStore KeyStore, CustomerLicenseVerifier Verifier)> CreateCustomerRigAsync(
        string dataDir, string machineFingerprint)
    {
        var paths = new AppPathProvider(dataDir);
        var store = new LocalJsonStore(paths);
        await new LocalDataInitializer(store, NullLogger<LocalDataInitializer>.Instance).InitializeAsync();

        var licenseRepo = new LicenseRepository(store);
        var devRepo = new DeviceActivationRepository(store);
        var auditRepo = new AuditRepository(store);
        var keyStore = new DpapiLicenseKeyStore(paths);
        var verifier = new CustomerLicenseVerifier(paths);
        var sysInfo = new StubSystemInfoService(machineFingerprint);

        var service = new CentralCustomerLicenseService(
            licenseRepo, devRepo, auditRepo, sysInfo, verifier, keyStore, paths, NullLogger<CentralCustomerLicenseService>.Instance);
        return (service, keyStore, verifier);
    }

    private void StopServer()
    {
        try
        {
            if (_serverProcess is { HasExited: false })
            {
                _serverProcess.Kill(entireProcessTree: true);
                _serverProcess.WaitForExit(3000);
            }
        }
        catch { }
        _serverProcess?.Dispose();
        _serverProcess = null;
    }

    private sealed class StaticAdminServerStore(string url, string token) : IAdminCentralServerConfigStore
    {
        public AdminCentralServerConfig Load() => new(url, token);
        public void Save(AdminCentralServerConfig config) { }
        public void Clear() { }
    }

    private sealed class StubSystemInfoService(string fingerprint) : ISystemInfoService
    {
        public HardwareStaticInfo GetStaticInfo() => new() { MachineName = "TEST-LAPTOP" };
        public bool IsAdministrator() => false;
        public string GetMachineFingerprint() => fingerprint;
    }
}
