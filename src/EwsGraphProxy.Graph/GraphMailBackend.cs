using EwsGraphProxy.Core.Abstractions;
using EwsGraphProxy.Core.Configuration;
using EwsGraphProxy.Core.Logging;
using EwsGraphProxy.Core.Mail;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Retry;

// Type aliases keep the file readable when both namespaces define
// "Attachment", "Recipient" and "Message".
using DomainMessage = EwsGraphProxy.Core.Models.MailMessage;
using DomainRecipient = EwsGraphProxy.Core.Models.Recipient;
using DomainAttachment = EwsGraphProxy.Core.Models.Attachment;
using DomainFolder = EwsGraphProxy.Core.Models.MailFolder;
using DomainFilter = EwsGraphProxy.Core.Models.FindItemFilter;

using GraphMessage = Microsoft.Graph.Models.Message;
using GraphRecipient = Microsoft.Graph.Models.Recipient;
using GraphFileAttachment = Microsoft.Graph.Models.FileAttachment;
using GraphEmailAddress = Microsoft.Graph.Models.EmailAddress;
using GraphItemBody = Microsoft.Graph.Models.ItemBody;
using GraphBodyType = Microsoft.Graph.Models.BodyType;

namespace EwsGraphProxy.Graph;

/// <summary>
/// Microsoft Graph implementation of IMailBackend.
/// Maps the EWS-shaped operations Dynamics SSS uses to Graph REST calls.
/// </summary>
public sealed class GraphMailBackend : IMailBackend
{
    private readonly GraphClientFactory _factory;
    private readonly MailboxSendLimiter _sendLimiter;
    private readonly BehaviorOptions _behavior;
    private readonly TestModeOptions _testMode;
    private readonly MailLogPrivacy _privacy;
    private readonly ILogger<GraphMailBackend> _logger;
    private readonly AsyncRetryPolicy _retry;

    private static readonly string[] _messageSelect =
    {
        "id","subject","bodyPreview","body","sender","from","toRecipients",
        "ccRecipients","bccRecipients","receivedDateTime","sentDateTime",
        "isRead","hasAttachments","internetMessageId","conversationId",
        "internetMessageHeaders","categories","parentFolderId"
    };

    public GraphMailBackend(
        GraphClientFactory factory,
        MailboxSendLimiter sendLimiter,
        IOptions<ProxyOptions> options,
        ILogger<GraphMailBackend> logger)
    {
        _factory = factory;
        _sendLimiter = sendLimiter;
        _behavior = options.Value.Behavior;
        _testMode = options.Value.TestMode;
        _privacy = new MailLogPrivacy(options.Value.LogPrivacy);
        _logger = logger;

        _retry = Policy
            .Handle<Microsoft.Graph.Models.ODataErrors.ODataError>(IsTransient)
            .Or<HttpRequestException>()
            .WaitAndRetryAsync(
                retryCount: 4,
                sleepDurationProvider: (attempt, _, _) => TimeSpan.FromSeconds(Math.Pow(2, attempt)),
                onRetryAsync: (ex, ts, attempt, _) =>
                {
                    logger.LogWarning(ex, "Graph call retry {Attempt} after {Delay}ms", attempt, ts.TotalMilliseconds);
                    return Task.CompletedTask;
                });
    }

    private static bool IsTransient(Microsoft.Graph.Models.ODataErrors.ODataError err)
    {
        var code = err.ResponseStatusCode;
        return code == 429 || code == 503 || code == 504;
    }

