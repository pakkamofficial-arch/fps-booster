using APZZ.Core.Interfaces;
using APZZ.Core.Models;

namespace APZZ.Data.Repositories;

public sealed class LicenseRepository : ILicenseRepository
{
    private const string StoreName = "local-license";
    private readonly LocalJsonStore _store;

    public LicenseRepository(LocalJsonStore store)
    {
        _store = store;
    }

    public Task<LicenseRecord?> GetActiveLicenseAsync(CancellationToken cancellationToken = default) =>
        _store.ReadAsync<LicenseRecord?>(StoreName, () => null, cancellationToken);

    public Task SaveLicenseAsync(LicenseRecord record, CancellationToken cancellationToken = default) =>
        _store.WriteAsync<LicenseRecord?>(StoreName, record with { Id = record.Id <= 0 ? 1 : record.Id }, cancellationToken);

    public Task ClearLicenseAsync(CancellationToken cancellationToken = default) =>
        _store.WriteAsync<LicenseRecord?>(StoreName, null, cancellationToken);
}
