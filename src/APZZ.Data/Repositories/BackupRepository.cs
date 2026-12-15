using APZZ.Core.Interfaces;
using APZZ.Core.Models;

namespace APZZ.Data.Repositories;

public sealed class BackupRepository : IBackupRepository
{
    private const string StoreName = "backup-history";
    private readonly LocalJsonStore _store;

    public BackupRepository(LocalJsonStore store)
    {
        _store = store;
    }

    public Task<long> InsertBackupAsync(RestoreBackupRecord backup, CancellationToken cancellationToken = default) =>
        _store.UpdateAsync<List<RestoreBackupRecord>, long>(
            StoreName,
            () => new List<RestoreBackupRecord>(),
            list =>
            {
                var nextId = list.Count == 0 ? 1 : list.Max(x => x.Id) + 1;
                var item = backup with { Id = nextId };
                var nextList = new List<RestoreBackupRecord>(list) { item };
                return (nextList, nextId);
            },
            cancellationToken);

    public async Task<IReadOnlyList<RestoreBackupRecord>> GetBackupsAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        var list = await _store.ReadAsync(StoreName, () => new List<RestoreBackupRecord>(), cancellationToken).ConfigureAwait(false);
        return list.OrderByDescending(x => x.Id).Take(Math.Clamp(limit, 1, 200)).ToList();
    }

    public async Task<RestoreBackupRecord?> GetLatestUnrestoredBackupAsync(CancellationToken cancellationToken = default)
    {
        var list = await _store.ReadAsync(StoreName, () => new List<RestoreBackupRecord>(), cancellationToken).ConfigureAwait(false);
        return list.Where(x => !x.IsRestored).OrderByDescending(x => x.Id).FirstOrDefault();
    }

    public Task MarkRestoredAsync(long backupId, DateTime restoredAtUtc, CancellationToken cancellationToken = default) =>
        _store.UpdateAsync<List<RestoreBackupRecord>, bool>(
            StoreName,
            () => new List<RestoreBackupRecord>(),
            list =>
            {
                var nextList = list.Select(b => b.Id == backupId
                    ? b with { IsRestored = true, RestoredAtUtc = restoredAtUtc.ToUniversalTime() }
                    : b).ToList();
                return (nextList, true);
            },
            cancellationToken);

    public Task DeleteBackupAsync(long backupId, CancellationToken cancellationToken = default) =>
        _store.UpdateAsync<List<RestoreBackupRecord>, bool>(
            StoreName,
            () => new List<RestoreBackupRecord>(),
            list => (list.Where(b => b.Id != backupId).ToList(), true),
            cancellationToken);
}
