using Azure.Core;
using Azure.Identity;
using EwsGraphProxy.Core.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Graph;
using Microsoft.Kiota.Abstractions.Authentication;
using Microsoft.Kiota.Authentication.Azure;
using System.Security.Cryptography.X509Certificates;

namespace EwsGraphProxy.Graph;

/// <summary>
/// Builds a singleton GraphServiceClient using app-only client-credentials auth.
/// Prefers certificate over secret. Token caching is handled by Azure.Identity.
/// The HttpClient is composed with the SDK's default handlers plus our
/// <see cref="PreferImmutableIdHandler"/> so every Graph call carries
/// Prefer: IdType="ImmutableId", and <see cref="MailboxThrottlingHandler"/> as the
/// innermost handler for per-mailbox throttling.
/// </summary>
public sealed class GraphClientFactory
{
    private static readonly string[] Scopes = { "https://graph.microsoft.com/.default" };

    private readonly GraphOptions _opts;
    private readonly RateLimitOptions _rateLimit;
    private readonly ILogger<GraphClientFactory> _logger;
    private readonly Lazy<TokenCredential> _credential;
    private readonly Lazy<GraphServiceClient> _client;

    public GraphClientFactory(IOptions<ProxyOptions> proxyOptions, ILogger<GraphClientFactory> logger)
    {
        _opts = proxyOptions.Value.Graph;
        _rateLimit = proxyOptions.Value.RateLimit;
        _logger = logger;
        _credential = new Lazy<TokenCredential>(ResolveCredential, isThreadSafe: true);
        _client = new Lazy<GraphServiceClient>(Build, isThreadSafe: true);
    }

    public GraphServiceClient Client => _client.Value;

    /// <summary>
    /// Acquires an app-only Graph token (served from the Azure.Identity cache when still
    /// valid). Used by the health probe to verify tenant/app/certificate without touching
    /// a mailbox.
    /// </summary>
    public async Task ProbeTokenAsync(CancellationToken ct)
    {
        EnsureConfigured();
        await _credential.Value.GetTokenAsync(new TokenRequestContext(Scopes), ct);
    }

    private void EnsureConfigured()
    {
        if (string.IsNullOrWhiteSpace(_opts.TenantId))
            throw new InvalidOperationException("Graph:TenantId is not configured.");
        if (string.IsNullOrWhiteSpace(_opts.ClientId))
            throw new InvalidOperationException("Graph:ClientId is not configured.");
    }

    private GraphServiceClient Build()
    {
        EnsureConfigured();
        TokenCredential credential = _credential.Value;

        var handlers = Microsoft.Graph.GraphClientFactory.CreateDefaultHandlers();
        handlers.Add(new PreferImmutableIdHandler());
        handlers.Add(new MailboxThrottlingHandler(_rateLimit, _logger));
        var httpClient = Microsoft.Graph.GraphClientFactory.Create(handlers);

        if (_rateLimit.Enabled)
            _logger.LogInformation(
                "Graph throttling per mailbox: max {Concurrent} concurrent, {Requests} calls per {Window}s",
                _rateLimit.MaxConcurrentPerMailbox, _rateLimit.RequestsPerWindow, _rateLimit.WindowSeconds);
        else
            _logger.LogWarning("Graph throttling per mailbox is DISABLED (Proxy:RateLimit:Enabled=false)");

        var authProvider = new BaseBearerTokenAuthenticationProvider(
            new AzureIdentityAccessTokenProvider(credential, allowedHosts: null, observabilityOptions: null, scopes: Scopes));

        return new GraphServiceClient(httpClient, authProvider);
    }

    private TokenCredential ResolveCredential()
    {
        // PfxPath is preferred in containers (no durable Windows cert store); Thumbprint
        // keeps working unchanged for the existing Windows-host deployment.
        if (!string.IsNullOrWhiteSpace(_opts.ClientCertificatePath))
        {
            var cert = X509CertificateLoader.LoadPkcs12FromFile(_opts.ClientCertificatePath!, _opts.ClientCertificatePassword);
            return new ClientCertificateCredential(_opts.TenantId, _opts.ClientId, cert);
        }
        if (!string.IsNullOrWhiteSpace(_opts.ClientCertificateThumbprint))
        {
            var cert = LoadCertByThumbprint(_opts.ClientCertificateThumbprint!);
            return new ClientCertificateCredential(_opts.TenantId, _opts.ClientId, cert);
        }
        if (!string.IsNullOrWhiteSpace(_opts.ClientSecret))
        {
            return new ClientSecretCredential(_opts.TenantId, _opts.ClientId, _opts.ClientSecret);
        }
        throw new InvalidOperationException(
            "Configure Graph:ClientCertificatePath, Graph:ClientCertificateThumbprint, or Graph:ClientSecret.");
    }

    private static X509Certificate2 LoadCertByThumbprint(string thumbprint)
    {
        thumbprint = thumbprint.Replace(" ", "").ToUpperInvariant();
        foreach (var loc in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
        {
            using var store = new X509Store(StoreName.My, loc);
            store.Open(OpenFlags.ReadOnly);
            var found = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
            if (found.Count > 0) return found[0];
        }
        throw new InvalidOperationException(
            $"Certificate with thumbprint {thumbprint} not found in My store (CurrentUser/LocalMachine).");
    }
}
