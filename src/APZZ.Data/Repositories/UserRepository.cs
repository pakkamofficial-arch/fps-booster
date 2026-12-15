using APZZ.Core.Interfaces;
using APZZ.Core.Models;

namespace APZZ.Data.Repositories;

public sealed class UserRepository : IUserRepository
{
    private const string StoreName = "local-admins";
    private const string SettingsStoreName = "settings";
    private readonly LocalJsonStore _store;

    public UserRepository(LocalJsonStore store)
    {
        _store = store;
    }

    public async Task<IReadOnlyList<UserAccount>> GetAllUsersAsync(CancellationToken cancellationToken = default)
    {
        var list = await _store.ReadAsync(StoreName, () => new List<UserAccount>(), cancellationToken).ConfigureAwait(false);
        return list.OrderByDescending(u => u.IsPrimaryAdmin).ThenBy(u => u.Id).ToList();
    }

    public async Task<UserAccount?> GetByUsernameAsync(string username, CancellationToken cancellationToken = default)
    {
        var trimmed = username.Trim();
        var list = await _store.ReadAsync(StoreName, () => new List<UserAccount>(), cancellationToken).ConfigureAwait(false);
        return list.FirstOrDefault(u => string.Equals(u.Username, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<UserAccount?> GetByIdAsync(long userId, CancellationToken cancellationToken = default)
    {
        var list = await _store.ReadAsync(StoreName, () => new List<UserAccount>(), cancellationToken).ConfigureAwait(false);
        return list.FirstOrDefault(u => u.Id == userId);
    }

    public async Task<bool> AnyAdminExistsAsync(CancellationToken cancellationToken = default)
    {
        var list = await _store.ReadAsync(StoreName, () => new List<UserAccount>(), cancellationToken).ConfigureAwait(false);
        return list.Count > 0;
    }

    public async Task<bool> UsernameExistsAnywhereAsync(string username, CancellationToken cancellationToken = default) =>
        await GetByUsernameAsync(username, cancellationToken).ConfigureAwait(false) is not null;

    public Task<long> CreateUserAsync(UserAccount user, CancellationToken cancellationToken = default) =>
        _store.UpdateAsync<List<UserAccount>, long>(
            StoreName,
            () => new List<UserAccount>(),
            list =>
            {
                var nextId = list.Count == 0 ? 1 : list.Max(u => u.Id) + 1;
                var next = new List<UserAccount>(list) { user with { Id = nextId, Username = user.Username.Trim() } };
                return (next, nextId);
            },
            cancellationToken);

    public Task UpdateUserAsync(UserAccount user, CancellationToken cancellationToken = default) =>
        _store.UpdateAsync<List<UserAccount>, bool>(
            StoreName,
            () => new List<UserAccount>(),
            list =>
            {
                var next = list.Select(u => u.Id == user.Id ? user : u).ToList();
                return (next, true);
            },
            cancellationToken);

    public Task UpdateLastLoginAsync(long userId, DateTime timestampUtc, CancellationToken cancellationToken = default) =>
        _store.UpdateAsync<List<UserAccount>, bool>(
            StoreName,
            () => new List<UserAccount>(),
            list =>
            {
                var next = list.Select(u => u.Id == userId
                    ? u with { LastLoginAtUtc = timestampUtc.ToUniversalTime(), FailedLoginCount = 0, LockedUntilUtc = null }
                    : u).ToList();
                return (next, true);
            },
            cancellationToken);

    public Task RecordFailedLoginAsync(long userId, int newFailedCount, DateTime? lockedUntilUtc, CancellationToken cancellationToken = default) =>
        _store.UpdateAsync<List<UserAccount>, bool>(
            StoreName,
            () => new List<UserAccount>(),
            list =>
            {
                var next = list.Select(u => u.Id == userId
                    ? u with { FailedLoginCount = newFailedCount, LockedUntilUtc = lockedUntilUtc?.ToUniversalTime() }
                    : u).ToList();
                return (next, true);
            },
            cancellationToken);

    public async Task<string?> GetSettingValueAsync(string key, CancellationToken cancellationToken = default)
    {
        var dict = await _store.ReadAsync(
            SettingsStoreName,
            () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            cancellationToken).ConfigureAwait(false);
        return dict.TryGetValue(key, out var val) ? val : null;
    }

    public Task SetSettingValueAsync(string key, string value, CancellationToken cancellationToken = default) =>
        _store.UpdateAsync<Dictionary<string, string>, bool>(
            SettingsStoreName,
            () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            dict =>
            {
                var next = new Dictionary<string, string>(dict, StringComparer.OrdinalIgnoreCase) { [key] = value };
                return (next, true);
            },
            cancellationToken);

    public Task DeleteUserAsync(long userId, CancellationToken cancellationToken = default) =>
        _store.UpdateAsync<List<UserAccount>, bool>(
            StoreName,
            () => new List<UserAccount>(),
            list => (list.Where(u => u.Id != userId).ToList(), true),
            cancellationToken);
}