    // Wraps a Graph SDK call with Debug-level tracing. Pre-format the route into
    // 'description' so the user can grep for "Graph →" / "Graph ←" pairs.
    private async Task<T> GraphCall<T>(string description, Func<Task<T?>> call) where T : class
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _logger.LogDebug("Graph → {Description}", description);
        try
        {
            var result = await _retry.ExecuteAsync(async () => await call());
            _logger.LogDebug("Graph ← {Description} OK in {Elapsed}ms", description, sw.ElapsedMilliseconds);
            return result!;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Graph ← {Description} failed after {Elapsed}ms", description, sw.ElapsedMilliseconds);
            throw;
        }
    }

    private async Task GraphCall(string description, Func<Task> call)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _logger.LogDebug("Graph → {Description}", description);
        try
        {
            await _retry.ExecuteAsync(async () => { await call(); return 0; });
            _logger.LogDebug("Graph ← {Description} OK in {Elapsed}ms", description, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Graph ← {Description} failed after {Elapsed}ms", description, sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task<DomainFolder?> GetFolderAsync(string mailboxSmtp, string wellKnownName, CancellationToken ct)
    {
        var name = NormalizeWellKnown(wellKnownName);
        var graph = _factory.Client;

        var folder = await _retry.ExecuteAsync(async () =>
            await graph.Users[mailboxSmtp].MailFolders[name].GetAsync(cancellationToken: ct));

        if (folder is null) return null;
        return new DomainFolder
        {
            Id = folder.Id ?? "",
            DisplayName = folder.DisplayName ?? "",
            ParentFolderId = folder.ParentFolderId,
            TotalCount = folder.TotalItemCount ?? 0,
            UnreadCount = folder.UnreadItemCount ?? 0,
            ChildFolderCount = folder.ChildFolderCount ?? 0,
        };
    }

    public async Task<DomainFolder> CreateFolderAsync(
        string mailboxSmtp, string parentFolderId, string displayName, CancellationToken ct)
    {
        var graph = _factory.Client;
        var folder = new Microsoft.Graph.Models.MailFolder { DisplayName = displayName };
        var created = await _retry.ExecuteAsync(async () =>
            await graph.Users[mailboxSmtp].MailFolders[parentFolderId].ChildFolders.PostAsync(folder, cancellationToken: ct));
        if (created is null)
            throw new InvalidOperationException("Graph returned null when creating folder.");
        return new DomainFolder
        {
            Id = created.Id ?? string.Empty,
            DisplayName = created.DisplayName ?? displayName,
            ParentFolderId = created.ParentFolderId,
            TotalCount = created.TotalItemCount ?? 0,
            UnreadCount = created.UnreadItemCount ?? 0,
            ChildFolderCount = created.ChildFolderCount ?? 0,
        };
    }

    public async Task<IReadOnlyList<DomainFolder>> ListFoldersAsync(string mailboxSmtp, CancellationToken ct)
    {
        var graph = _factory.Client;
        var page = await _retry.ExecuteAsync(async () =>
            await graph.Users[mailboxSmtp].MailFolders.GetAsync(req =>
            {
                req.QueryParameters.Top = 200;
                req.QueryParameters.Select = new[] { "id", "displayName", "parentFolderId", "totalItemCount", "unreadItemCount", "childFolderCount" };
            }, ct));

        var list = new List<DomainFolder>();
        if (page?.Value is null) return list;
        foreach (var f in page.Value)
        {
            list.Add(new DomainFolder
            {
                Id = f.Id ?? string.Empty,
                DisplayName = f.DisplayName ?? string.Empty,
                ParentFolderId = f.ParentFolderId,
                TotalCount = f.TotalItemCount ?? 0,
                UnreadCount = f.UnreadItemCount ?? 0,
                ChildFolderCount = f.ChildFolderCount ?? 0,
            });
        }
        return list;
    }

    private static string NormalizeWellKnown(string name) => name.ToLowerInvariant() switch
    {
        "inbox" => "inbox",
        "drafts" => "drafts",
        "sentitems" => "sentitems",
        "deleteditems" => "deleteditems",
        "msgfolderroot" or "root" => "msgfolderroot",
        _ => name
    };

    public async Task<IReadOnlyList<DomainMessage>> FindMessagesAsync(
        string mailboxSmtp, DomainFilter filter, CancellationToken ct)
    {
        var graph = _factory.Client;
        var folder = filter.FolderId ?? "inbox";

        var page = await _retry.ExecuteAsync(async () =>
            await graph.Users[mailboxSmtp].MailFolders[folder].Messages.GetAsync(req =>
            {
                req.QueryParameters.Top = filter.MaxResults;
                req.QueryParameters.Select = new[] { "id", "subject", "receivedDateTime", "isRead", "hasAttachments" };
                req.QueryParameters.Orderby = new[] { "receivedDateTime asc" };
                if (filter.ReceivedAfter.HasValue)
                {
                    var ts = filter.ReceivedAfter.Value.UtcDateTime
                        .ToString("yyyy-MM-ddTHH:mm:ssZ");
                    req.QueryParameters.Filter = $"receivedDateTime gt {ts}";
                }
            }, ct));

        var list = new List<DomainMessage>();
        if (page?.Value is null) return list;

        foreach (var m in page.Value)
            list.Add(MapShallow(m));
        return list;
    }

    public async Task<DomainMessage?> GetMessageAsync(string mailboxSmtp, string messageId, CancellationToken ct)
    {
        var graph = _factory.Client;
        var msg = await _retry.ExecuteAsync(async () =>
            await graph.Users[mailboxSmtp].Messages[messageId].GetAsync(req =>
            {
                req.QueryParameters.Select = _messageSelect;
                req.QueryParameters.Expand = new[] { "attachments($select=id,name,contentType,size,isInline)" };
            }, ct));
        return msg is null ? null : MapFull(msg);
    }

    public async Task<DomainAttachment?> GetAttachmentAsync(
        string mailboxSmtp, string messageId, string attachmentId, CancellationToken ct)
    {
        var graph = _factory.Client;
        var att = await _retry.ExecuteAsync(async () =>
            await graph.Users[mailboxSmtp].Messages[messageId].Attachments[attachmentId].GetAsync(cancellationToken: ct));

        if (att is GraphFileAttachment fa)
        {
            return new DomainAttachment
            {
                Id = fa.Id,
                Name = fa.Name ?? "attachment",
                ContentType = fa.ContentType,
                Size = fa.Size ?? 0,
                IsInline = fa.IsInline ?? false,
                ContentId = fa.ContentId,
                Content = fa.ContentBytes
            };
        }
        return null;
    }

    // Applied to every path that hands recipients to Graph (CreateDraft, SendMailDirect).
    // SendDraftAsync (SendItem) needs no separate call: the draft it sends was already
    // redirected at creation time.
    private DomainMessage ApplyTestModeIfNeeded(DomainMessage message)
    {
        if (!_testMode.Enabled) return message;
        var redirected = MailRedirector.Apply(message, _testMode);
        _logger.LogWarning(
            "TestMode active: redirecting mail (original subject={OriginalSubject}) to {RedirectMailbox}",
            _privacy.Subject(message.Subject), _testMode.RedirectMailbox);
        return redirected;
    }

    public async Task<DomainMessage> CreateDraftAsync(string mailboxSmtp, DomainMessage message, CancellationToken ct)
    {
        message = ApplyTestModeIfNeeded(message);
        var graph = _factory.Client;
        var draft = ToGraphMessage(message);

        var created = await _retry.ExecuteAsync(async () =>
            await graph.Users[mailboxSmtp].Messages.PostAsync(draft, cancellationToken: ct));

        if (created is null)
            throw new InvalidOperationException("Graph returned null when creating draft.");
        _sendLimiter.RememberDraft(created.Id!, RecipientCount(message));

        foreach (var a in message.Attachments)
            await PostAttachmentAsync(mailboxSmtp, created.Id!, a, ct);

        return MapFull(created);
    }

    public async Task SendDraftAsync(string mailboxSmtp, string draftMessageId, CancellationToken ct)
    {
        // Recipient count was remembered at CreateDraft (already TestMode-redirected); after a
        // restart fall back to reading the draft.
        var recipients = _sendLimiter.DraftRecipients(draftMessageId);
        if (recipients is null && _sendLimiter.Options.Enabled)
        {
            var draft = await GetMessageAsync(mailboxSmtp, draftMessageId, ct);
            recipients = draft is null ? 1 : RecipientCount(draft);
        }
        _sendLimiter.Reserve(mailboxSmtp, recipients ?? 1);

        var graph = _factory.Client;
        await _retry.ExecuteAsync(async () =>
            await graph.Users[mailboxSmtp].Messages[draftMessageId].Send.PostAsync(cancellationToken: ct));
        _sendLimiter.ForgetDraft(draftMessageId);
    }

    private static int RecipientCount(DomainMessage m) =>
        m.ToRecipients.Count + m.CcRecipients.Count + m.BccRecipients.Count;

    public async Task SendMailDirectAsync(
        string mailboxSmtp, DomainMessage message, bool saveToSentItems, CancellationToken ct)
    {
        message = ApplyTestModeIfNeeded(message);
        _sendLimiter.Reserve(mailboxSmtp, RecipientCount(message));
        var graph = _factory.Client;
        var body = new Microsoft.Graph.Users.Item.SendMail.SendMailPostRequestBody
        {
            Message = ToGraphMessage(message),
            SaveToSentItems = saveToSentItems
        };
        await GraphCall($"POST /users/{mailboxSmtp}/sendMail saveToSentItems={saveToSentItems}", () =>
            graph.Users[mailboxSmtp].SendMail.PostAsync(body, cancellationToken: ct));
    }

    public Task<string> AddAttachmentAsync(
        string mailboxSmtp, string messageId, DomainAttachment attachment, CancellationToken ct)
        => PostAttachmentAsync(mailboxSmtp, messageId, attachment, ct);

    /// <summary>
    /// Files from this size on go through an upload session. A single POST /attachments
    /// is limited to a 4 MB request, and base64 inflates the file by a third, so Graph
    /// documents "under 3 MB" for it. 3,000,000 bytes stays below 4 MiB once encoded.
    /// </summary>
    internal const int UploadSessionThresholdBytes = 3_000_000;

    // Outlook upload sessions accept at most 4 MB per PUT; a multiple of 320 KiB is safe.
    private const int UploadSliceBytes = 10 * 320 * 1024;

    private async Task<string> PostAttachmentAsync(
        string mailboxSmtp, string messageId, DomainAttachment attachment, CancellationToken ct)
    {
        var size = attachment.Content?.LongLength ?? 0;
        if (size >= UploadSessionThresholdBytes)
            return await UploadLargeAttachmentAsync(mailboxSmtp, messageId, attachment, ct);

        var graph = _factory.Client;
        var fa = new GraphFileAttachment
        {
            OdataType = "#microsoft.graph.fileAttachment",
            Name = attachment.Name,
            ContentType = attachment.ContentType ?? "application/octet-stream",
            ContentBytes = attachment.Content,
            IsInline = attachment.IsInline,
            ContentId = attachment.ContentId
        };
        var created = await _retry.ExecuteAsync(async () =>
            await graph.Users[mailboxSmtp].Messages[messageId].Attachments.PostAsync(fa, cancellationToken: ct));
        return created?.Id ?? throw new InvalidOperationException("Graph returned null on attachment create.");
    }

    // Upload session for attachments of 3 MB and more (Graph allows up to 150 MB).
    private async Task<string> UploadLargeAttachmentAsync(
        string mailboxSmtp, string messageId, DomainAttachment attachment, CancellationToken ct)
    {
        var content = attachment.Content!;
        var graph = _factory.Client;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _logger.LogInformation("Attachment of {Size} bytes for {Mailbox}: uploading via upload session",
            content.LongLength, mailboxSmtp);

        var body = new Microsoft.Graph.Users.Item.Messages.Item.Attachments.CreateUploadSession.CreateUploadSessionPostRequestBody
        {
            AttachmentItem = new Microsoft.Graph.Models.AttachmentItem
            {
                AttachmentType = Microsoft.Graph.Models.AttachmentType.File,
                Name = attachment.Name,
                Size = content.LongLength,
                ContentType = attachment.ContentType ?? "application/octet-stream",
                IsInline = attachment.IsInline,
                ContentId = attachment.ContentId
            }
        };
        // Remember the existing attachments so the new one can be found afterwards (see below).
        var before = (await ListAttachmentsAsync(mailboxSmtp, messageId, ct)).Select(x => x.Id).ToHashSet();

        var session = await GraphCall($"POST /users/{mailboxSmtp}/messages/{{id}}/attachments/createUploadSession size={content.LongLength}", () =>
            graph.Users[mailboxSmtp].Messages[messageId].Attachments.CreateUploadSession.PostAsync(body, cancellationToken: ct));
        if (session?.UploadUrl is null)
            throw new InvalidOperationException("Graph returned no upload session for the attachment.");

        // No request adapter on purpose: the task then uses its own client without auth.
        // Upload URLs must not carry a bearer token, and our Graph client (allowedHosts: null)
        // would attach one to any host. The task retries and resumes failed slices itself.
        using var stream = new MemoryStream(content, writable: false);
        // The Graph v5 UploadSession model does not implement IUploadSession, and Graph.Core's
        // own implementation is internal. The IParsable overload converts it the same way.
#pragma warning disable CS0618
        var upload = new Microsoft.Graph.LargeFileUploadTask<GraphFileAttachment>(session, stream, UploadSliceBytes);
#pragma warning restore CS0618
        var result = await upload.UploadAsync(cancellationToken: ct);
        if (!result.UploadSucceeded)
            throw new InvalidOperationException($"Attachment upload session did not complete ({content.LongLength} bytes).");
        _logger.LogInformation("Attachment of {Size} bytes for {Mailbox}: upload session completed in {Elapsed} ms",
            content.LongLength, mailboxSmtp, sw.ElapsedMilliseconds);

        // The upload answers with the attachment in the Location header, but as a regular
        // Exchange id, which changes when SendItem moves the draft to Sent Items. Read the id
        // through Graph instead, so it is an ImmutableId like every other id EGP hands out.
        var added = (await ListAttachmentsAsync(mailboxSmtp, messageId, ct))
            .Where(x => !before.Contains(x.Id)).ToList();
        var id = added.Count == 1
            ? added[0].Id
            : added.LastOrDefault(x => string.Equals(x.Name, attachment.Name, StringComparison.Ordinal)).Id;
        if (id is not null) return id;

        _logger.LogWarning("Uploaded attachment not found in the attachment list for {Mailbox}; using the Location header id",
            mailboxSmtp);
        return AttachmentIdFromLocation(result.Location)
            ?? throw new InvalidOperationException("Attachment uploaded, but Graph returned no attachment id.");
    }

    private async Task<List<(string? Id, string? Name)>> ListAttachmentsAsync(
        string mailboxSmtp, string messageId, CancellationToken ct)
    {
        var graph = _factory.Client;
        var page = await _retry.ExecuteAsync(async () =>
            await graph.Users[mailboxSmtp].Messages[messageId].Attachments.GetAsync(req =>
                req.QueryParameters.Select = new[] { "id", "name" }, ct));
        return page?.Value?.Select(x => (x.Id, x.Name)).ToList() ?? new List<(string?, string?)>();
    }

    /// <summary>
    /// Extracts the attachment id from an upload session's Location header, e.g.
    /// https://outlook.office.com/api/v2.0/Users('…')/Messages('…')/Attachments('AAMk…=').
    /// </summary>
    internal static string? AttachmentIdFromLocation(Uri? location)
    {
        if (location is null) return null;
        var text = Uri.UnescapeDataString(location.OriginalString);
        var match = System.Text.RegularExpressions.Regex.Match(
            text, @"/Attachments\('([^']+)'\)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    public async Task UpdateMessageAsync(string mailboxSmtp, string messageId, bool? isRead, CancellationToken ct)
    {
        if (!isRead.HasValue) return;
        var graph = _factory.Client;
        var patch = new GraphMessage { IsRead = isRead };
        await _retry.ExecuteAsync(async () =>
            await graph.Users[mailboxSmtp].Messages[messageId].PatchAsync(patch, cancellationToken: ct));
    }

    public async Task DeleteMessageAsync(string mailboxSmtp, string messageId, bool hardDelete, CancellationToken ct)
    {
        // Note: Graph's DELETE moves to Deleted Items by default.
        // For permanent delete, the /permanentDelete action exists in beta.
        var graph = _factory.Client;
        await _retry.ExecuteAsync(async () =>
            await graph.Users[mailboxSmtp].Messages[messageId].DeleteAsync(cancellationToken: ct));
    }

    // ---------- mapping helpers ----------

    private static DomainMessage MapShallow(GraphMessage m) => new()
    {
        Id = m.Id,
        Subject = m.Subject,
        DateTimeReceived = m.ReceivedDateTime,
        IsRead = m.IsRead ?? false,
        HasAttachments = m.HasAttachments ?? false,
    };

    private static DomainMessage MapFull(GraphMessage m)
    {
        var msg = MapShallow(m);
        msg.ParentFolderId = m.ParentFolderId;
        msg.BodyHtml = m.Body?.ContentType == GraphBodyType.Html ? m.Body?.Content : null;
        msg.BodyText = m.Body?.ContentType == GraphBodyType.Text ? m.Body?.Content : null;
        msg.DateTimeSent = m.SentDateTime;
        msg.InternetMessageId = m.InternetMessageId;
        msg.ConversationId = m.ConversationId;
        msg.From = MapRecipient(m.From);
        msg.Sender = MapRecipient(m.Sender);
        msg.ToRecipients = MapRecipientList(m.ToRecipients);
        msg.CcRecipients = MapRecipientList(m.CcRecipients);
        msg.BccRecipients = MapRecipientList(m.BccRecipients);

        if (m.InternetMessageHeaders != null)
        {
            foreach (var h in m.InternetMessageHeaders)
            {
                if (h.Name is not null && h.Value is not null)
                    msg.InternetHeaders[h.Name] = h.Value;
            }
        }

        if (m.Attachments != null)
        {
            foreach (var a in m.Attachments)
            {
                msg.Attachments.Add(new DomainAttachment
                {
                    Id = a.Id,
                    Name = a.Name ?? "",
                    ContentType = a.ContentType,
                    Size = a.Size ?? 0,
                    IsInline = a.IsInline ?? false,
                    ContentId = (a as GraphFileAttachment)?.ContentId
                });
            }
        }
        return msg;
    }

    private static List<DomainRecipient> MapRecipientList(List<GraphRecipient>? list)
    {
        var result = new List<DomainRecipient>();
        if (list is null) return result;
        foreach (var r in list)
        {
            var mapped = MapRecipient(r);
            if (mapped is not null) result.Add(mapped);
        }
        return result;
    }

    private static DomainRecipient? MapRecipient(GraphRecipient? r)
    {
        if (r?.EmailAddress is null) return null;
        return new DomainRecipient
        {
            Name = r.EmailAddress.Name,
            EmailAddress = r.EmailAddress.Address ?? ""
        };
    }

    private static GraphMessage ToGraphMessage(DomainMessage m)
    {
        var graphMsg = new GraphMessage
        {
            Subject = m.Subject,
            Body = new GraphItemBody
            {
                ContentType = m.BodyHtml != null ? GraphBodyType.Html : GraphBodyType.Text,
                Content = m.BodyHtml ?? m.BodyText ?? ""
            },
            ToRecipients = m.ToRecipients.Select(ToGraphRecipient).ToList(),
            CcRecipients = m.CcRecipients.Select(ToGraphRecipient).ToList(),
            BccRecipients = m.BccRecipients.Select(ToGraphRecipient).ToList(),
        };
        if (m.From is not null)
            graphMsg.From = ToGraphRecipient(m.From);
        return graphMsg;
    }

    private static GraphRecipient ToGraphRecipient(DomainRecipient r) => new()
    {
        EmailAddress = new GraphEmailAddress
        {
            Address = r.EmailAddress,
            Name = r.Name
        }
    };
}
