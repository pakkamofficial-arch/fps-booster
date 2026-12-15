using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using Microsoft.Extensions.Logging;

namespace APZZ.Data;

public sealed class LocalDataInitializer : IDatabaseInitializer
{
    public static readonly IReadOnlyList<string> RequiredStores =
    [
        "settings",
        "optimization-profiles",
        "optimization-history",
        "backup-history",
        "audit-logs"
    ];

    private readonly LocalJsonStore _store;
    private readonly ILogger<LocalDataInitializer> _logger;

    public LocalDataInitializer(LocalJsonStore store, ILogger<LocalDataInitializer> logger)
    {
        _store = store;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_store.StateDirectory);

        await EnsureStoreExistsAsync("settings", () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), cancellationToken).ConfigureAwait(false);
        await EnsureStoreExistsAsync("optimization-history", () => new List<OptimizationRunRecord>(), cancellationToken).ConfigureAwait(false);
        await EnsureStoreExistsAsync("backup-history", () => new List<RestoreBackupRecord>(), cancellationToken).ConfigureAwait(false);
        await EnsureStoreExistsAsync("audit-logs", () => new List<AuditLogEntry>(), cancellationToken).ConfigureAwait(false);

        await _store.UpdateAsync<List<OptimizationProfileConfig>, bool>(
            "optimization-profiles",
            () => new List<OptimizationProfileConfig>(),
            profiles =>
            {
                var defaults = new[]
                {
                    new OptimizationProfileConfig
                    {
                        Mode = PerformanceMode.Balanced,
                        PrioritizeMsiProcess = false,
                        SetHighPerformancePowerPlan = false,
                        TrimBackgroundWorkingSets = false,
                        DisableBackgroundThrottling = false,
                        OptimizeNetworkLatency = false,
                        PowerPlanPreference = "Balanced",
                        UpdatedAtUtc = DateTime.UtcNow
                    },
                    new OptimizationProfileConfig
                    {
                        Mode = PerformanceMode.SmoothGaming,
                        PrioritizeMsiProcess = true,
                        SetHighPerformancePowerPlan = true,
                        TrimBackgroundWorkingSets = false,
                        DisableBackgroundThrottling = true,
                        OptimizeNetworkLatency = false,
                        PowerPlanPreference = "HighPerformance",
                        UpdatedAtUtc = DateTime.UtcNow
                    },
                    new OptimizationProfileConfig
                    {
                        Mode = PerformanceMode.LiveGaming,
                        PrioritizeMsiProcess = true,
                        SetHighPerformancePowerPlan = false,
                        TrimBackgroundWorkingSets = false,
                        DisableBackgroundThrottling = false,
                        OptimizeNetworkLatency = false,
                        PowerPlanPreference = "Balanced",
                        UpdatedAtUtc = DateTime.UtcNow
                    }
                };

                var next = new List<OptimizationProfileConfig>(profiles);
                foreach (var def in defaults)
                {
                    if (!next.Any(p => p.Mode == def.Mode))
                    {
                        next.Add(def);
                    }
                }
                return (next, true);
            },
            cancellationToken).ConfigureAwait(false);

        await _store.WriteManifestAsync(new
        {
            StorageEngine = "LocalJsonStore+DPAPI",
            CentralLicensingDatabase = "PostgreSQL",
            InitializedAtUtc = DateTime.UtcNow
        }, cancellationToken).ConfigureAwait(false);

        var (valid, missing) = await ValidateSchemaAsync(cancellationToken).ConfigureAwait(false);
        if (!valid)
        {
            throw new InvalidOperationException($"Local persistence validation failed. Missing stores: {string.Join(", ", missing)}");
        }

        _logger.LogInformation("Local persistent JSON stores initialized (zero SQLite).");
    }

    public Task<(bool IsValid, IReadOnlyList<string> MissingTables)> ValidateSchemaAsync(CancellationToken cancellationToken = default)
    {
        var missing = RequiredStores.Where(s => !File.Exists(_store.GetFilePath(s))).ToList();
        return Task.FromResult<(bool, IReadOnlyList<string>)>((missing.Count == 0, missing));
    }

    private async Task EnsureStoreExistsAsync<T>(string name, Func<T> factory, CancellationToken cancellationToken)
    {
        var path = _store.GetFilePath(name);
        if (!File.Exists(path))
        {
            await _store.WriteAsync(name, factory(), cancellationToken).ConfigureAwait(false);
        }
    }
}
