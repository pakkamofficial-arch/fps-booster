using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;

namespace APZZ.Data.Repositories;

public sealed class IssuedLicenseRepository : IIssuedLicenseRepository
{
    private const string StoreName = "local-issued-licenses";
    private const string RevokedStoreName = "local-revocations";
    private readonly LocalJsonStore _store;

    public IssuedLicenseRepository(LocalJsonStore store)
    {
        _store = store;
    }

    public Task<long> UpsertAsync(IssuedLicenseRecord record, CancellationToken cancellationToken = default) =>
        _store.UpdateAsync<List<IssuedLicenseRecord>, long>(
            StoreName,
            () => new List<IssuedLicenseRecord>(),
            list =>
            {
                var existing = list.FirstOrDefault(x => string.Equals(x.LicenseId, record.LicenseId, StringComparison.OrdinalIgnoreCase));
                var id = existing?.Id ?? (list.Count == 0 ? 1 : list.Max(x => x.Id) + 1);
                var next = list.Where(x => !string.Equals(x.LicenseId, record.LicenseId, StringComparison.OrdinalIgnoreCase)).ToList();
                next.Add(record with { Id = id });
                return (next, id);
            },
            cancellationToken);

    public async Task<IReadOnlyList<IssuedLicenseRecord>> GetAllAsync(int limit = 200, CancellationToken cancellationToken = default)
    {
        var list = await _store.ReadAsync(StoreName, () => new List<IssuedLicenseRecord>(), cancellationToken).ConfigureAwait(false);
        var revocations = await _store.ReadAsync(RevokedStoreName, () => new Dictionary<string, RevocationItem>(StringComparer.OrdinalIgnoreCase), cancellationToken).ConfigureAwait(false);

        return list
            .Select(item => revocations.TryGetValue(item.LicenseId, out var rev)
                ? item with
                {
                    Status = LicenseStatus.Revoked,
                    RevokedBy = string.IsNullOrWhiteSpace(item.RevokedBy) ? rev.RevokedBy : item.RevokedBy,
                    RevokedAtUtc = item.RevokedAtUtc ?? rev.RevokedAtUtc,
                    RevocationReason = string.IsNullOrWhiteSpace(item.RevocationReason) ? rev.Reason : item.RevocationReason
                }
                : item)
            .OrderByDescending(x => x.Id)
            .Take(Math.Clamp(limit, 1, 500))
            .ToList();
    }

