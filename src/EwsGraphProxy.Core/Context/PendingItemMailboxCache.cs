using Microsoft.Extensions.Caching.Memory;

namespace EwsGraphProxy.Core.Context;

/// <summary>
/// Remembers which mailbox a just-created item belongs to, for the short window
/// between CreateItem and a follow-up CreateAttachment/SendItem call. Dynamics
/// sometimes sends those follow-up calls without an ExchangeImpersonation header,
/// the same service-account gap CreateItem already works around via Message.From
/// (see Architecture.md "Known gaps"), except CreateAttachment/SendItem
/// requests carry no sender info at all to fall back to. Entries expire quickly;
/// this is not a general-purpose ItemId directory.
/// </summary>
public interface IPendingItemMailboxCache
{
    void Remember(string itemId, string mailboxSmtp);
    string? TryResolve(string itemId);
}

public sealed class PendingItemMailboxCache : IPendingItemMailboxCache
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(30);
    private readonly IMemoryCache _cache;

    public PendingItemMailboxCache(IMemoryCache cache) => _cache = cache;

    public void Remember(string itemId, string mailboxSmtp)
    {
        if (string.IsNullOrWhiteSpace(itemId) || string.IsNullOrWhiteSpace(mailboxSmtp)) return;
        _cache.Set(CacheKey(itemId), mailboxSmtp, Ttl);
    }

    public string? TryResolve(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return null;
        return _cache.TryGetValue(CacheKey(itemId), out string? smtp) ? smtp : null;
    }

    private static string CacheKey(string itemId) => $"item-mailbox:{itemId}";
}
