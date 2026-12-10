using System.Net;
using EwsGraphProxy.Core.Configuration;
using EwsGraphProxy.Graph;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EwsGraphProxy.Tests;

public class MailboxThrottlingTests
{
    [Theory]
    [InlineData("https://graph.microsoft.com/v1.0/users/CRM@contoso.com/messages", "crm@contoso.com")]
    [InlineData("https://graph.microsoft.com/v1.0/users/crm%40contoso.com/mailFolders/inbox", "crm@contoso.com")]
    [InlineData("https://graph.microsoft.com/v1.0/users('crm@contoso.com')", null)]
    [InlineData("https://graph.microsoft.com/v1.0/organization", null)]
    [InlineData("https://graph.microsoft.com/v1.0/users", null)]
    public void ExtractMailbox_reads_the_users_segment(string url, string? expected)
    {
        GraphMailboxRoute.ExtractMailbox(new Uri(url)).Should().Be(expected);
    }

    [Fact]
    public async Task Calls_beyond_the_window_limit_fail_fast_per_mailbox()
    {
        using var client = CreateClient(new RateLimitOptions { RequestsPerWindow = 2, WindowSeconds = 600 });

        await client.GetAsync("https://graph.microsoft.com/v1.0/users/a@contoso.com/messages");
        await client.GetAsync("https://graph.microsoft.com/v1.0/users/a@contoso.com/messages");
        var third = () => client.GetAsync("https://graph.microsoft.com/v1.0/users/A@contoso.com/messages");

        await third.Should().ThrowAsync<MailboxThrottledException>()
            .Where(e => e.Mailbox == "a@contoso.com");

        // Other mailboxes have their own budget.
        var other = await client.GetAsync("https://graph.microsoft.com/v1.0/users/b@contoso.com/messages");
        other.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Disabled_limiter_passes_everything_through()
    {
        using var client = CreateClient(new RateLimitOptions { Enabled = false, RequestsPerWindow = 1 });

        for (var i = 0; i < 5; i++)
        {
            var r = await client.GetAsync("https://graph.microsoft.com/v1.0/users/a@contoso.com/messages");
            r.StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task Concurrent_calls_beyond_the_limit_wait_instead_of_failing()
    {
        var inner = new CountingHandler(delay: TimeSpan.FromMilliseconds(100));
        using var client = CreateClient(new RateLimitOptions { MaxConcurrentPerMailbox = 2 }, inner);

        var calls = Enumerable.Range(0, 6)
            .Select(_ => client.GetAsync("https://graph.microsoft.com/v1.0/users/a@contoso.com/messages"));
        var responses = await Task.WhenAll(calls);

        responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.OK);
        inner.MaxObservedConcurrency.Should().BeLessThanOrEqualTo(2);
    }

    private static HttpClient CreateClient(RateLimitOptions opts, HttpMessageHandler? inner = null) =>
        new(new MailboxThrottlingHandler(opts, NullLogger.Instance) { InnerHandler = inner ?? new CountingHandler() });

    private sealed class CountingHandler : HttpMessageHandler
    {
        private readonly TimeSpan _delay;
        private int _current;
        public int MaxObservedConcurrency;

        public CountingHandler(TimeSpan delay = default) => _delay = delay;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var now = Interlocked.Increment(ref _current);
            InterlockedMax(ref MaxObservedConcurrency, now);
            try
            {
                if (_delay > TimeSpan.Zero) await Task.Delay(_delay, ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            finally { Interlocked.Decrement(ref _current); }
        }

        private static void InterlockedMax(ref int target, int value)
        {
            int seen;
            while ((seen = Volatile.Read(ref target)) < value
                   && Interlocked.CompareExchange(ref target, value, seen) != seen) { }
        }
    }
}
