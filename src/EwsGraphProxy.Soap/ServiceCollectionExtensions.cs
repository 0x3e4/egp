using EwsGraphProxy.Core.Context;
using EwsGraphProxy.Soap.Contracts;
using EwsGraphProxy.Soap.Middleware;
using EwsGraphProxy.Soap.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using SoapCore;
using SoapCore.Extensibility;

namespace EwsGraphProxy.Soap;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddEwsSoapEndpoint(this IServiceCollection services)
    {
        services.AddSingleton<IEwsRequestContextAccessor, EwsRequestContextAccessor>();
        // Default sync-state store. Host overrides this with EF Core if Proxy:Persistence:ConnectionString is set.
        services.AddSingleton<EwsGraphProxy.Core.Context.IFolderSyncStateStore,
                              EwsGraphProxy.Core.Context.InMemoryFolderSyncStateStore>();
        // AddMemoryCache() is idempotent, safe even though AddGraphBackend() also calls it.
        services.AddMemoryCache();
        services.AddSingleton<EwsGraphProxy.Core.Context.IPendingItemMailboxCache,
                              EwsGraphProxy.Core.Context.PendingItemMailboxCache>();
        services.AddSingleton<EwsGraphProxy.Core.Context.PendingDraftSummaries>();
        services.AddSingleton<EwsGraphProxy.Core.Logging.MailLogPrivacy>();
        services.AddSingleton<IMessageInspector2, EwsHeaderInspector>();
        services.AddSingleton<IExchangeService, ExchangeService>();
        services.AddSoapCore();
        return services;
    }

    public static IApplicationBuilder UseEwsSoapEndpoint(this IApplicationBuilder app)
    {
        // The Microsoft EWS Managed API (which Dynamics SSS uses to parse responses)
        // requires an XML declaration <?xml ... ?> at the very start of the body;
        // SoapCore 1.2.0 omits it and has no config switch. Prepend it via middleware.
        app.UseMiddleware<Middleware.PrependXmlDeclarationMiddleware>();

        // EWS path is canonically /EWS/Exchange.asmx
        app.UseSoapEndpoint<IExchangeService>(
            "/EWS/Exchange.asmx",
            new SoapEncoderOptions(),
            SoapSerializer.XmlSerializer);

        return app;
    }
}
