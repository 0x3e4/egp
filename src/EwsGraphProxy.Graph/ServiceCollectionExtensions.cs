using EwsGraphProxy.Core.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace EwsGraphProxy.Graph;

public static class ServiceCollectionExtensions
{
    /// <summary>Register Graph backend implementations.</summary>
    public static IServiceCollection AddGraphBackend(this IServiceCollection services)
    {
        services.AddMemoryCache();
        services.AddSingleton<GraphClientFactory>();
        services.AddSingleton<MailboxSendLimiter>();
        services.AddSingleton<IMailBackend, GraphMailBackend>();
        services.AddSingleton<IIdTranslator, GraphIdTranslator>();
        return services;
    }
}
