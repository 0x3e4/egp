using EwsGraphProxy.Core.Abstractions;

namespace EwsGraphProxy.Graph;

/// <summary>
/// PROTOTYPE: passthrough. EWS-format ItemIds and Graph REST IDs are treated
/// as the same opaque token. Dynamics SSS round-trips the ItemId without
/// parsing it, so this works for proxy-internal correlation.
///
/// Graph's translateExchangeIds endpoint is the production-grade conversion,
/// but in App-only auth it has been observed to return "Access is denied" in
/// some tenants even with Mail.ReadWrite granted (the same token's
/// /messages reads succeed). To re-enable real translation when permissions
/// allow, restore the previous implementation: inject GraphClientFactory +
/// IMemoryCache + IOptions&lt;ProxyOptions&gt;, build a
/// TranslateExchangeIdsPostRequestBody (SourceIdType=RestId, TargetIdType=EwsId
/// on the outbound path; reverse on the inbound), POST to
/// graph.Users[mailboxSmtp].TranslateExchangeIds, cache both directions for
/// IdTranslationCacheMinutes.
/// </summary>
public sealed class GraphIdTranslator : IIdTranslator
{
    public Task<string> EwsToGraphAsync(string mailboxSmtp, string ewsId, CancellationToken ct)
        => Task.FromResult(ewsId);

    public Task<string> GraphToEwsAsync(string mailboxSmtp, string graphId, CancellationToken ct)
        => Task.FromResult(graphId);
}
