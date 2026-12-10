using System.Threading.RateLimiting;
using EwsGraphProxy.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace EwsGraphProxy.Graph;

/// <summary>
/// Thrown when the proxy's own per-mailbox limit is exhausted. Deliberately not an
/// HttpRequestException, so the Polly retry in <see cref="GraphMailBackend"/> does not hammer
/// the limiter again; the EWS operation fails and Dynamics retries on its next sync cycle.
/// </summary>
public sealed class MailboxThrottledException : Exception
{
    public MailboxThrottledException(string mailbox, string reason)
        : base($"Graph calls for mailbox {mailbox} throttled by EGP: {reason}") => Mailbox = mailbox;

    public string Mailbox { get; }
}

/// <summary>
/// Innermost Graph HTTP handler: limits concurrent calls (queued) and calls per sliding window
/// (fail fast) per mailbox, derived from the /users/{mailbox}/ route segment. Sits after the
/// SDK's RetryHandler, so every real HTTP attempt, retries included, counts against the limit
/// just like it does on Graph's side.
/// </summary>
internal sealed class MailboxThrottlingHandler : DelegatingHandler
{
    private const int ConcurrencyQueueLimit = 500;

    private readonly RateLimitOptions _opts;
    private readonly ILogger _logger;
    private readonly PartitionedRateLimiter<string> _concurrency;
    private readonly PartitionedRateLimiter<string> _window;

    public MailboxThrottlingHandler(RateLimitOptions opts, ILogger logger)
    {
        _opts = opts;
        _logger = logger;

        _concurrency = PartitionedRateLimiter.Create<string, string>(
            mailbox => RateLimitPartition.GetConcurrencyLimiter(mailbox, _ => new ConcurrencyLimiterOptions
            {
                PermitLimit = Math.Max(1, opts.MaxConcurrentPerMailbox),
                QueueLimit = ConcurrencyQueueLimit,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            }),
            StringComparer.OrdinalIgnoreCase);

        _window = PartitionedRateLimiter.Create<string, string>(
            mailbox => RateLimitPartition.GetSlidingWindowLimiter(mailbox, _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = Math.Max(1, opts.RequestsPerWindow),
                Window = TimeSpan.FromSeconds(Math.Max(1, opts.WindowSeconds)),
                SegmentsPerWindow = 10,
                QueueLimit = 0,
                AutoReplenishment = true,
            }),
            StringComparer.OrdinalIgnoreCase);
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var mailbox = GraphMailboxRoute.ExtractMailbox(request.RequestUri);
        if (!_opts.Enabled || mailbox is null)
            return await base.SendAsync(request, cancellationToken);

        using var slot = await _concurrency.AcquireAsync(mailbox, 1, cancellationToken);
        if (!slot.IsAcquired)
        {
            _logger.LogWarning("Graph throttle: concurrency queue full for {Mailbox}", mailbox);
            throw new MailboxThrottledException(mailbox, "concurrency queue full");
        }

        using var permit = _window.AttemptAcquire(mailbox);
        if (!permit.IsAcquired)
        {
            _logger.LogWarning(
                "Graph throttle: {Mailbox} exceeded {Limit} calls per {Window}s, call rejected",
                mailbox, _opts.RequestsPerWindow, _opts.WindowSeconds);
            throw new MailboxThrottledException(mailbox,
                $"more than {_opts.RequestsPerWindow} calls in {_opts.WindowSeconds}s");
        }

        return await base.SendAsync(request, cancellationToken);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _concurrency.Dispose();
            _window.Dispose();
        }
        base.Dispose(disposing);
    }
}

public static class GraphMailboxRoute
{
    /// <summary>
    /// Returns the lower-cased mailbox from a Graph URL like
    /// https://graph.microsoft.com/v1.0/users/{mailbox}/messages, or null for other routes.
    /// </summary>
    public static string? ExtractMailbox(Uri? uri)
    {
        if (uri is null) return null;
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (segments[i].Equals("users", StringComparison.OrdinalIgnoreCase))
            {
                var id = Uri.UnescapeDataString(segments[i + 1]).Trim('\'');
                return id.Length == 0 ? null : id.ToLowerInvariant();
            }
        }
        return null;
    }
}
