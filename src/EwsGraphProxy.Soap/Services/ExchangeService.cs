using EwsGraphProxy.Core.Abstractions;
using EwsGraphProxy.Core.Context;
using EwsGraphProxy.Core.Logging;
using EwsGraphProxy.Soap.Contracts;
using EwsGraphProxy.Soap.Generated;
using Microsoft.Extensions.Logging;

namespace EwsGraphProxy.Soap.Services;

/// <summary>
/// SoapCore-hosted EWS service. Each operation:
///   1. reads the target mailbox from EwsRequestContext (set by header inspector)
///   2. translates the EWS request to Graph calls via IMailBackend
///   3. returns a typed EWS response (svcutil-generated types in
///      EwsGraphProxy.Soap.Generated.*)
///
/// SKELETON: the per-operation Graph-to-EWS mapping (ItemId translation,
/// folder/message-property projection, restriction parsing, attachment
/// MIME round-trip) is still TODO. Responses currently come back as a single
/// Success response message with empty result sets, which is enough for
/// Dynamics to consider the call non-faulted.
/// </summary>
public sealed class ExchangeService : IExchangeService
{
    private readonly IMailBackend _backend;
    private readonly IIdTranslator _ids;
    private readonly IEwsRequestContextAccessor _ctx;
    private readonly IFolderSyncStateStore _syncStates;
    private readonly IPendingItemMailboxCache _itemMailboxCache;
    private readonly PendingDraftSummaries _drafts;
    private readonly MailLogPrivacy _privacy;
    private readonly ILogger<ExchangeService> _logger;

    public ExchangeService(
        IMailBackend backend,
        IIdTranslator ids,
        IEwsRequestContextAccessor ctx,
        IFolderSyncStateStore syncStates,
        IPendingItemMailboxCache itemMailboxCache,
        PendingDraftSummaries drafts,
        MailLogPrivacy privacy,
        ILogger<ExchangeService> logger)
    {
        _backend = backend;
        _ids = ids;
        _ctx = ctx;
        _syncStates = syncStates;
        _itemMailboxCache = itemMailboxCache;
        _drafts = drafts;
        _privacy = privacy;
        _logger = logger;
    }

    private string Mailbox => ResolveMailbox(itemId: null);

    // CreateAttachment/SendItem requests carry no sender info to fall back to (unlike
    // CreateItem's Message.From fallback); if the header is missing, the only way to
    // resolve the mailbox is to remember it from the CreateItem call that created the
    // item moments earlier (see IPendingItemMailboxCache).
    private string ResolveMailbox(string? itemId)
    {
        var smtp = _ctx.Current?.TargetMailboxSmtp;
        if (!string.IsNullOrWhiteSpace(smtp)) return smtp;

        var remembered = itemId is null ? null : _itemMailboxCache.TryResolve(itemId);
        if (!string.IsNullOrWhiteSpace(remembered))
        {
            // Debug: Dynamics never sends the header on CreateAttachment/SendItem; expected.
            _logger.LogDebug(
                "No ExchangeImpersonation header on this request; resolved mailbox {Mailbox} from item {ItemId} created moments earlier.",
                remembered, itemId);
            return remembered!;
        }

        throw new InvalidOperationException("Target mailbox not resolved from SOAP headers (missing ExchangeImpersonation).");
    }

    // Sent as the <ServerVersionInfo> SOAP header on every response. EWS Managed
    // API (used by Dynamics SSS) parses these as ints; emitting nil causes
    // System.InvalidCastException in ExchangeServerInfo.Parse and Dynamics flags
    // the mailbox as failed even when the operation succeeded. Pretend to be
    // Exchange 2013 CU23 (15.0.1497.32).
    private static readonly ServerVersionInfo _serverVersion = new()
    {
        MajorVersion = 15, MajorVersionSpecified = true,
        MinorVersion = 0,  MinorVersionSpecified = true,
        MajorBuildNumber = 1497, MajorBuildNumberSpecified = true,
        MinorBuildNumber = 32,   MinorBuildNumberSpecified = true,
        Version = "V2_53"
    };

    // Transient backend failures (Graph down/throttled) are expected during outages and are
    // retried by Dynamics: log them as warning without stack trace; everything else as error.
    private void LogBackendFailure(Exception ex, string message, params object?[] args)
    {
        if (EwsErrorMapper.IsTransient(ex))
            _logger.LogWarning(message + " (transient, Dynamics will retry): {Reason}",
                args.Append(EwsErrorMapper.Text(ex)).ToArray());
        else
            _logger.LogError(ex, message, args);
    }

    private static ArrayOfResponseMessagesType OneError<TMessage>(TMessage msg, ItemsChoiceType4 elementName,
        ResponseCodeType code, string text) where TMessage : ResponseMessageType
    {
        msg.ResponseClass = ResponseClassType.Error;
        msg.ResponseCode = code;
        msg.ResponseCodeSpecified = true;
        msg.MessageText = text;
        return new ArrayOfResponseMessagesType
        {
            Items = new ResponseMessageType[] { msg },
            ItemsElementName = new[] { elementName }
        };
    }

    private static ArrayOfResponseMessagesType OneSuccess<TMessage>(TMessage msg, ItemsChoiceType4 elementName)
        where TMessage : ResponseMessageType
    {
        msg.ResponseClass = ResponseClassType.Success;
        msg.ResponseCode = ResponseCodeType.NoError;
        msg.ResponseCodeSpecified = true;
        // XmlSerializer needs Items and ItemsElementName arrays kept in parallel.
        return new ArrayOfResponseMessagesType
        {
            Items = new ResponseMessageType[] { msg },
            ItemsElementName = new[] { elementName }
        };
    }

