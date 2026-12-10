using EwsGraphProxy.Core.Configuration;
using Microsoft.Extensions.Options;

namespace EwsGraphProxy.Core.Logging;

/// <summary>
/// Applies <see cref="LogPrivacyOptions"/> to mail metadata before it is handed to a logger.
/// Use it for every log argument that carries a subject, sender or recipient of a mail.
/// </summary>
public sealed class MailLogPrivacy
{
    public const string Redacted = "<redacted>";

    private readonly LogPrivacyOptions _opts;

    public MailLogPrivacy(IOptions<ProxyOptions> options) : this(options.Value.LogPrivacy) { }

    public MailLogPrivacy(LogPrivacyOptions options) => _opts = options;

    public string Subject(string? subject) =>
        _opts.LogSubject ? subject ?? "<no subject>" : Redacted;

    /// <summary>Attachment file names follow the subject switch: they tend to say as much.</summary>
    public string AttachmentName(string? name) =>
        _opts.LogSubject ? name ?? "<no name>" : Redacted;

    public string Sender(string? address) =>
        _opts.LogSender ? address ?? "<no sender>" : Redacted;

    /// <param name="formatted">Recipient list already formatted for the log line.</param>
    public string Recipients(string formatted) =>
        _opts.LogRecipients ? formatted : Redacted;
}
