namespace EwsGraphProxy.Core.Models;

/// <summary>
/// Provider-neutral mail message abstraction.
/// Used as the boundary type between SOAP layer and Graph layer.
/// </summary>
public sealed class MailMessage
{
    public string? Id { get; set; }
    public string? ParentFolderId { get; set; }
    public string? Subject { get; set; }
    public string? BodyHtml { get; set; }
    public string? BodyText { get; set; }
    public string? ItemClass { get; set; } = "IPM.Note";
    public bool IsRead { get; set; }
    public bool HasAttachments { get; set; }
    public DateTimeOffset? DateTimeReceived { get; set; }
    public DateTimeOffset? DateTimeSent { get; set; }
    public string? InternetMessageId { get; set; }
    public string? ConversationId { get; set; }
    public string? InReplyTo { get; set; }

    public Recipient? From { get; set; }
    public Recipient? Sender { get; set; }
    public List<Recipient> ToRecipients { get; set; } = new();
    public List<Recipient> CcRecipients { get; set; } = new();
    public List<Recipient> BccRecipients { get; set; } = new();

    public List<Attachment> Attachments { get; set; } = new();
    public Dictionary<string, string> InternetHeaders { get; set; } = new();
}

public sealed class Recipient
{
    public string? Name { get; set; }
    public string EmailAddress { get; set; } = "";
}

public sealed class Attachment
{
    public string? Id { get; set; }
    public string Name { get; set; } = "";
    public string? ContentType { get; set; }
    public long Size { get; set; }
    public bool IsInline { get; set; }
    public string? ContentId { get; set; }
    public byte[]? Content { get; set; }
}

/// <summary>EWS-style folder identifier resolved against Graph well-known names.</summary>
public sealed class MailFolder
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? ParentFolderId { get; set; }
    public int TotalCount { get; set; }
    public int UnreadCount { get; set; }
    public int ChildFolderCount { get; set; }
}

/// <summary>Filter expression for FindItem with DateTimeReceived restriction.</summary>
public sealed class FindItemFilter
{
    public DateTimeOffset? ReceivedAfter { get; set; }
    public int MaxResults { get; set; } = 50;
    public string? FolderId { get; set; }
}
