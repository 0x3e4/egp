namespace EwsGraphProxy.Graph;

/// <summary>
/// HTTP middleware that appends Prefer: IdType="ImmutableId" to every outbound
/// Graph request, so message/event IDs returned by Graph are in
/// restImmutableEntryId format (stable across folder moves) instead of restId
/// (which changes on move). Graph also accepts ImmutableId-format IDs in
/// follow-up requests as long as the same Prefer header is set, which our
/// middleware guarantees.
/// </summary>
internal sealed class PreferImmutableIdHandler : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Append, not replace: Prefer is multi-value; other SDK paths may set
        // outlook.body-content-type, outlook.timezone, etc.
        request.Headers.TryAddWithoutValidation("Prefer", "IdType=\"ImmutableId\"");
        return base.SendAsync(request, cancellationToken);
    }
}
