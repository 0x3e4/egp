using Microsoft.Extensions.Caching.Memory;

namespace EwsGraphProxy.Core.Context;

/// <summary>
/// What the log needs to describe a draft when Dynamics sends it. Dynamics creates a mail
/// in three calls (CreateItem SaveOnly, one CreateAttachment per file, SendItem); only the
/// first carries subject and recipients and only the second the attachments, so the
/// SendItem log line takes them from here. Holds raw values: apply MailLogPrivacy when logging.
/// </summary>
public sealed class DraftSummary
{
    private int _attachments;
    private long _attachmentBytes;

    public string? Subject { get; init; }
    public string? To { get; init; }
    public int CcCount { get; init; }
    public int BccCount { get; init; }

    public int Attachments => Volatile.Read(ref _attachments);
    public long AttachmentBytes => Interlocked.Read(ref _attachmentBytes);

    public void AddAttachment(long bytes)
    {
        Interlocked.Increment(ref _attachments);
        Interlocked.Add(ref _attachmentBytes, bytes);
    }
}

/// <summary>
/// Draft summaries keyed by the EWS item id handed to Dynamics, kept for the short window
/// between CreateItem and SendItem (same lifetime as <see cref="PendingItemMailboxCache"/>).
/// Logging only: a missing entry (restart, expiry) just means a shorter log line.
/// </summary>
public sealed class PendingDraftSummaries
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(30);
    private readonly IMemoryCache _cache;

    public PendingDraftSummaries(IMemoryCache cache) => _cache = cache;

    public void Remember(string itemId, DraftSummary summary)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return;
        _cache.Set(CacheKey(itemId), summary, Ttl);
    }

    public void AddAttachment(string itemId, long bytes)
    {
        if (!string.IsNullOrWhiteSpace(itemId) && _cache.TryGetValue(CacheKey(itemId), out DraftSummary? s))
            s!.AddAttachment(bytes);
    }

    /// <summary>Returns and forgets the summary (the draft is gone once sent).</summary>
    public DraftSummary? Take(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return null;
        var key = CacheKey(itemId);
        if (!_cache.TryGetValue(key, out DraftSummary? s)) return null;
        _cache.Remove(key);
        return s;
    }

    private static string CacheKey(string itemId) => $"draft-summary:{itemId}";
}
