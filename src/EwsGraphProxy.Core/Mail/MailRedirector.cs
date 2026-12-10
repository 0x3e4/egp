using EwsGraphProxy.Core.Configuration;
using EwsGraphProxy.Core.Models;

namespace EwsGraphProxy.Core.Mail;

/// <summary>
/// Applies <see cref="TestModeOptions"/> mail redirection to an outbound message.
/// Framework-agnostic (operates on the provider-neutral <see cref="MailMessage"/>)
/// so it runs identically regardless of backend.
/// </summary>
public static class MailRedirector
{
    /// <summary>
    /// If TestMode is enabled, returns a copy of <paramref name="message"/> with all
    /// recipients replaced by <see cref="TestModeOptions.RedirectMailbox"/> and the
    /// original recipient list preserved in the subject prefix. Otherwise returns
    /// <paramref name="message"/> unchanged.
    /// </summary>
    public static MailMessage Apply(MailMessage message, TestModeOptions testMode)
    {
        if (!testMode.Enabled) return message;

        if (string.IsNullOrWhiteSpace(testMode.RedirectMailbox))
            throw new InvalidOperationException(
                "Proxy:TestMode:Enabled is true but Proxy:TestMode:RedirectMailbox is not configured. " +
                "Set a redirect mailbox or disable TestMode.");

        return new MailMessage
        {
            Id = message.Id,
            ParentFolderId = message.ParentFolderId,
            Subject = $"[TEST → {DescribeRecipients(message)}] {message.Subject}",
            BodyHtml = message.BodyHtml,
            BodyText = message.BodyText,
            ItemClass = message.ItemClass,
            IsRead = message.IsRead,
            HasAttachments = message.HasAttachments,
            DateTimeReceived = message.DateTimeReceived,
            DateTimeSent = message.DateTimeSent,
            InternetMessageId = message.InternetMessageId,
            ConversationId = message.ConversationId,
            InReplyTo = message.InReplyTo,
            From = message.From,
            Sender = message.Sender,
            ToRecipients = new List<Recipient> { new() { EmailAddress = testMode.RedirectMailbox! } },
            CcRecipients = new List<Recipient>(),
            BccRecipients = new List<Recipient>(),
            Attachments = message.Attachments,
            InternetHeaders = message.InternetHeaders,
        };
    }

    private static string DescribeRecipients(MailMessage m)
    {
        var parts = m.ToRecipients.Select(r => r.EmailAddress)
            .Concat(m.CcRecipients.Select(r => $"cc:{r.EmailAddress}"))
            .Concat(m.BccRecipients.Select(r => $"bcc:{r.EmailAddress}"))
            .ToArray();
        return parts.Length == 0 ? "<no recipients>" : string.Join(", ", parts);
    }
}
