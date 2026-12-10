using EwsGraphProxy.Core.Configuration;
using EwsGraphProxy.Core.Mail;
using EwsGraphProxy.Core.Models;
using FluentAssertions;
using Xunit;

namespace EwsGraphProxy.Tests;

public class MailRedirectorTests
{
    private static MailMessage SampleMessage() => new()
    {
        Subject = "Angebot Nr. 4711",
        BodyHtml = "<p>Hallo</p>",
        ToRecipients = { new Recipient { EmailAddress = "customer@example.com" } },
        CcRecipients = { new Recipient { EmailAddress = "sales@contoso.com" } },
        BccRecipients = { new Recipient { EmailAddress = "archive@contoso.com" } },
        Attachments = { new Attachment { Name = "angebot.pdf" } },
    };

    [Fact]
    public void Apply_should_pass_message_through_unchanged_when_disabled()
    {
        var message = SampleMessage();
        var testMode = new TestModeOptions { Enabled = false };

        var result = MailRedirector.Apply(message, testMode);

        result.Should().BeSameAs(message);
        result.ToRecipients.Should().ContainSingle(r => r.EmailAddress == "customer@example.com");
    }

    [Fact]
    public void Apply_should_redirect_all_recipients_and_annotate_subject_when_enabled()
    {
        var message = SampleMessage();
        var testMode = new TestModeOptions { Enabled = true, RedirectMailbox = "test@contoso.com" };

        var result = MailRedirector.Apply(message, testMode);

        result.Should().NotBeSameAs(message);
        result.ToRecipients.Should().ContainSingle().Which.EmailAddress.Should().Be("test@contoso.com");
        result.CcRecipients.Should().BeEmpty();
        result.BccRecipients.Should().BeEmpty();
        result.Subject.Should().Contain("customer@example.com")
            .And.Contain("cc:sales@contoso.com")
            .And.Contain("bcc:archive@contoso.com")
            .And.EndWith("Angebot Nr. 4711");
    }

    [Fact]
    public void Apply_should_preserve_body_and_attachments_when_enabled()
    {
        var message = SampleMessage();
        var testMode = new TestModeOptions { Enabled = true, RedirectMailbox = "test@contoso.com" };

        var result = MailRedirector.Apply(message, testMode);

        result.BodyHtml.Should().Be(message.BodyHtml);
        result.Attachments.Should().BeSameAs(message.Attachments);
    }

    [Fact]
    public void Apply_should_throw_when_enabled_without_redirect_mailbox()
    {
        var message = SampleMessage();
        var testMode = new TestModeOptions { Enabled = true, RedirectMailbox = null };

        var act = () => MailRedirector.Apply(message, testMode);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*RedirectMailbox*");
    }
}
