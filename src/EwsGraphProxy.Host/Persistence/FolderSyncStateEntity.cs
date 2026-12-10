using System.ComponentModel.DataAnnotations;

namespace EwsGraphProxy.Host.Persistence;

/// <summary>
/// Row persisting one issued EWS SyncState token for one mailbox, together
/// with the folder-id snapshot that was current when the token was minted.
/// </summary>
public sealed class FolderSyncStateEntity
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(320)]   // RFC 5321 max for SMTP addr
    public string MailboxSmtp { get; set; } = "";

    [Required, MaxLength(64)]
    public string Token { get; set; } = "";   // GUID hex, opaque to Dynamics

    /// <summary>JSON array of Graph folder IDs known at issue time.</summary>
    [Required]
    public string FolderIdsJson { get; set; } = "[]";

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
