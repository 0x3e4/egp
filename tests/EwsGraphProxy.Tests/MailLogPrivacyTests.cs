using EwsGraphProxy.Core.Configuration;
using EwsGraphProxy.Core.Logging;
using FluentAssertions;
using Xunit;

namespace EwsGraphProxy.Tests;

public class MailLogPrivacyTests
{
    [Fact]
    public void Defaults_log_everything()
    {
        var p = new MailLogPrivacy(new LogPrivacyOptions());
        p.Subject("Angebot").Should().Be("Angebot");
        p.Sender("a@contoso.com").Should().Be("a@contoso.com");
        p.Recipients("kunde@example.com").Should().Be("kunde@example.com");
        p.Subject(null).Should().Be("<no subject>");
        p.AttachmentName("angebot.pdf").Should().Be("angebot.pdf");
    }

    [Fact]
    public void Recipients_only_redacts_subject_and_sender()
    {
        var p = new MailLogPrivacy(new LogPrivacyOptions { LogSubject = false, LogSender = false });
        p.Subject("Angebot").Should().Be(MailLogPrivacy.Redacted);
        p.AttachmentName("angebot.pdf").Should().Be(MailLogPrivacy.Redacted);
        p.Sender("a@contoso.com").Should().Be(MailLogPrivacy.Redacted);
        p.Recipients("kunde@example.com").Should().Be("kunde@example.com");
    }
}