    public FindFolderResponse FindFolder(FindFolderRequest request)
    {
        var parents = request.FindFolder?.ParentFolderIds ?? Array.Empty<BaseFolderIdType>();
        var parentNames = string.Join(",", parents.Select(p => ResolveFolderId(new[] { p })));
        _logger.LogInformation("FindFolder for {Mailbox} parents=[{Parents}]", Mailbox, parentNames);

        // EWS returns one ResponseMessage per ParentFolderId. For each, we project
        // the resolved folder itself into RootFolder.Folders (prototype: no child
        // traversal; IMailBackend only exposes well-known lookup).
        var responses = new List<ResponseMessageType>(parents.Length);
        var elementNames = new List<ItemsChoiceType4>(parents.Length);

        foreach (var p in parents)
        {
            var name = ResolveFolderId(new[] { p });
            FindFolderResponseMessageType info;
            try
            {
                var f = _backend.GetFolderAsync(Mailbox, name, CancellationToken.None).GetAwaiter().GetResult();
                if (f is null)
                {
                    info = new FindFolderResponseMessageType
                    {
                        ResponseClass = ResponseClassType.Error,
                        ResponseCode = ResponseCodeType.ErrorFolderNotFound,
                        ResponseCodeSpecified = true,
                        MessageText = $"Folder '{name}' not found."
                    };
                }
                else
                {
                    info = new FindFolderResponseMessageType
                    {
                        ResponseClass = ResponseClassType.Success,
                        ResponseCode = ResponseCodeType.NoError,
                        ResponseCodeSpecified = true,
                        RootFolder = new FindFolderParentType
                        {
                            Folders = new BaseFolderType[] { BuildFolderType(f) },
                            TotalItemsInView = 1,
                            TotalItemsInViewSpecified = true,
                            IncludesLastItemInRange = true,
                            IncludesLastItemInRangeSpecified = true
                        }
                    };
                }
            }
            catch (Microsoft.Graph.Models.ODataErrors.ODataError odata) when (odata.ResponseStatusCode == 404)
            {
                // Debug: Dynamics asks for "tasks" on every mail; ErrorFolderNotFound is the
                // expected answer while appointments/contacts/tasks sync is set to "None".
                _logger.LogDebug("FindFolder: '{Folder}' not in mailFolders namespace (e.g. tasks/contacts/calendar live elsewhere in Graph). Returning ErrorFolderNotFound.", name);
                info = new FindFolderResponseMessageType
                {
                    ResponseClass = ResponseClassType.Error,
                    ResponseCode = ResponseCodeType.ErrorFolderNotFound,
                    ResponseCodeSpecified = true,
                    MessageText = $"Folder '{name}' not available via the mail-folder API."
                };
            }
            catch (Exception ex)
            {
                LogBackendFailure(ex, "FindFolder failed for {Folder}", name);
                info = new FindFolderResponseMessageType
                {
                    ResponseClass = ResponseClassType.Error,
                    ResponseCode = EwsErrorMapper.Code(ex),
                    ResponseCodeSpecified = true,
                    MessageText = EwsErrorMapper.Text(ex)
                };
            }
            responses.Add(info);
            elementNames.Add(ItemsChoiceType4.FindFolderResponseMessage);
        }

        return new FindFolderResponse
        {
            ServerVersionInfo = _serverVersion,
            FindFolderResponse1 = new FindFolderResponseType
            {
                ResponseMessages = new ArrayOfResponseMessagesType
                {
                    Items = responses.ToArray(),
                    ItemsElementName = elementNames.ToArray()
                }
            }
        };
    }

    private static FolderType BuildFolderType(EwsGraphProxy.Core.Models.MailFolder f) => new()
    {
        FolderId = new FolderIdType { Id = f.Id, ChangeKey = string.Empty },
        ParentFolderId = string.IsNullOrEmpty(f.ParentFolderId)
            ? null
            : new FolderIdType { Id = f.ParentFolderId!, ChangeKey = string.Empty },
        DisplayName = f.DisplayName,
        FolderClass = "IPF.Note",
        TotalCount = f.TotalCount,
        TotalCountSpecified = true,
        UnreadCount = f.UnreadCount,
        UnreadCountSpecified = true,
        ChildFolderCount = f.ChildFolderCount,
        ChildFolderCountSpecified = true
    };

