using System.Collections.Concurrent;

namespace EwsGraphProxy.Core.Context;

/// <summary>
/// In-memory <see cref="IFolderSyncStateStore"/>. Lost on restart; Dynamics
/// then re-issues SyncFolderHierarchy without a SyncState and rediscovers
/// the hierarchy. Use the EF Core impl (Host/Persistence) for prod.
/// </summary>
public sealed class InMemoryFolderSyncStateStore : IFolderSyncStateStore
{
    private readonly ConcurrentDictionary<string, IReadOnlySet<string>> _states = new();

    public string Save(string mailboxSmtp, IReadOnlySet<string> folderIds)
    {
        var token = Guid.NewGuid().ToString("N");
        _states[Key(mailboxSmtp, token)] = folderIds;
        return token;
    }

    public IReadOnlySet<string>? TryGet(string mailboxSmtp, string token) =>
        _states.TryGetValue(Key(mailboxSmtp, token), out var set) ? set : null;

    private static string Key(string mailbox, string token) => $"{mailbox}|{token}";
}
