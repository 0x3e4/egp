using EwsGraphProxy.Core.Configuration;
using EwsGraphProxy.Graph;
using EwsGraphProxy.Soap.Generated;
using EwsGraphProxy.Soap.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EwsGraphProxy.Tests;

public class MailboxSendLimiterTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public void Advance(TimeSpan by) => Now += by;
    }

    private static (MailboxSendLimiter Limiter, Clock Clock) Create(SendLimitOptions opts)
    {
        var clock = new Clock();
        return (new MailboxSendLimiter(opts, clock, NullLogger.Instance), clock);
    }

    private static SendLimitOptions Off() => new()
    {
        MessagesPerMinute = 0, RecipientsPerHour = 0, RecipientsPerDay = 0, TotalRecipientsPerHour = 0,
    };

    [Fact]
    public void Messages_per_minute_block_then_free_up_after_a_minute()
    {
        var o = Off(); o.MessagesPerMinute = 2;
        var (l, clock) = Create(o);

        l.Reserve("a@contoso.com", 1);
        l.Reserve("a@contoso.com", 1);
        var third = () => l.Reserve("a@contoso.com", 1);
        third.Should().Throw<SendLimitExceededException>().Which.Permanent.Should().BeFalse();

        l.Reserve("b@contoso.com", 1); // other mailbox unaffected

        clock.Advance(TimeSpan.FromSeconds(61));
        third.Should().NotThrow();
    }

    [Fact]
    public void Recipients_per_hour_count_all_recipients()
    {
        var o = Off(); o.RecipientsPerHour = 10;
        var (l, clock) = Create(o);

        l.Reserve("a@contoso.com", 6);
        var over = () => l.Reserve("a@contoso.com", 5);
        over.Should().Throw<SendLimitExceededException>();
        l.Reserve("a@contoso.com", 4); // exactly 10

        clock.Advance(TimeSpan.FromMinutes(61));
        over.Should().NotThrow();
    }

    [Fact]
    public void Recipients_per_day_is_a_rolling_24h_window()
    {
        var o = Off(); o.RecipientsPerDay = 3;
        var (l, clock) = Create(o);

        l.Reserve("a@contoso.com", 3);
        clock.Advance(TimeSpan.FromHours(23));
        ((Action)(() => l.Reserve("a@contoso.com", 1))).Should().Throw<SendLimitExceededException>();
        clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        ((Action)(() => l.Reserve("a@contoso.com", 1))).Should().NotThrow();
    }

    [Fact]
    public void Total_per_hour_spans_all_mailboxes()
    {
        var o = Off(); o.TotalRecipientsPerHour = 3;
        var (l, _) = Create(o);

        l.Reserve("a@contoso.com", 1);
        l.Reserve("b@contoso.com", 1);
        l.Reserve("c@contoso.com", 1);
        ((Action)(() => l.Reserve("d@contoso.com", 1))).Should().Throw<SendLimitExceededException>();
    }

    [Fact]
    public void Rejected_send_is_not_counted()
    {
        var o = Off(); o.RecipientsPerHour = 5;
        var (l, _) = Create(o);

        l.Reserve("a@contoso.com", 4);
        ((Action)(() => l.Reserve("a@contoso.com", 2))).Should().Throw<SendLimitExceededException>();
        ((Action)(() => l.Reserve("a@contoso.com", 1))).Should().NotThrow(); // 4 + 1, the rejected 2 did not count
    }

    [Fact]
    public void Message_larger_than_a_limit_is_rejected_permanently()
    {
        var o = Off(); o.RecipientsPerHour = 50;
        var (l, _) = Create(o);

        var act = () => l.Reserve("a@contoso.com", 51);
        var ex = act.Should().Throw<SendLimitExceededException>().Which;
        ex.Permanent.Should().BeTrue();
        EwsErrorMapper.Code(ex).Should().Be(ResponseCodeType.ErrorExceededMaxRecipientLimit);
    }

    [Fact]
    public void Temporary_limit_maps_to_ServerBusy()
    {
        var ex = new SendLimitExceededException("a@contoso.com", "x", permanent: false);
        EwsErrorMapper.Code(ex).Should().Be(ResponseCodeType.ErrorServerBusy);
    }

    [Fact]
    public void Disabled_limiter_allows_everything()
    {
        var (l, _) = Create(new SendLimitOptions { Enabled = false, MessagesPerMinute = 1, RecipientsPerHour = 1 });
        for (var i = 0; i < 10; i++) l.Reserve("a@contoso.com", 100);
    }

    [Fact]
    public void Draft_recipient_count_is_remembered_until_forgotten_or_expired()
    {
        var (l, clock) = Create(new SendLimitOptions());
        l.RememberDraft("d1", 7);
        l.DraftRecipients("d1").Should().Be(7);
        l.ForgetDraft("d1");
        l.DraftRecipients("d1").Should().BeNull();

        l.RememberDraft("d2", 3);
        clock.Advance(TimeSpan.FromHours(3));
        l.DraftRecipients("d2").Should().BeNull();
    }
}
