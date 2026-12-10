using EwsGraphProxy.Core.Context;
using Microsoft.Extensions.Logging;
using SoapCore.Extensibility;
using SoapCore.ServiceModel;
using System.ServiceModel.Channels;
using System.Xml;

namespace EwsGraphProxy.Soap.Middleware;

/// <summary>
/// Reads the EWS-specific SOAP headers (ExchangeImpersonation, RequestServerVersion)
/// and populates the per-request EwsRequestContext.
///
/// Dynamics CE 9.x sends:
///   <t:ExchangeImpersonation>
///     <t:ConnectingSID>
///       <t:PrimarySmtpAddress>user@contoso.com</t:PrimarySmtpAddress>
///     </t:ConnectingSID>
///   </t:ExchangeImpersonation>
///   <t:RequestServerVersion Version="Exchange2013" />
/// </summary>
public sealed class EwsHeaderInspector : IMessageInspector2
{
    private readonly IEwsRequestContextAccessor _accessor;
    private readonly ILogger<EwsHeaderInspector> _logger;

    public EwsHeaderInspector(IEwsRequestContextAccessor accessor, ILogger<EwsHeaderInspector> logger)
    {
        _accessor = accessor;
        _logger = logger;
    }

    public object AfterReceiveRequest(ref Message message, ServiceDescription serviceDescription)
    {
        var ctx = new EwsRequestContext();
        ctx.SoapAction = message.Headers.Action;

        for (int i = 0; i < message.Headers.Count; i++)
        {
            var h = message.Headers[i];
            if (h.Namespace != EwsNamespaces.Types) continue;

            using var reader = message.Headers.GetReaderAtHeader(i);
            switch (h.Name)
            {
                case "ExchangeImpersonation":
                    ctx.TargetMailboxSmtp = ExtractPrimarySmtp(reader) ?? "";
                    break;
                case "RequestServerVersion":
                    ctx.RequestServerVersion = reader.GetAttribute("Version") ?? "Exchange2013";
                    break;
            }
        }

        if (string.IsNullOrEmpty(ctx.TargetMailboxSmtp))
        {
            // Debug: Dynamics sends CreateItem/CreateAttachment/SendItem without the header on
            // every mail; ExchangeService falls back to Message.From or the item cache, and logs
            // a warning or error itself when that fails too.
            _logger.LogDebug(
                "Request {CorrelationId} action {Action} has no ExchangeImpersonation header.",
                ctx.CorrelationId, ctx.SoapAction);
        }
        else
        {
            _logger.LogInformation(
                "Request {CorrelationId} action {Action} mailbox {Mailbox} version {Version}",
                ctx.CorrelationId, ctx.SoapAction, ctx.TargetMailboxSmtp, ctx.RequestServerVersion);
        }

        _accessor.Current = ctx;
        return ctx;
    }

    public void BeforeSendReply(ref Message reply, ServiceDescription serviceDescription, object correlationState)
    {
        // Add ServerVersionInfo header in real implementation.
        if (correlationState is EwsRequestContext ctx)
        {
            _logger.LogDebug("Reply ready for {CorrelationId}", ctx.CorrelationId);
        }
        _accessor.Current = null;
    }

    private static string? ExtractPrimarySmtp(XmlReader reader)
    {
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element &&
                reader.LocalName == "PrimarySmtpAddress" &&
                reader.NamespaceURI == EwsNamespaces.Types)
            {
                return reader.ReadElementContentAsString();
            }
        }
        return null;
    }
}
