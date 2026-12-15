using APZZ.Core.Interfaces;
using APZZ.Core.Models;

namespace APZZ.Data.Repositories;

public sealed class AuditRepository : IAuditRepository
{
    private const string StoreName = "audit-logs";
    private readonly LocalJsonStore _store;

    public AuditRepository(LocalJsonStore store)
    {
        _store = store;
    }

    public Task InsertAsync(AuditLogEntry entry, CancellationToken cancellationToken = default) =>
        _store.UpdateAsync<List<AuditLogEntry>, bool>(
            StoreName,
            () => new List<AuditLogEntry>(),
            list =>
            {
                var nextId = list.Count == 0 ? 1 : list.Max(x => x.Id) + 1;
                var nextList = new List<AuditLogEntry>(list)
                {
                    entry with
                    {
                        Id = nextId,
                        TimestampUtc = entry.TimestampUtc == default ? DateTime.UtcNow : entry.TimestampUtc.ToUniversalTime()
                    }
                };
                if (nextList.Count > 2000)
                {
                    nextList = nextList.Skip(nextList.Count - 2000).ToList();
                }
                return (nextList, true);
            },
            cancellationToken);

    public async Task<IReadOnlyList<AuditLogEntry>> GetRecentAsync(int limit = 100, CancellationToken cancellationToken = default)
    {
        var list = await _store.ReadAsync(StoreName, () => new List<AuditLogEntry>(), cancellationToken).ConfigureAwait(false);
        return list.OrderByDescending(x => x.Id).Take(Math.Clamp(limit, 1, 500)).ToList();
    }
}