    public FindItemResponse FindItem(FindItemRequest request)
    {
        var req = request.FindItem;
        var filter = new EwsGraphProxy.Core.Models.FindItemFilter
        {
            FolderId = ResolveFolderId(req.ParentFolderIds),
            MaxResults = req.Item is BasePagingType p && p.MaxEntriesReturnedSpecified ? p.MaxEntriesReturned : 50,
            ReceivedAfter = ParseReceivedAfter(req.Restriction)
        };
        _logger.LogInformation("FindItem for {Mailbox} folder={Folder} maxResults={Max} receivedAfter={After}",
            Mailbox, filter.FolderId, filter.MaxResults, filter.ReceivedAfter);

        IReadOnlyList<EwsGraphProxy.Core.Models.MailMessage> messages;
        try
        {
            messages = _backend.FindMessagesAsync(Mailbox, filter, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            LogBackendFailure(ex, "FindItem failed for {Mailbox}", Mailbox);
            return new FindItemResponse
            {
                ServerVersionInfo = _serverVersion,
                FindItemResponse1 = new FindItemResponseType
                {
                    ResponseMessages = OneError(new FindItemResponseMessageType(),
                        ItemsChoiceType4.FindItemResponseMessage, EwsErrorMapper.Code(ex), EwsErrorMapper.Text(ex))
                }
            };
        }
        _logger.LogInformation("Graph returned {Count} messages for FindItem", messages.Count);
        foreach (var m in messages.Take(5))
            _logger.LogInformation("  → {Received:O} from={From} subject={Subject}",
                m.DateTimeReceived ?? default,
                _privacy.Sender(m.From?.EmailAddress),
                _privacy.Subject(m.Subject));
        if (messages.Count > 5)
            _logger.LogInformation("  → (+{More} more)", messages.Count - 5);
        var items = messages.Select(m => (ItemType)BuildMessageType(m)).ToArray();

        var msg = new FindItemResponseMessageType
        {
            RootFolder = new FindItemParentType
            {
                Item = new ArrayOfRealItemsType { Items = items },
                TotalItemsInView = items.Length,
                TotalItemsInViewSpecified = true,
                IncludesLastItemInRange = true,
                IncludesLastItemInRangeSpecified = true
            }
        };

        return new FindItemResponse
        {
            ServerVersionInfo = _serverVersion,
            FindItemResponse1 = new FindItemResponseType
            {
                ResponseMessages = OneSuccess(msg, ItemsChoiceType4.FindItemResponseMessage)
            }
        };
    }

    private static string ResolveFolderId(BaseFolderIdType[]? parents) => parents?.FirstOrDefault() switch
    {
        DistinguishedFolderIdType d => d.Id.ToString(),  // enum is lowercase: "inbox", "drafts", ...
        FolderIdType f               => f.Id ?? "inbox",
        _                            => "inbox"
    };

    private static DateTimeOffset? ParseReceivedAfter(RestrictionType? restriction)
        => restriction?.Item is null ? null : WalkExpression(restriction.Item);

    private static DateTimeOffset? WalkExpression(SearchExpressionType expr)
    {
        switch (expr)
        {
            case IsGreaterThanType gt
                when gt.Item is PathToUnindexedFieldType p
                  && p.FieldURI == UnindexedFieldURIType.itemDateTimeReceived
                  && gt.FieldURIOrConstant?.Item is ConstantValueType c
                  && DateTimeOffset.TryParse(c.Value, out var dto):
                return dto;
            case AndType and:
                foreach (var sub in and.Items ?? Array.Empty<SearchExpressionType>())
                    if (WalkExpression(sub) is { } v) return v;
                return null;
            default:
                return null;
        }
    }

    private MessageType BuildMessageType(EwsGraphProxy.Core.Models.MailMessage m)
    {
        var ewsId = string.IsNullOrEmpty(m.Id)
            ? string.Empty
            : _ids.GraphToEwsAsync(Mailbox, m.Id!, CancellationToken.None).GetAwaiter().GetResult();

        var msg = new MessageType
        {
            ItemId = new ItemIdType { Id = ewsId, ChangeKey = string.Empty },
            Subject = m.Subject,
            IsRead = m.IsRead,
            IsReadSpecified = true,
            HasAttachments = m.HasAttachments,
            HasAttachmentsSpecified = true
        };

        if (m.DateTimeReceived is { } dr)
        {
            msg.DateTimeReceived = dr.UtcDateTime;
            msg.DateTimeReceivedSpecified = true;
        }
        if (m.From is { EmailAddress: { Length: > 0 } })
        {
            msg.From = new SingleRecipientType
            {
                Item = new EmailAddressType { Name = m.From.Name, EmailAddress = m.From.EmailAddress }
            };
        }
        return msg;
    }

    public GetItemResponse GetItem(GetItemRequest request)
    {
        var ids = request.GetItem?.ItemIds?.OfType<ItemIdType>()
            .Select(i => i.Id ?? string.Empty).ToArray() ?? Array.Empty<string>();
        _logger.LogInformation("GetItem for {Mailbox} ids={Count}", Mailbox, ids.Length);

        // EWS returns one ResponseMessage per requested ItemId (success or per-id error).
        var responses = new List<ResponseMessageType>(ids.Length);
        var elementNames = new List<ItemsChoiceType4>(ids.Length);

        foreach (var ewsId in ids)
        {
            EwsGraphProxy.Core.Models.MailMessage? m;
            try
            {
                var graphId = _ids.EwsToGraphAsync(Mailbox, ewsId, CancellationToken.None).GetAwaiter().GetResult();
                m = _backend.GetMessageAsync(Mailbox, graphId, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                LogBackendFailure(ex, "GetItem failed for {Mailbox}", Mailbox);
                responses.Add(new ItemInfoResponseMessageType
                {
                    ResponseClass = ResponseClassType.Error,
                    ResponseCode = EwsErrorMapper.Code(ex),
                    ResponseCodeSpecified = true,
                    MessageText = EwsErrorMapper.Text(ex)
                });
                elementNames.Add(ItemsChoiceType4.GetItemResponseMessage);
                continue;
            }
            if (m is not null)
                _logger.LogInformation("  → fetched subject={Subject} from={From} received={Received:O} attachments={Attachments}",
                    _privacy.Subject(m.Subject),
                    _privacy.Sender(m.From?.EmailAddress),
                    m.DateTimeReceived ?? default,
                    m.Attachments.Count);

            ItemInfoResponseMessageType info;
            if (m is null)
            {
                info = new ItemInfoResponseMessageType
                {
                    ResponseClass = ResponseClassType.Error,
                    ResponseCode = ResponseCodeType.ErrorItemNotFound,
                    ResponseCodeSpecified = true,
                    MessageText = $"Item {ewsId} not found."
                };
            }
            else
            {
                info = new ItemInfoResponseMessageType
                {
                    ResponseClass = ResponseClassType.Success,
                    ResponseCode = ResponseCodeType.NoError,
                    ResponseCodeSpecified = true,
                    Items = new ArrayOfRealItemsType { Items = new ItemType[] { BuildFullMessageType(m) } }
                };
            }
            responses.Add(info);
            elementNames.Add(ItemsChoiceType4.GetItemResponseMessage);
        }

        return new GetItemResponse
        {
            ServerVersionInfo = _serverVersion,
            GetItemResponse1 = new GetItemResponseType
            {
                ResponseMessages = new ArrayOfResponseMessagesType
                {
                    Items = responses.ToArray(),
                    ItemsElementName = elementNames.ToArray()
                }
            }
        };
    }

    private MessageType BuildFullMessageType(EwsGraphProxy.Core.Models.MailMessage m)
    {
        var msg = BuildMessageType(m);  // shallow fields + ItemId

        if (!string.IsNullOrEmpty(m.BodyHtml) || !string.IsNullOrEmpty(m.BodyText))
        {
            msg.Body = new BodyType
            {
                BodyType1 = m.BodyHtml is not null ? BodyTypeType.HTML : BodyTypeType.Text,
                Value = m.BodyHtml ?? m.BodyText ?? string.Empty
            };
        }
        if (m.ToRecipients.Count > 0)
            msg.ToRecipients = m.ToRecipients.Select(MapRecipient).ToArray();
        if (m.CcRecipients.Count > 0)
            msg.CcRecipients = m.CcRecipients.Select(MapRecipient).ToArray();
        if (m.BccRecipients.Count > 0)
            msg.BccRecipients = m.BccRecipients.Select(MapRecipient).ToArray();
        if (m.Sender is { EmailAddress: { Length: > 0 } } s)
        {
            msg.Sender = new SingleRecipientType
            {
                Item = new EmailAddressType { Name = s.Name, EmailAddress = s.EmailAddress }
            };
        }
        if (!string.IsNullOrEmpty(m.InternetMessageId))
            msg.InternetMessageId = m.InternetMessageId;
        if (!string.IsNullOrEmpty(m.ConversationId))
            msg.ConversationId = new ItemIdType { Id = m.ConversationId!, ChangeKey = string.Empty };
        if (m.DateTimeSent is { } ds)
        {
            msg.DateTimeSent = ds.UtcDateTime;
            msg.DateTimeSentSpecified = true;
        }
        if (m.InternetHeaders.Count > 0)
        {
            msg.InternetMessageHeaders = m.InternetHeaders
                .Select(kv => new InternetHeaderType { HeaderName = kv.Key, Value = kv.Value })
                .ToArray();
        }
        msg.ItemClass = m.ItemClass ?? "IPM.Note";

        if (m.Attachments.Count > 0 && !string.IsNullOrEmpty(m.Id))
        {
            // EWS AttachmentId must be self-contained, but Graph needs (msgId, attId).
            // Encode both into the EWS id so GetAttachment can split them apart later.
            msg.Attachments = m.Attachments.Select<EwsGraphProxy.Core.Models.Attachment, AttachmentType>(a =>
                new FileAttachmentType
                {
                    AttachmentId = new AttachmentIdType
                    {
                        Id = $"{m.Id}{AttachmentIdSeparator}{a.Id ?? string.Empty}",
                        RootItemId = m.Id!,
                        RootItemChangeKey = string.Empty
                    },
                    Name = a.Name,
                    ContentType = a.ContentType,
                    ContentId = a.ContentId,
                    Size = (int)a.Size,
                    SizeSpecified = true,
                    IsInline = a.IsInline,
                    IsInlineSpecified = true
                }).ToArray();
        }
        return msg;
    }

    private const char AttachmentIdSeparator = '~';

    private static EmailAddressType MapRecipient(EwsGraphProxy.Core.Models.Recipient r) =>
        new() { Name = r.Name, EmailAddress = r.EmailAddress };

    public GetAttachmentResponse GetAttachment(GetAttachmentRequest request)
    {
        var ids = request.GetAttachment?.AttachmentIds?.Select(a => a.Id ?? string.Empty).ToArray()
                  ?? Array.Empty<string>();
        _logger.LogInformation("GetAttachment for {Mailbox} ids={Count}", Mailbox, ids.Length);

        var responses = new List<ResponseMessageType>(ids.Length);
        var elementNames = new List<ItemsChoiceType4>(ids.Length);

        foreach (var ewsAttId in ids)
        {
            AttachmentInfoResponseMessageType info;
            try
            {
                var (msgId, attId) = SplitCompositeAttachmentId(ewsAttId);
                var att = _backend.GetAttachmentAsync(Mailbox, msgId, attId, CancellationToken.None)
                    .GetAwaiter().GetResult();

                if (att is null)
                {
                    info = new AttachmentInfoResponseMessageType
                    {
                        ResponseClass = ResponseClassType.Error,
                        ResponseCode = ResponseCodeType.ErrorItemNotFound,
                        ResponseCodeSpecified = true,
                        MessageText = $"Attachment {ewsAttId} not found."
                    };
                }
                else
                {
                    info = new AttachmentInfoResponseMessageType
                    {
                        ResponseClass = ResponseClassType.Success,
                        ResponseCode = ResponseCodeType.NoError,
                        ResponseCodeSpecified = true,
                        Attachments = new AttachmentType[]
                        {
                            new FileAttachmentType
                            {
                                AttachmentId = new AttachmentIdType { Id = ewsAttId, RootItemId = msgId, RootItemChangeKey = string.Empty },
                                Name = att.Name,
                                ContentType = att.ContentType,
                                ContentId = att.ContentId,
                                Size = (int)att.Size,
                                SizeSpecified = true,
                                IsInline = att.IsInline,
                                IsInlineSpecified = true,
                                Content = att.Content  // XmlSerializer base64-encodes byte[]
                            }
                        }
                    };
                }
            }
            catch (Exception ex)
            {
                LogBackendFailure(ex, "GetAttachment failed for {Mailbox} id={Id}", Mailbox, ewsAttId);
                info = new AttachmentInfoResponseMessageType
                {
                    ResponseClass = ResponseClassType.Error,
                    ResponseCode = EwsErrorMapper.Code(ex),
                    ResponseCodeSpecified = true,
                    MessageText = EwsErrorMapper.Text(ex)
                };
            }
            responses.Add(info);
            elementNames.Add(ItemsChoiceType4.GetAttachmentResponseMessage);
        }

        return new GetAttachmentResponse
        {
            ServerVersionInfo = _serverVersion,
            GetAttachmentResponse1 = new GetAttachmentResponseType
            {
                ResponseMessages = new ArrayOfResponseMessagesType
                {
                    Items = responses.ToArray(),
                    ItemsElementName = elementNames.ToArray()
                }
            }
        };
    }

    private static (string MessageId, string AttachmentId) SplitCompositeAttachmentId(string composite)
    {
        var idx = composite.LastIndexOf(AttachmentIdSeparator);
        if (idx <= 0 || idx >= composite.Length - 1)
            throw new InvalidOperationException(
                $"AttachmentId '{composite}' is not a composite '{{messageId}}{AttachmentIdSeparator}{{attachmentId}}'. " +
                "Run GetItem first; use AttachmentIds from its response.");
        return (composite.Substring(0, idx), composite.Substring(idx + 1));
    }

    public CreateItemResponse CreateItem(CreateItemRequest request)
    {
        var req = request.CreateItem;
        var disposition = req.MessageDispositionSpecified ? req.MessageDisposition : MessageDispositionType.SaveOnly;
        var items = req.Items?.Items?.OfType<MessageType>().ToArray() ?? Array.Empty<MessageType>();
        var mailboxSmtp = _ctx.Current?.TargetMailboxSmtp ?? string.Empty;

        // Dynamics' "mailbox connected" welcome mail sends without ExchangeImpersonation
        // and expects the EWS service account itself to be the sender. App-only Graph has
        // no such account, so we fall back to the Message.From / Sender from the body.
        if (string.IsNullOrWhiteSpace(mailboxSmtp) && items.Length > 0)
        {
            var first = items[0];
            mailboxSmtp = first.From?.Item?.EmailAddress
                       ?? first.Sender?.Item?.EmailAddress
                       ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(mailboxSmtp))
                _logger.LogDebug("CreateItem: no impersonation header; using Message.From={Mailbox}.", mailboxSmtp);
        }

        _logger.LogInformation("CreateItem for {Mailbox} disposition={Disposition} items={Count}",
            mailboxSmtp, disposition, items.Length);
        foreach (var ews in items)
        {
            _logger.LogInformation(
                "  → subject={Subject} from={From} to={To} cc={CcCount} bcc={BccCount} bodyType={BodyType} bodyLen={BodyLen} attachments={Attachments}",
                _privacy.Subject(ews.Subject),
                _privacy.Sender(ews.From?.Item?.EmailAddress ?? ews.Sender?.Item?.EmailAddress),
                _privacy.Recipients(FormatRecipients(ews.ToRecipients)),
                ews.CcRecipients?.Length ?? 0,
                ews.BccRecipients?.Length ?? 0,
                ews.Body?.BodyType1.ToString() ?? "<none>",
                ews.Body?.Value?.Length ?? 0,
                ews.Attachments?.Length ?? 0);
        }
        if (string.IsNullOrWhiteSpace(mailboxSmtp))
        {
            _logger.LogWarning("CreateItem rejected: no impersonation header and no From/Sender in body.");
            return new CreateItemResponse
            {
                ServerVersionInfo = _serverVersion,
                CreateItemResponse1 = new CreateItemResponseType
                {
                    ResponseMessages = OneError(new ItemInfoResponseMessageType(),
                        ItemsChoiceType4.CreateItemResponseMessage,
                        ResponseCodeType.ErrorMissingEmailAddress,
                        "CreateItem needs an ExchangeImpersonation header or a From/Sender in the Message body.")
                }
            };
        }

        var responses = new List<ResponseMessageType>(items.Length);
        var elementNames = new List<ItemsChoiceType4>(items.Length);

        foreach (var ews in items)
        {
            var domain = MapToMailMessage(ews);
            ItemInfoResponseMessageType info;
            try
            {
                switch (disposition)
                {
                    case MessageDispositionType.SendAndSaveCopy:
                        _backend.SendMailDirectAsync(mailboxSmtp, domain, saveToSentItems: true, CancellationToken.None)
                            .GetAwaiter().GetResult();
                        info = SuccessWithoutItem();
                        break;
                    case MessageDispositionType.SendOnly:
                        _backend.SendMailDirectAsync(mailboxSmtp, domain, saveToSentItems: false, CancellationToken.None)
                            .GetAwaiter().GetResult();
                        info = SuccessWithoutItem();
                        break;
                    case MessageDispositionType.SaveOnly:
                    default:
                        var created = _backend.CreateDraftAsync(mailboxSmtp, domain, CancellationToken.None)
                            .GetAwaiter().GetResult();
                        var ewsId = _ids.GraphToEwsAsync(mailboxSmtp, created.Id ?? string.Empty, CancellationToken.None)
                            .GetAwaiter().GetResult();
                        // Lets a follow-up CreateAttachment/SendItem on this item resolve the
                        // mailbox even if Dynamics sends it without an impersonation header too.
                        _itemMailboxCache.Remember(ewsId, mailboxSmtp);
                        var summary = new DraftSummary
                        {
                            Subject = ews.Subject,
                            To = FormatRecipients(ews.ToRecipients),
                            CcCount = ews.CcRecipients?.Length ?? 0,
                            BccCount = ews.BccRecipients?.Length ?? 0
                        };
                        foreach (var a in domain.Attachments)
                            summary.AddAttachment(a.Content?.LongLength ?? 0);
                        _drafts.Remember(ewsId, summary);
                        info = new ItemInfoResponseMessageType
                        {
                            ResponseClass = ResponseClassType.Success,
                            ResponseCode = ResponseCodeType.NoError,
                            ResponseCodeSpecified = true,
                            Items = new ArrayOfRealItemsType
                            {
                                Items = new ItemType[]
                                {
                                    new MessageType { ItemId = new ItemIdType { Id = ewsId, ChangeKey = string.Empty } }
                                }
                            }
                        };
                        break;
                }
            }
            catch (Exception ex)
            {
                LogBackendFailure(ex, "CreateItem failed for {Mailbox}", mailboxSmtp);
                info = new ItemInfoResponseMessageType
                {
                    ResponseClass = ResponseClassType.Error,
                    ResponseCode = EwsErrorMapper.Code(ex),
                    ResponseCodeSpecified = true,
                    MessageText = EwsErrorMapper.Text(ex)
                };
            }
            responses.Add(info);
            elementNames.Add(ItemsChoiceType4.CreateItemResponseMessage);
        }

        return new CreateItemResponse
        {
            ServerVersionInfo = _serverVersion,
            CreateItemResponse1 = new CreateItemResponseType
            {
                ResponseMessages = new ArrayOfResponseMessagesType
                {
                    Items = responses.ToArray(),
                    ItemsElementName = elementNames.ToArray()
                }
            }
        };
    }

    private static ItemInfoResponseMessageType SuccessWithoutItem() => new()
    {
        ResponseClass = ResponseClassType.Success,
        ResponseCode = ResponseCodeType.NoError,
        ResponseCodeSpecified = true,
        Items = new ArrayOfRealItemsType { Items = Array.Empty<ItemType>() }
    };

    private static EwsGraphProxy.Core.Models.MailMessage MapToMailMessage(MessageType ews)
    {
        var m = new EwsGraphProxy.Core.Models.MailMessage
        {
            Subject = ews.Subject,
            BodyHtml = ews.Body?.BodyType1 == BodyTypeType.HTML ? ews.Body.Value : null,
            BodyText = ews.Body?.BodyType1 == BodyTypeType.Text ? ews.Body.Value : null
        };
        if (ews.ToRecipients is not null)
            foreach (var r in ews.ToRecipients) AddRecipient(m.ToRecipients, r);
        if (ews.CcRecipients is not null)
            foreach (var r in ews.CcRecipients) AddRecipient(m.CcRecipients, r);
        if (ews.BccRecipients is not null)
            foreach (var r in ews.BccRecipients) AddRecipient(m.BccRecipients, r);
        if (ews.From?.Item is { } from)
            m.From = ToDomainRecipient(from);
        return m;
    }

    private static void AddRecipient(List<EwsGraphProxy.Core.Models.Recipient> target, EmailAddressType? r)
    {
        if (r is { EmailAddress: { Length: > 0 } }) target.Add(ToDomainRecipient(r));
    }

    private static EwsGraphProxy.Core.Models.Recipient ToDomainRecipient(EmailAddressType ews) =>
        new() { Name = ews.Name, EmailAddress = ews.EmailAddress ?? string.Empty };

    private static string FormatRecipients(EmailAddressType[]? recipients)
    {
        if (recipients is null || recipients.Length == 0) return "<none>";
        var addrs = recipients.Select(r => r?.EmailAddress).Where(s => !string.IsNullOrEmpty(s)).ToArray();
        if (addrs.Length <= 3) return string.Join(", ", addrs);
        return $"{string.Join(", ", addrs.Take(3))} (+{addrs.Length - 3} more)";
    }

    // Kilobytes, rounded up, so a non-empty file never shows as 0 KB.
    private static long ToKb(long bytes) => (bytes + 1023) / 1024;

    public CreateAttachmentResponse CreateAttachment(CreateAttachmentRequest request)
    {
        var req = request.CreateAttachment;
        var parentEwsId = req?.ParentItemId?.Id ?? string.Empty;
        var attachments = req?.Attachments?.OfType<FileAttachmentType>().ToArray()
                          ?? Array.Empty<FileAttachmentType>();

        string mailbox;
        try
        {
            mailbox = ResolveMailbox(parentEwsId);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning("CreateAttachment rejected for parent={Parent}: {Message}", parentEwsId, ex.Message);
            return new CreateAttachmentResponse
            {
                ServerVersionInfo = _serverVersion,
                CreateAttachmentResponse1 = new CreateAttachmentResponseType
                {
                    ResponseMessages = OneError(new AttachmentInfoResponseMessageType(),
                        ItemsChoiceType4.CreateAttachmentResponseMessage,
                        ResponseCodeType.ErrorMissingEmailAddress,
                        ex.Message)
                }
            };
        }

        _logger.LogInformation("CreateAttachment for {Mailbox} parent={Parent} count={Count}",
            mailbox, parentEwsId, attachments.Length);

        var responses = new List<ResponseMessageType>(attachments.Length);
        var elementNames = new List<ItemsChoiceType4>(attachments.Length);

        foreach (var fa in attachments)
        {
            AttachmentInfoResponseMessageType info;
            try
            {
                var parentGraphId = _ids.EwsToGraphAsync(mailbox, parentEwsId, CancellationToken.None)
                    .GetAwaiter().GetResult();
                var domainAtt = new EwsGraphProxy.Core.Models.Attachment
                {
                    Name = fa.Name ?? "attachment",
                    ContentType = fa.ContentType,
                    ContentId = fa.ContentId,
                    IsInline = fa.IsInlineSpecified && fa.IsInline,
                    Content = fa.Content
                };
                var size = fa.Content?.LongLength ?? 0;
                _logger.LogInformation("  → name={Name} type={ContentType} size={SizeKb} KB",
                    _privacy.AttachmentName(fa.Name), fa.ContentType ?? "<none>", ToKb(size));
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var newAttId = _backend.AddAttachmentAsync(mailbox, parentGraphId, domainAtt, CancellationToken.None)
                    .GetAwaiter().GetResult();
                _drafts.AddAttachment(parentEwsId, size);
                _logger.LogInformation("  → attached {SizeKb} KB in {Elapsed} ms", ToKb(size), sw.ElapsedMilliseconds);

                info = new AttachmentInfoResponseMessageType
                {
                    ResponseClass = ResponseClassType.Success,
                    ResponseCode = ResponseCodeType.NoError,
                    ResponseCodeSpecified = true,
                    Attachments = new AttachmentType[]
                    {
                        new FileAttachmentType
                        {
                            AttachmentId = new AttachmentIdType
                            {
                                Id = $"{parentGraphId}{AttachmentIdSeparator}{newAttId}",
                                RootItemId = parentGraphId,
                                RootItemChangeKey = string.Empty
                            },
                            Name = fa.Name,
                            ContentType = fa.ContentType
                        }
                    }
                };
            }
            catch (Exception ex)
            {
                LogBackendFailure(ex, "CreateAttachment failed for {Mailbox} parent={Parent}", mailbox, parentEwsId);
                info = new AttachmentInfoResponseMessageType
                {
                    ResponseClass = ResponseClassType.Error,
                    ResponseCode = EwsErrorMapper.Code(ex),
                    ResponseCodeSpecified = true,
                    MessageText = EwsErrorMapper.Text(ex)
                };
            }
            responses.Add(info);
            elementNames.Add(ItemsChoiceType4.CreateAttachmentResponseMessage);
        }

        return new CreateAttachmentResponse
        {
            ServerVersionInfo = _serverVersion,
            CreateAttachmentResponse1 = new CreateAttachmentResponseType
            {
                ResponseMessages = new ArrayOfResponseMessagesType
                {
                    Items = responses.ToArray(),
                    ItemsElementName = elementNames.ToArray()
                }
            }
        };
    }

    // One line per sent mail, with what CreateItem and CreateAttachment collected for it.
    private void LogSent(string mailbox, string ewsId)
    {
        var s = _drafts.Take(ewsId);
        if (s is null)
        {
            _logger.LogInformation("Sent mail for {Mailbox} (no details: draft created before a restart)", mailbox);
            return;
        }
        _logger.LogInformation(
            "Sent mail for {Mailbox} subject={Subject} to={To} cc={CcCount} bcc={BccCount} attachments={Attachments} attachmentSize={AttachmentKb} KB",
            mailbox,
            _privacy.Subject(s.Subject),
            _privacy.Recipients(s.To ?? "<none>"),
            s.CcCount,
            s.BccCount,
            s.Attachments,
            ToKb(s.AttachmentBytes));
    }

    public SendItemResponse SendItem(SendItemRequest request)
    {
        var ids = request.SendItem?.ItemIds?.OfType<ItemIdType>()
            .Select(i => i.Id ?? string.Empty).ToArray() ?? Array.Empty<string>();
        _logger.LogDebug("SendItem for {Count} item(s)", ids.Length);

        // EWS returns one ResponseMessage per ItemId. Note: SavedItemFolderId is
        // ignored here: Graph's /send always saves to Sent Items unless the
        // draft was created with isDraft=false. Real impl would honor this.
        // Mailbox is resolved per-item (not once up front) so a missing
        // ExchangeImpersonation header can still fall back to the item's cached
        // mailbox from CreateItem without failing the whole batch.
        var responses = new List<ResponseMessageType>(ids.Length);
        var elementNames = new List<ItemsChoiceType4>(ids.Length);

        foreach (var ewsId in ids)
        {
            ResponseMessageType info;
            try
            {
                var mailbox = ResolveMailbox(ewsId);
                var graphId = _ids.EwsToGraphAsync(mailbox, ewsId, CancellationToken.None).GetAwaiter().GetResult();
                _backend.SendDraftAsync(mailbox, graphId, CancellationToken.None).GetAwaiter().GetResult();
                LogSent(mailbox, ewsId);
                info = new ResponseMessageType
                {
                    ResponseClass = ResponseClassType.Success,
                    ResponseCode = ResponseCodeType.NoError,
                    ResponseCodeSpecified = true
                };
            }
            catch (Exception ex)
            {
                LogBackendFailure(ex, "SendItem failed for id={Id}", ewsId);
                info = new ResponseMessageType
                {
                    ResponseClass = ResponseClassType.Error,
                    ResponseCode = EwsErrorMapper.Code(ex),
                    ResponseCodeSpecified = true,
                    MessageText = EwsErrorMapper.Text(ex)
                };
            }
            responses.Add(info);
            elementNames.Add(ItemsChoiceType4.SendItemResponseMessage);
        }

        return new SendItemResponse
        {
            ServerVersionInfo = _serverVersion,
            SendItemResponse1 = new SendItemResponseType
            {
                ResponseMessages = new ArrayOfResponseMessagesType
                {
                    Items = responses.ToArray(),
                    ItemsElementName = elementNames.ToArray()
                }
            }
        };
    }

    public SyncFolderHierarchyResponse SyncFolderHierarchy(SyncFolderHierarchyRequest request)
    {
        var incomingState = request.SyncFolderHierarchy?.SyncState;
        _logger.LogInformation("SyncFolderHierarchy for {Mailbox} state={State}",
            Mailbox, string.IsNullOrEmpty(incomingState) ? "<empty>" : incomingState);

        IReadOnlyList<EwsGraphProxy.Core.Models.MailFolder> current;
        try
        {
            current = _backend.ListFoldersAsync(Mailbox, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            LogBackendFailure(ex, "SyncFolderHierarchy failed for {Mailbox}", Mailbox);
            return new SyncFolderHierarchyResponse
            {
                ServerVersionInfo = _serverVersion,
                SyncFolderHierarchyResponse1 = new SyncFolderHierarchyResponseType
                {
                    ResponseMessages = OneError(new SyncFolderHierarchyResponseMessageType(),
                        ItemsChoiceType4.SyncFolderHierarchyResponseMessage, EwsErrorMapper.Code(ex), EwsErrorMapper.Text(ex))
                }
            };
        }
        var currentIds = current.Select(f => f.Id).ToHashSet();

        IReadOnlySet<string>? previousIds = string.IsNullOrEmpty(incomingState)
            ? null
            : _syncStates.TryGet(Mailbox, incomingState);

        // changes = Create for IDs in current but not previous; Delete for IDs in previous but not current.
        // If previousIds is null (first sync or unknown token), emit Create for all current.
        var changeItems = new List<object>();
        var changeNames = new List<ItemsChoiceType1>();

        foreach (var f in current)
        {
            if (previousIds is null || !previousIds.Contains(f.Id))
            {
                changeItems.Add(new SyncFolderHierarchyCreateOrUpdateType { Item = BuildFolderType(f) });
                changeNames.Add(ItemsChoiceType1.Create);
            }
        }
        if (previousIds is not null)
        {
            foreach (var oldId in previousIds)
            {
                if (!currentIds.Contains(oldId))
                {
                    changeItems.Add(new SyncFolderHierarchyDeleteType
                    {
                        FolderId = new FolderIdType { Id = oldId, ChangeKey = string.Empty }
                    });
                    changeNames.Add(ItemsChoiceType1.Delete);
                }
            }
        }

        var newState = _syncStates.Save(Mailbox, currentIds);
        _logger.LogInformation("SyncFolderHierarchy emitted {Changes} changes, newState={State}",
            changeItems.Count, newState);

        var msg = new SyncFolderHierarchyResponseMessageType
        {
            SyncState = newState,
            IncludesLastFolderInRange = true,
            IncludesLastFolderInRangeSpecified = true,
            Changes = new SyncFolderHierarchyChangesType
            {
                Items = changeItems.ToArray(),
                ItemsElementName = changeNames.ToArray()
            }
        };

        return new SyncFolderHierarchyResponse
        {
            ServerVersionInfo = _serverVersion,
            SyncFolderHierarchyResponse1 = new SyncFolderHierarchyResponseType
            {
                ResponseMessages = OneSuccess(msg, ItemsChoiceType4.SyncFolderHierarchyResponseMessage)
            }
        };
    }

    public CreateFolderResponse CreateFolder(CreateFolderRequest request)
    {
        var req = request.CreateFolder;
        var parentId = ResolveFolderId(req?.ParentFolderId?.Item is { } p ? new[] { p } : null);
        var folders = req?.Folders ?? Array.Empty<BaseFolderType>();
        _logger.LogInformation("CreateFolder for {Mailbox} parent={Parent} folders={Count}",
            Mailbox, parentId, folders.Length);
        foreach (var f in folders)
            _logger.LogInformation("  → name={Name} class={Class}", f.DisplayName ?? "<no name>", f.FolderClass ?? "<no class>");

        var responses = new List<ResponseMessageType>(folders.Length);
        var elementNames = new List<ItemsChoiceType4>(folders.Length);

        foreach (var f in folders)
        {
            FolderInfoResponseMessageType info;
            try
            {
                var name = f.DisplayName ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name))
                    throw new InvalidOperationException("Folder DisplayName missing.");
                var created = _backend.CreateFolderAsync(Mailbox, parentId, name, CancellationToken.None)
                    .GetAwaiter().GetResult();
                info = new FolderInfoResponseMessageType
                {
                    ResponseClass = ResponseClassType.Success,
                    ResponseCode = ResponseCodeType.NoError,
                    ResponseCodeSpecified = true,
                    Folders = new BaseFolderType[] { BuildFolderType(created) }
                };
            }
            catch (Exception ex)
            {
                LogBackendFailure(ex, "CreateFolder failed for {Mailbox} parent={Parent}", Mailbox, parentId);
                info = new FolderInfoResponseMessageType
                {
                    ResponseClass = ResponseClassType.Error,
                    ResponseCode = EwsErrorMapper.Code(ex),
                    ResponseCodeSpecified = true,
                    MessageText = EwsErrorMapper.Text(ex)
                };
            }
            responses.Add(info);
            elementNames.Add(ItemsChoiceType4.CreateFolderResponseMessage);
        }

        return new CreateFolderResponse
        {
            ServerVersionInfo = _serverVersion,
            CreateFolderResponse1 = new CreateFolderResponseType
            {
                ResponseMessages = new ArrayOfResponseMessagesType
                {
                    Items = responses.ToArray(),
                    ItemsElementName = elementNames.ToArray()
                }
            }
        };
    }

