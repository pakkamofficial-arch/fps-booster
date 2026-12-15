using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;

namespace APZZ.Data.Repositories;

public sealed class SettingsRepository : ISettingsRepository
{
    private const string SettingsStoreName = "settings";
    private const string ProfilesStoreName = "optimization-profiles";
    private readonly LocalJsonStore _store;

    public SettingsRepository(LocalJsonStore store)
    {
        _store = store;
    }

    public async Task<AppSettingsModel> GetSettingsAsync(CancellationToken cancellationToken = default)
    {
        var dict = await _store.ReadAsync(
            SettingsStoreName,
            () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            cancellationToken).ConfigureAwait(false);

        return new AppSettingsModel
        {
            PollingIntervalMs = int.TryParse(dict.GetValueOrDefault(nameof(AppSettingsModel.PollingIntervalMs)), out var poll) ? Math.Clamp(poll, 500, 10000) : 1500,
            AutoDetectMsiOnStartup = !bool.TryParse(dict.GetValueOrDefault(nameof(AppSettingsModel.AutoDetectMsiOnStartup)), out var autoMsi) || autoMsi,
            ConfiguredMsiPath = dict.GetValueOrDefault(nameof(AppSettingsModel.ConfiguredMsiPath)) ?? string.Empty,
            ConfiguredPresentMonPath = dict.GetValueOrDefault(nameof(AppSettingsModel.ConfiguredPresentMonPath)) ?? string.Empty,
            ActivePerformanceMode = ParseModeOrDefault(dict.GetValueOrDefault(nameof(AppSettingsModel.ActivePerformanceMode))),
            RememberLocalSession = bool.TryParse(dict.GetValueOrDefault(nameof(AppSettingsModel.RememberLocalSession)), out var rem) && rem,
            StartWithWindows = bool.TryParse(dict.GetValueOrDefault(nameof(AppSettingsModel.StartWithWindows)), out var startWin) && startWin,
            MinimizeToTray = bool.TryParse(dict.GetValueOrDefault(nameof(AppSettingsModel.MinimizeToTray)), out var tray) && tray,
            LogRetentionDays = int.TryParse(dict.GetValueOrDefault(nameof(AppSettingsModel.LogRetentionDays)), out var days) ? Math.Clamp(days, 1, 90) : 14,
            LogLevel = dict.GetValueOrDefault(nameof(AppSettingsModel.LogLevel)) ?? "Information",
            ThemePreference = dict.GetValueOrDefault(nameof(AppSettingsModel.ThemePreference)) ?? "Dark",
            SoundEffectsEnabled = !bool.TryParse(dict.GetValueOrDefault(nameof(AppSettingsModel.SoundEffectsEnabled)), out var sfx) || sfx
        };
    }

    public Task SaveSettingsAsync(AppSettingsModel settings, CancellationToken cancellationToken = default) =>
        _store.UpdateAsync<Dictionary<string, string>, bool>(
            SettingsStoreName,
            () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            dict =>
            {
                var next = new Dictionary<string, string>(dict, StringComparer.OrdinalIgnoreCase)
                {
                    [nameof(AppSettingsModel.PollingIntervalMs)] = settings.PollingIntervalMs.ToString(),
                    [nameof(AppSettingsModel.AutoDetectMsiOnStartup)] = settings.AutoDetectMsiOnStartup.ToString(),
                    [nameof(AppSettingsModel.ConfiguredMsiPath)] = settings.ConfiguredMsiPath ?? string.Empty,
                    [nameof(AppSettingsModel.ConfiguredPresentMonPath)] = settings.ConfiguredPresentMonPath ?? string.Empty,
                    [nameof(AppSettingsModel.ActivePerformanceMode)] = settings.ActivePerformanceMode.ToString(),
                    [nameof(AppSettingsModel.RememberLocalSession)] = settings.RememberLocalSession.ToString(),
                    [nameof(AppSettingsModel.StartWithWindows)] = settings.StartWithWindows.ToString(),
                    [nameof(AppSettingsModel.MinimizeToTray)] = settings.MinimizeToTray.ToString(),
                    [nameof(AppSettingsModel.LogRetentionDays)] = settings.LogRetentionDays.ToString(),
                    [nameof(AppSettingsModel.LogLevel)] = settings.LogLevel,
                    [nameof(AppSettingsModel.ThemePreference)] = string.IsNullOrWhiteSpace(settings.ThemePreference) ? "Dark" : settings.ThemePreference,
                    [nameof(AppSettingsModel.SoundEffectsEnabled)] = settings.SoundEffectsEnabled.ToString()
                };
                return (next, true);
            },
            cancellationToken);

    public async Task<OptimizationProfileConfig> GetOptimizationProfileAsync(PerformanceMode mode, CancellationToken cancellationToken = default)
    {
        var list = await _store.ReadAsync(ProfilesStoreName, () => new List<OptimizationProfileConfig>(), cancellationToken).ConfigureAwait(false);
        return list.FirstOrDefault(p => p.Mode == mode) ?? new OptimizationProfileConfig { Mode = mode };
    }

    public Task SaveOptimizationProfileAsync(OptimizationProfileConfig config, CancellationToken cancellationToken = default) =>
        _store.UpdateAsync<List<OptimizationProfileConfig>, bool>(
            ProfilesStoreName,
            () => new List<OptimizationProfileConfig>(),
            list =>
            {
                var next = list.Where(p => p.Mode != config.Mode).ToList();
                next.Add(config with { UpdatedAtUtc = DateTime.UtcNow });
                return (next, true);
            },
            cancellationToken);

    private static PerformanceMode ParseModeOrDefault(string? raw)
    {
        if (Enum.TryParse<PerformanceMode>(raw, out var mode))
        {
            return mode;
        }
        return raw?.Equals("Competitive", StringComparison.OrdinalIgnoreCase) == true ||
               raw?.Equals("UltraLowLatency", StringComparison.OrdinalIgnoreCase) == true
            ? PerformanceMode.SmoothGaming
            : PerformanceMode.Balanced;
    }
}
