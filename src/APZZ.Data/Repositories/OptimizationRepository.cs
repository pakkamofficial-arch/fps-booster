using APZZ.Core.Interfaces;
using APZZ.Core.Models;

namespace APZZ.Data.Repositories;

public sealed class OptimizationRepository : IOptimizationRepository
{
    private const string StoreName = "optimization-history";
    private readonly LocalJsonStore _store;

    public OptimizationRepository(LocalJsonStore store)
    {
        _store = store;
    }

    public Task<long> InsertRunAsync(OptimizationRunRecord run, CancellationToken cancellationToken = default) =>
        _store.UpdateAsync<List<OptimizationRunRecord>, long>(
            StoreName,
            () => new List<OptimizationRunRecord>(),
            list =>
            {
                var nextId = list.Count == 0 ? 1 : list.Max(x => x.Id) + 1;
                var nextList = new List<OptimizationRunRecord>(list) { run with { Id = nextId } };
                return (nextList, nextId);
            },
            cancellationToken);

    public async Task<OptimizationRunRecord?> GetLatestRunAsync(CancellationToken cancellationToken = default)
    {
        var list = await GetRecentRunsAsync(1, cancellationToken).ConfigureAwait(false);
        return list.FirstOrDefault();
    }

    public async Task<IReadOnlyList<OptimizationRunRecord>> GetRecentRunsAsync(int limit = 25, CancellationToken cancellationToken = default)
    {
        var list = await _store.ReadAsync(StoreName, () => new List<OptimizationRunRecord>(), cancellationToken).ConfigureAwait(false);
        return list.OrderByDescending(x => x.Id).Take(Math.Clamp(limit, 1, 200)).ToList();
    }
}
