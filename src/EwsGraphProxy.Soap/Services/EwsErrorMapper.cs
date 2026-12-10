using EwsGraphProxy.Graph;
using EwsGraphProxy.Soap.Generated;
using Microsoft.Graph.Models.ODataErrors;

namespace EwsGraphProxy.Soap.Services;

/// <summary>
/// Translates backend exceptions into the EWS response code a real Exchange server would
/// return, so Dynamics Server-Side Sync reacts the same way it does against Exchange:
///
/// - Temporary problems (Graph/Exchange Online down or slow, throttling incl. our own
///   per-mailbox limit, token endpoint unreachable) → <c>ErrorServerBusy</c>. The EWS Managed
///   API turns that into a ServerBusyException; Dynamics backs off and retries, outgoing mail
///   stays "Pending Send" instead of failing.
/// - Permanent per-mailbox problems (403: mailbox outside the RBAC scope) → <c>ErrorAccessDenied</c>.
/// - Everything else stays <c>ErrorInternalServerError</c>.
/// </summary>
public static class EwsErrorMapper
{
    public static ResponseCodeType Code(Exception ex) => Classify(ex).Code;

    public static string Text(Exception ex) => Classify(ex).Text;

    /// <summary>True if Dynamics should simply retry later (log as warning, not error).</summary>
    public static bool IsTransient(Exception ex) => Code(ex) == ResponseCodeType.ErrorServerBusy;

    private static (ResponseCodeType Code, string Text) Classify(Exception ex)
    {
        ex = Unwrap(ex);
        switch (ex)
        {
            case MailboxThrottledException t:
                return Busy($"EGP per-mailbox limit reached for {t.Mailbox}");

            // Own send limit: retry later, unless the message alone is too big for a limit.
            case SendLimitExceededException { Permanent: true } s:
                return (ResponseCodeType.ErrorExceededMaxRecipientLimit, s.Message);
            case SendLimitExceededException s:
                return Busy(s.Message);

            case ODataError od:
                return FromGraph(od);

            // Token acquisition (Azure.Identity) failing usually means login.microsoftonline.com
            // is unreachable or the certificate/app is broken. Either way it affects every
            // mailbox and is fixed centrally; reporting "busy" keeps Dynamics retrying instead
            // of putting all mailboxes into a failed state. The health check and monitoring alert on it.
            case Azure.Identity.AuthenticationFailedException: // incl. CredentialUnavailableException
                return Busy("Graph token could not be acquired: " + Describe(ex));

            case HttpRequestException:
            case TimeoutException:
            case TaskCanceledException:
            case IOException:
                return Busy("Exchange Online not reachable: " + Describe(ex));

            default:
                return (ResponseCodeType.ErrorInternalServerError, ex.Message);
        }
    }

    private static (ResponseCodeType, string) FromGraph(ODataError od)
    {
        var status = od.ResponseStatusCode;
        var code = od.Error?.Code ?? "";
        var text = $"Graph {status} {code}: {od.Error?.Message}".Trim();

        if (code.Equals("ErrorQuotaExceeded", StringComparison.OrdinalIgnoreCase))
            return (ResponseCodeType.ErrorQuotaExceeded, text);           // mailbox storage full
        if (code.Equals("ErrorSendAsDenied", StringComparison.OrdinalIgnoreCase))
            return (ResponseCodeType.ErrorSendAsDenied, text);
        if (status == 429 || status >= 500 || IsThrottlingCode(code))
            return Busy(text);                                              // incl. 30 msg/min send limit
        if (status is 401 or 403)
            return (ResponseCodeType.ErrorAccessDenied, text);
        if (status == 404)
            return (ResponseCodeType.ErrorItemNotFound, text);
        if (status == 413)
            return (ResponseCodeType.ErrorMessageSizeExceeded, text);
        return (ResponseCodeType.ErrorInternalServerError, text);
    }

    private static bool IsThrottlingCode(string code) =>
        code.Contains("Throttl", StringComparison.OrdinalIgnoreCase)
        || code.Contains("Concurrency", StringComparison.OrdinalIgnoreCase)
        || code.Contains("SubmissionQuota", StringComparison.OrdinalIgnoreCase)
        || code.Contains("MessageLimit", StringComparison.OrdinalIgnoreCase)
        || code.Contains("RateLimit", StringComparison.OrdinalIgnoreCase);

    private static (ResponseCodeType, string) Busy(string reason) =>
        (ResponseCodeType.ErrorServerBusy, "Backend temporarily unavailable, retry later. " + reason);

    private static Exception Unwrap(Exception ex)
    {
        while (ex is AggregateException { InnerExceptions.Count: 1 } agg)
            ex = agg.InnerException!;
        return ex;
    }

    // Azure.Identity/HttpClient put the actual cause (AADSTS..., socket error) on later lines or
    // in the inner exception; keep it, on one line and bounded.
    private static string Describe(Exception ex)
    {
        var text = ex.InnerException is { } inner && !ex.Message.Contains(inner.Message)
            ? ex.Message + " " + inner.Message
            : ex.Message;
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
        return text.Length > 300 ? text[..300] : text;
    }
}
