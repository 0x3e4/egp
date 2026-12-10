namespace EwsGraphProxy.Core.Context;

/// <summary>
/// Persistence interface for SyncFolderHierarchy state. A token is the opaque
/// EWS SyncState string the proxy hands back to Dynamics; the value is the
/// set of Graph folder IDs known at the time the token was issued. The next
/// SyncFolderHierarchy call with that token diffs the current folder list
/// against this set to produce Create/Delete entries.
///
/// Tokens are scoped to a mailbox so a token issued for mailbox A can't be
/// (mis)used against mailbox B's hierarchy.
/// </summary>
public interface IFolderSyncStateStore
{
    /// <summary>Persists the folder set and returns a fresh EWS SyncState token.</summary>
    string Save(string mailboxSmtp, IReadOnlySet<string> folderIds);

    /// <summary>Returns the folder set associated with the token, or null if unknown / wrong mailbox.</summary>
    IReadOnlySet<string>? TryGet(string mailboxSmtp, string token);
}
