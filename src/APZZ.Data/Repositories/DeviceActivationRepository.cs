using System.Globalization;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;

namespace APZZ.Data.Repositories;

public sealed class DeviceActivationRepository : IDeviceActivationRepository
{
    private const string StoreName = "device-activations";
    private const string SettingsStoreName = "settings";
    private const string MonotonicClockKey = "__SystemClockWatermarkUtc";
    private readonly LocalJsonStore _store;

    public DeviceActivationRepository(LocalJsonStore store)
    {
        _store = store;
    }

    public Task UpsertActivationAsync(DeviceActivationRecord record, CancellationToken cancellationToken = default) =>
        _store.UpdateAsync<List<DeviceActivationRecord>, bool>(
            StoreName,
            () => new List<DeviceActivationRecord>(),
            list =>
            {
                var filtered = list.Where(x =>
                    !(string.Equals(x.LicenseId, record.LicenseId, StringComparison.OrdinalIgnoreCase) &&
                      string.Equals(x.DeviceFingerprint, record.DeviceFingerprint, StringComparison.OrdinalIgnoreCase))).ToList();
                var nextId = filtered.Count == 0 ? 1 : filtered.Max(x => x.Id) + 1;
                filtered.Add(record with { Id = nextId });
                return (filtered, true);
            },
            cancellationToken);

    public async Task<DeviceActivationRecord?> GetLatestActivationAsync(CancellationToken cancellationToken = default)
    {
        var list = await _store.ReadAsync(StoreName, () => new List<DeviceActivationRecord>(), cancellationToken).ConfigureAwait(false);
        return list.OrderByDescending(x => x.Id).FirstOrDefault();
    }

    public async Task<DateTime?> GetMonotonicClockWatermarkUtcAsync(CancellationToken cancellationToken = default)
    {
        var dict = await _store.ReadAsync(
            SettingsStoreName,
            () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            cancellationToken).ConfigureAwait(false);

        if (!dict.TryGetValue(MonotonicClockKey, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt)
            ? dt.ToUniversalTime()
            : null;
    }

    public Task AdvanceMonotonicClockWatermarkUtcAsync(DateTime utcNow, CancellationToken cancellationToken = default)
    {
        var normalizedNow = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
        return _store.UpdateAsync<Dictionary<string, string>, bool>(
            SettingsStoreName,
            () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            dict =>
            {
                var next = new Dictionary<string, string>(dict, StringComparer.OrdinalIgnoreCase);
                var nextWatermark = normalizedNow;
                if (next.TryGetValue(MonotonicClockKey, out var raw) &&
                    !string.IsNullOrWhiteSpace(raw) &&
                    DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var existing) &&
                    existing.ToUniversalTime() > normalizedNow)
                {
                    nextWatermark = existing.ToUniversalTime();
                }

                next[MonotonicClockKey] = nextWatermark.ToString("O");
                return (next, true);
            },
            cancellationToken);
    }
}
