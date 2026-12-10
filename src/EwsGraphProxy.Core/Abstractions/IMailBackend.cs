using EwsGraphProxy.Core.Models;

namespace EwsGraphProxy.Core.Abstractions;

/// <summary>
/// Backend abstraction. Implemented by GraphMailBackend (Microsoft Graph)
/// in production. The SOAP layer talks ONLY through this interface so an
/// alternative backend (e.g. on-prem Exchange Server EWS pass-through during
/// migration) could be plugged in without touching the SOAP serializers.
/// </summary>
public interface IMailBackend
{
    /// <summary>Resolve a well-known folder name to a folder record.</summary>
    Task<MailFolder?> GetFolderAsync(
        string mailboxSmtp,
        string wellKnownName,
        CancellationToken ct);

    /// <summary>List all mail folders in the mailbox (for SyncFolderHierarchy).</summary>
    Task<IReadOnlyList<MailFolder>> ListFoldersAsync(
        string mailboxSmtp,
        CancellationToken ct);

    /// <summary>CreateFolder - create a new mail folder under the given parent.</summary>
    Task<MailFolder> CreateFolderAsync(
        string mailboxSmtp,
        string parentFolderId,
        string displayName,
        CancellationToken ct);

    /// <summary>FindItem equivalent: list message IDs newer than ReceivedAfter.</summary>
    Task<IReadOnlyList<MailMessage>> FindMessagesAsync(
        string mailboxSmtp,
        FindItemFilter filter,
        CancellationToken ct);

    /// <summary>GetItem with all properties Dynamics SSS requests.</summary>
    Task<MailMessage?> GetMessageAsync(
        string mailboxSmtp,
        string messageId,
        CancellationToken ct);

    /// <summary>GetAttachment - download a single attachment with content bytes.</summary>
    Task<Attachment?> GetAttachmentAsync(
        string mailboxSmtp,
        string messageId,
        string attachmentId,
        CancellationToken ct);

    /// <summary>CreateItem(SaveOnly) for a draft message in Drafts folder.</summary>
    Task<MailMessage> CreateDraftAsync(
        string mailboxSmtp,
        MailMessage message,
        CancellationToken ct);

    /// <summary>SendItem on a previously created draft.</summary>
    Task SendDraftAsync(
        string mailboxSmtp,
        string draftMessageId,
        CancellationToken ct);

    /// <summary>CreateItem(SendAndSaveCopy) fast-path - one round-trip for messages without attachments.</summary>
    Task SendMailDirectAsync(
        string mailboxSmtp,
        MailMessage message,
        bool saveToSentItems,
        CancellationToken ct);

    /// <summary>CreateAttachment - attach a file to an existing message. Returns the created attachment's id.</summary>
    Task<string> AddAttachmentAsync(
        string mailboxSmtp,
        string messageId,
        Attachment attachment,
        CancellationToken ct);

    /// <summary>UpdateItem - currently only IsRead supported (Dynamics rarely sets others).</summary>
    Task UpdateMessageAsync(
        string mailboxSmtp,
        string messageId,
        bool? isRead,
        CancellationToken ct);

    /// <summary>DeleteItem - move to deleted items (Dynamics SoftDelete) or hard delete.</summary>
    Task DeleteMessageAsync(
        string mailboxSmtp,
        string messageId,
        bool hardDelete,
        CancellationToken ct);
}

/// <summary>Translates between EWS-format and Graph-format item IDs (REST/ImmutableId).</summary>
public interface IIdTranslator
{
    Task<string> EwsToGraphAsync(string mailboxSmtp, string ewsId, CancellationToken ct);
    Task<string> GraphToEwsAsync(string mailboxSmtp, string graphId, CancellationToken ct);
}
