using System.Collections.Concurrent;
using EwsGraphProxy.Core.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EwsGraphProxy.Graph;

/// <summary>
/// Thrown when sending would exceed a <see cref="SendLimitOptions"/> limit.
/// <see cref="Permanent"/> = the single message alone is larger than a limit and can never be
/// sent (Dynamics should mark it failed); otherwise Dynamics just retries later.
/// </summary>
public sealed class SendLimitExceededException : Exception
{
    public SendLimitExceededException(string mailbox, string reason, bool permanent)
        : base($"Send limit for {mailbox}: {reason}")
    {
        Mailbox = mailbox;
        Permanent = permanent;
    }

    public string Mailbox { get; }
    public bool Permanent { get; }
}

/// <summary>
/// Counts what EGP sends per sender mailbox (messages per minute, recipients per hour and per
/// rolling 24 h) plus optionally across all mailboxes per hour, and refuses a send that would
/// cross a limit. Keeps EGP below Exchange Online's per-mailbox limits (30 messages/min,
/// 10,000 recipients/day, outbound spam policy recipients/hour), whose hourly breach can block
/// the mailbox from sending altogether. Those Exchange limits are shared with the user's own
/// Outlook and with any other EGP instance, which this counter cannot see, hence the limits
/// are configured well below Exchange's.
///
/// Recipients are counted after TestMode redirection, i.e. what actually goes to Exchange.
/// Counters live in this process only.
/// </summary>
public sealed class MailboxSendLimiter
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);
    private static readonly TimeSpan DraftMemory = TimeSpan.FromHours(2);

    private readonly SendLimitOptions _opts;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, SendWindow> _perMailbox = new(StringComparer.OrdinalIgnoreCase);
    private readonly SendWindow _total = new();
    private readonly ConcurrentDictionary<string, (int Recipients, DateTimeOffset Expires)> _drafts = new();

    public MailboxSendLimiter(IOptions<ProxyOptions> options, ILogger<MailboxSendLimiter> logger)
        : this(options.Value.SendLimit, TimeProvider.System, logger) { }

    internal MailboxSendLimiter(SendLimitOptions opts, TimeProvider clock, ILogger logger)
    {
        _opts = opts;
        _clock = clock;
        _logger = logger;
    }

    public SendLimitOptions Options => _opts;

    /// <summary>Books one message with <paramref name="recipients"/> recipients or throws.</summary>
    public void Reserve(string mailbox, int recipients)
    {
        if (!_opts.Enabled) return;
        recipients = Math.Max(1, recipients);

        // A single message bigger than a recipient limit would be retried forever.
        if (Exceeds(recipients, _opts.RecipientsPerHour) || Exceeds(recipients, _opts.RecipientsPerDay)
            || Exceeds(recipients, _opts.TotalRecipientsPerHour))
        {
            var reason = $"message has {recipients} recipients, more than a configured limit allows";
            _logger.LogWarning("Send limit: {Mailbox} {Reason}, message rejected permanently", mailbox, reason);
            throw new SendLimitExceededException(mailbox, reason, permanent: true);
        }

        var now = _clock.GetUtcNow();
        var window = _perMailbox.GetOrAdd(mailbox, _ => new SendWindow());

        // Lock order is always mailbox, then total, so no deadlock.
        lock (window)
        lock (_total)
        {
            window.Prune(now - Day);
            _total.Prune(now - Hour);

            string? reason = null;
            if (_opts.MessagesPerMinute > 0 && window.Messages(now - Minute) + 1 > _opts.MessagesPerMinute)
                reason = $"more than {_opts.MessagesPerMinute} messages per minute";
            else if (_opts.RecipientsPerHour > 0 && window.Recipients(now - Hour) + recipients > _opts.RecipientsPerHour)
                reason = $"more than {_opts.RecipientsPerHour} recipients per hour";
            else if (_opts.RecipientsPerDay > 0 && window.Recipients(now - Day) + recipients > _opts.RecipientsPerDay)
                reason = $"more than {_opts.RecipientsPerDay} recipients per 24 h";
            else if (_opts.TotalRecipientsPerHour > 0 && _total.Recipients(now - Hour) + recipients > _opts.TotalRecipientsPerHour)
                reason = $"more than {_opts.TotalRecipientsPerHour} recipients per hour across all mailboxes";

            if (reason is not null)
            {
                _logger.LogWarning("Send limit reached for {Mailbox}: {Reason}; Dynamics will retry later", mailbox, reason);
                throw new SendLimitExceededException(mailbox, reason, permanent: false);
            }

            window.Add(now, recipients);
            _total.Add(now, recipients);
        }
    }

    /// <summary>Remembers the recipient count of a draft so SendItem can book it without a Graph call.</summary>
    public void RememberDraft(string draftId, int recipients)
    {
        var now = _clock.GetUtcNow();
        if (_drafts.Count > 1000)
            foreach (var (id, entry) in _drafts)
                if (entry.Expires < now) _drafts.TryRemove(id, out _);
        _drafts[draftId] = (recipients, now + DraftMemory);
    }

    public int? DraftRecipients(string draftId) =>
        _drafts.TryGetValue(draftId, out var e) && e.Expires >= _clock.GetUtcNow() ? e.Recipients : null;

    public void ForgetDraft(string draftId) => _drafts.TryRemove(draftId, out _);

    private static bool Exceeds(int recipients, int limit) => limit > 0 && recipients > limit;

    /// <summary>Time-ordered send log of one mailbox (or all). Not thread-safe; callers lock.</summary>
    private sealed class SendWindow
    {
        private readonly Queue<(DateTimeOffset At, int Recipients)> _entries = new();

        public void Add(DateTimeOffset at, int recipients) => _entries.Enqueue((at, recipients));

        public void Prune(DateTimeOffset olderThan)
        {
            while (_entries.Count > 0 && _entries.Peek().At <= olderThan) _entries.Dequeue();
        }

        public int Messages(DateTimeOffset since) => _entries.Count(e => e.At > since);

        public int Recipients(DateTimeOffset since) => _entries.Where(e => e.At > since).Sum(e => e.Recipients);
    }
}
