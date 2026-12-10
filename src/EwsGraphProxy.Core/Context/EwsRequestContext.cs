namespace EwsGraphProxy.Core.Context;

/// <summary>
/// Per-request context populated by the SOAP middleware.
/// Carries the resolved target mailbox (from ExchangeImpersonation header)
/// and a correlation id for end-to-end tracing.
/// </summary>
public sealed class EwsRequestContext
{
    public string TargetMailboxSmtp { get; set; } = "";
    public string CorrelationId { get; set; } = Guid.NewGuid().ToString("N");
    public string RequestServerVersion { get; set; } = "Exchange2013";
    public string? IncomingClientAppId { get; set; }
    public string? SoapAction { get; set; }
}

public interface IEwsRequestContextAccessor
{
    EwsRequestContext? Current { get; set; }
}

public sealed class EwsRequestContextAccessor : IEwsRequestContextAccessor
{
    private static readonly AsyncLocal<EwsRequestContext?> _current = new();

    public EwsRequestContext? Current
    {
        get => _current.Value;
        set => _current.Value = value;
    }
}
