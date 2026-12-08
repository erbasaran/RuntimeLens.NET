using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Abstractions;

/// <summary>
/// Optional persistence capability implemented exclusively by durable storage providers (SQLite, JSONL)
/// to support root/multi-user management and user audit logging when dashboard authentication is enabled.
/// Transient in-memory providers intentionally do not implement this interface.
/// </summary>
public interface IRuntimeLensUserStore
{
    ValueTask<IReadOnlyList<DashboardUser>> GetUsersAsync(CancellationToken cancellationToken = default);
    ValueTask<DashboardUser?> GetUserByIdAsync(string userId, CancellationToken cancellationToken = default);
    ValueTask<DashboardUser?> GetUserByUsernameAsync(string username, CancellationToken cancellationToken = default);
    ValueTask SaveUserAsync(DashboardUser user, CancellationToken cancellationToken = default);
    ValueTask<bool> DeleteUserAsync(string userId, CancellationToken cancellationToken = default);

    ValueTask StoreAuditEntryAsync(DashboardAuditEntry entry, CancellationToken cancellationToken = default);
    ValueTask<PagedQueryResult<DashboardAuditEntry>> QueryAuditEntriesAsync(AuditQueryOptions queryOptions, CancellationToken cancellationToken = default);
}