    public GetUserConfigurationResponse GetUserConfiguration(GetUserConfigurationRequest request)
    {
        var name = request.GetUserConfiguration?.UserConfigurationName?.Name ?? "<unnamed>";
        _logger.LogInformation("GetUserConfiguration for {Mailbox} name={Name} (stub success, empty config)",
            _ctx.Current?.TargetMailboxSmtp ?? "<no-mailbox>", name);

        // Stub: Dynamics queries named blobs (e.g. "OWA.UserOptions") that Exchange stores
        // per-user. Graph has no equivalent endpoint, so we return Success+empty. Dynamics
        // treats an empty config as "no settings stored", which is safe defaulting.
        var msg = new GetUserConfigurationResponseMessageType
        {
            ResponseClass = ResponseClassType.Success,
            ResponseCode = ResponseCodeType.NoError,
            ResponseCodeSpecified = true,
            UserConfiguration = new UserConfigurationType
            {
                UserConfigurationName = request.GetUserConfiguration?.UserConfigurationName ?? new UserConfigurationNameType()
            }
        };

        return new GetUserConfigurationResponse
        {
            ServerVersionInfo = _serverVersion,
            GetUserConfigurationResponse1 = new GetUserConfigurationResponseType
            {
                ResponseMessages = OneSuccess(msg, ItemsChoiceType4.GetUserConfigurationResponseMessage)
            }
        };
    }
}