    public async Task<IssuedLicenseRecord?> GetByLicenseIdAsync(string licenseId, CancellationToken cancellationToken = default)
    {
        var all = await GetAllAsync(500, cancellationToken).ConfigureAwait(false);
        return all.FirstOrDefault(x => string.Equals(x.LicenseId, licenseId, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<IssuedLicenseRecord?> GetByLicenseKeyAsync(string licenseKey, CancellationToken cancellationToken = default)
    {
        var normalized = LicenseKeyGenerator.NormalizeKey(licenseKey);
        var all = await GetAllAsync(500, cancellationToken).ConfigureAwait(false);
        return all.FirstOrDefault(x => string.Equals(x.LicenseKey, normalized, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<bool> KeyExistsOrWasRevokedAsync(string licenseKey, CancellationToken cancellationToken = default)
    {
        var normalized = LicenseKeyGenerator.NormalizeKey(licenseKey);
        var all = await GetAllAsync(500, cancellationToken).ConfigureAwait(false);
        return all.Any(x => string.Equals(x.LicenseKey, normalized, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<(bool Bound, string Message, IssuedLicenseRecord? Updated)> TryBindDeviceOnFirstActivationAsync(
        string licenseId,
        string deviceFingerprint,
        string customerIdentifier,
        DateTime utcNow,
        CancellationToken cancellationToken = default)
    {
        var fp = (deviceFingerprint ?? string.Empty).Trim().ToUpperInvariant();
        var cust = string.IsNullOrWhiteSpace(customerIdentifier) ? Environment.MachineName : customerIdentifier.Trim();
        var nowUtc = utcNow.Kind == DateTimeKind.Utc ? utcNow : utcNow.ToUniversalTime();
        var revocations = await _store.ReadAsync(RevokedStoreName, () => new Dictionary<string, RevocationItem>(StringComparer.OrdinalIgnoreCase), cancellationToken).ConfigureAwait(false);

        return await _store.UpdateAsync<List<IssuedLicenseRecord>, (bool, string, IssuedLicenseRecord?)>(
            StoreName,
            () => new List<IssuedLicenseRecord>(),
            list =>
            {
                var current = list.FirstOrDefault(x => string.Equals(x.LicenseId, licenseId, StringComparison.OrdinalIgnoreCase));
                if (current is null)
                {
                    return (list, (false, "Invalid License Key", null));
                }

                if (current.Status == LicenseStatus.Revoked || !string.IsNullOrWhiteSpace(current.RevokedBy) || revocations.ContainsKey(current.LicenseId))
                {
                    return (list, (false, "License Revoked", current with { Status = LicenseStatus.Revoked }));
                }

                if (SubscriptionValidityCalculator.IsExpired(current.ExpiresAtUtc, nowUtc))
                {
                    return (list, (false, "License Expired", current with { Status = LicenseStatus.Expired }));
                }

                if (!string.IsNullOrWhiteSpace(current.DeviceFingerprint) &&
                    !string.Equals(current.DeviceFingerprint, fp, StringComparison.OrdinalIgnoreCase))
                {
                    return (list, (false, "License Already Used on Another PC", current));
                }

                var activatedAt = current.ActivatedAtUtc ?? nowUtc;
                var updated = current with
                {
                    DeviceFingerprint = fp,
                    CustomerIdentifier = cust,
                    Status = LicenseStatus.Activated,
                    ActivatedAtUtc = activatedAt,
                    LastValidatedUtc = nowUtc,
                    UpdatedAtUtc = nowUtc
                };

                var next = list.Select(x => x.Id == current.Id ? updated : x).ToList();
                return (next, (true, "License Activated Successfully", updated));
            },
            cancellationToken).ConfigureAwait(false);
    }

    public Task RecordValidationTimestampAsync(string licenseId, DateTime utcNow, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(licenseId)) return Task.CompletedTask;
        var nowUtc = utcNow.Kind == DateTimeKind.Utc ? utcNow : utcNow.ToUniversalTime();
        return _store.UpdateAsync<List<IssuedLicenseRecord>, bool>(
            StoreName,
            () => new List<IssuedLicenseRecord>(),
            list =>
            {
                var next = list.Select(x => string.Equals(x.LicenseId, licenseId, StringComparison.OrdinalIgnoreCase)
                    ? x with { LastValidatedUtc = nowUtc, UpdatedAtUtc = nowUtc }
                    : x).ToList();
                return (next, true);
            },
            cancellationToken);
    }

    public async Task<AdminDashboardMetrics> GetDashboardMetricsAsync(CancellationToken cancellationToken = default)
    {
        var all = await GetAllAsync(500, cancellationToken).ConfigureAwait(false);
        int active = 0, unused = 0, expired = 0, revoked = 0;
        var activeDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var lic in all)
        {
            switch (lic.EffectiveStatus)
            {
                case LicenseStatus.Activated:
                    active++;
                    if (!string.IsNullOrWhiteSpace(lic.DeviceFingerprint)) activeDevices.Add(lic.DeviceFingerprint);
                    break;
                case LicenseStatus.Unused:
                    unused++;
                    break;
                case LicenseStatus.Expired:
                    expired++;
                    break;
                case LicenseStatus.Revoked:
                    revoked++;
                    break;
            }
        }

        return new AdminDashboardMetrics
        {
            TotalLicenses = all.Count,
            ActiveLicenses = active,
            UnusedLicenses = unused,
            ExpiredLicenses = expired,
            RevokedLicenses = revoked,
            TotalActivatedDevices = activeDevices.Count
        };
    }

    public async Task<IReadOnlyList<IssuedLicenseRecord>> GetRecentlyActivatedAsync(int limit = 10, CancellationToken cancellationToken = default)
    {
        var all = await GetAllAsync(500, cancellationToken).ConfigureAwait(false);
        return all.Where(l => l.ActivatedAtUtc.HasValue && !string.IsNullOrWhiteSpace(l.DeviceFingerprint))
            .OrderByDescending(l => l.ActivatedAtUtc)
            .Take(limit)
            .ToList();
    }

    public async Task<IReadOnlyList<IssuedLicenseRecord>> GetRecentlyRevokedAsync(int limit = 10, CancellationToken cancellationToken = default)
    {
        var all = await GetAllAsync(500, cancellationToken).ConfigureAwait(false);
        return all.Where(l => l.Status == LicenseStatus.Revoked)
            .OrderByDescending(l => l.RevokedAtUtc ?? l.UpdatedAtUtc)
            .Take(limit)
            .ToList();
    }

    public async Task<bool> IsRevokedLocallyAsync(string licenseId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(licenseId)) return false;
        var revocations = await _store.ReadAsync(RevokedStoreName, () => new Dictionary<string, RevocationItem>(StringComparer.OrdinalIgnoreCase), cancellationToken).ConfigureAwait(false);
        return revocations.ContainsKey(licenseId);
    }

    public Task MarkRevokedLocallyAsync(string licenseId, string reason, string actor, CancellationToken cancellationToken = default) =>
        _store.UpdateAsync<Dictionary<string, RevocationItem>, bool>(
            RevokedStoreName,
            () => new Dictionary<string, RevocationItem>(StringComparer.OrdinalIgnoreCase),
            dict =>
            {
                var next = new Dictionary<string, RevocationItem>(dict, StringComparer.OrdinalIgnoreCase)
                {
                    [licenseId] = new RevocationItem(licenseId, reason, actor, DateTime.UtcNow)
                };
                return (next, true);
            },
            cancellationToken);

    private sealed record RevocationItem(string LicenseId, string Reason, string RevokedBy, DateTime RevokedAtUtc);
}
