using System.Security.Cryptography.X509Certificates;
using EwsGraphProxy.Core.Configuration;
using EwsGraphProxy.Core.Context;
using EwsGraphProxy.Core.Security;
using EwsGraphProxy.Graph;
using EwsGraphProxy.Host.Health;
using EwsGraphProxy.Host.Persistence;
using EwsGraphProxy.Soap;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Serilog;
using Serilog.Sinks.Graylog;
using Serilog.Sinks.Graylog.Core.Transport;

var builder = WebApplication.CreateBuilder(args);

// ---- Fail fast on unsafe Graylog configuration ----
var graylogEnabled = builder.Configuration.GetValue<bool>("Graylog:Enabled");
if (graylogEnabled && string.IsNullOrWhiteSpace(builder.Configuration["Graylog:Host"]))
{
    throw new InvalidOperationException(
        "Graylog:Enabled is true but Graylog:Host is not set. Configure the GELF endpoint or disable Graylog.");
}

// ---- Kestrel TLS cert ----
// PfxPath is preferred in containers (no durable Windows cert store); Thumbprint keeps
// working unchanged for the existing Windows-host deployment (LocalMachine\My lookup
// avoids Kestrel's own Subject-lookup quirks).
var tlsPfxPath = builder.Configuration["Tls:PfxPath"];
var tlsThumbprint = builder.Configuration["Tls:Thumbprint"];
if (!string.IsNullOrWhiteSpace(tlsPfxPath))
{
    var cert = X509CertificateLoader.LoadPkcs12FromFile(tlsPfxPath, builder.Configuration["Tls:PfxPassword"]);
    builder.WebHost.ConfigureKestrel(o => o.ConfigureHttpsDefaults(h => h.ServerCertificate = cert));
}
else if (!string.IsNullOrWhiteSpace(tlsThumbprint))
{
    var storeName = Enum.Parse<StoreName>(builder.Configuration["Tls:Store"] ?? "My", ignoreCase: true);
    var storeLocation = Enum.Parse<StoreLocation>(builder.Configuration["Tls:Location"] ?? "LocalMachine", ignoreCase: true);
    using var store = new X509Store(storeName, storeLocation);
    store.Open(OpenFlags.ReadOnly);
    var cert = store.Certificates
        .Find(X509FindType.FindByThumbprint, tlsThumbprint, validOnly: false)
        .OfType<X509Certificate2>()
        .FirstOrDefault()
        ?? throw new InvalidOperationException(
            $"TLS certificate with thumbprint {tlsThumbprint} not found in {storeLocation}/{storeName}.");
    builder.WebHost.ConfigureKestrel(o => o.ConfigureHttpsDefaults(h => h.ServerCertificate = cert));
}

// ---- Logging (Serilog) ----
builder.Host.UseSerilog((ctx, lc) =>
{
    lc.ReadFrom.Configuration(ctx.Configuration)
      .Enrich.FromLogContext()
      .Enrich.WithMachineName()
      .WriteTo.Console()
      .WriteTo.File(
          path: "logs/ewsproxy-.log",
          rollingInterval: RollingInterval.Day,
          retainedFileCountLimit: 14,
          outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {CorrelationId} {Message:lj}{NewLine}{Exception}");

    // Optional GELF/UDP export to a central Graylog instance. Off by default (safe for
    // local/dev); Docker/prod enable it via Graylog__Enabled/__Host/__Port env vars.
    if (ctx.Configuration.GetValue<bool>("Graylog:Enabled"))
    {
        lc.WriteTo.Graylog(new GraylogSinkOptions
        {
            HostnameOrAddress = ctx.Configuration["Graylog:Host"]!,
            Port = ctx.Configuration.GetValue<int>("Graylog:Port"),
            TransportType = TransportType.Udp,
            Facility = "EwsGraphProxy",
        });
    }
});

// ---- Configuration binding ----
builder.Services.Configure<ProxyOptions>(builder.Configuration.GetSection(ProxyOptions.SectionName));

// ---- Fail fast on unsafe TestMode configuration ----
var testModeEnabled = builder.Configuration.GetValue<bool>("Proxy:TestMode:Enabled");
var testModeRedirectMailbox = builder.Configuration["Proxy:TestMode:RedirectMailbox"];
if (testModeEnabled && string.IsNullOrWhiteSpace(testModeRedirectMailbox))
{
    throw new InvalidOperationException(
        "Proxy:TestMode:Enabled is true but Proxy:TestMode:RedirectMailbox is not set. " +
        "Configure the mailbox that should receive redirected test mail, or disable TestMode.");
}

// ---- Backend (Graph) ----
builder.Services.AddGraphBackend();

// ---- SOAP layer (EWS endpoint) ----
builder.Services.AddEwsSoapEndpoint();

// ---- Persistence (sync-state store) ----
// AddEwsSoapEndpoint() registers the in-memory store as the default. If a
// connection string is configured we replace it with the EF Core impl.
var sqliteCs = builder.Configuration["Proxy:Persistence:ConnectionString"];
if (!string.IsNullOrWhiteSpace(sqliteCs))
{
    builder.Services.AddDbContextFactory<EwsGraphProxyDbContext>(o => o.UseSqlite(sqliteCs));
    builder.Services.Replace(ServiceDescriptor.Singleton<IFolderSyncStateStore, EfCoreFolderSyncStateStore>());
}

// ---- Inbound client allow-list (Proxy:IncomingAuth:AllowedIpRanges) ----
// Parsed here so a malformed entry fails the start instead of silently allowing nothing.
var allowList = ClientAllowList.Parse(builder.Configuration["Proxy:IncomingAuth:AllowedIpRanges"]);
builder.Services.AddSingleton(allowList);

// ---- Health ----
// /health          = liveness only (no checks), used by the Docker HEALTHCHECK
// /health/graph    = Graph token + optional probe mailbox
// periodic logging = "EGP health <Status> ..." every Proxy:Health:IntervalSeconds
builder.Services.AddHealthChecks()
    .AddCheck<GraphHealthCheck>(GraphHealthCheck.Name, tags: new[] { "graph" });
var healthInterval = builder.Configuration.GetValue("Proxy:Health:IntervalSeconds", 60);
if (healthInterval > 0)
{
    builder.Services.Configure<HealthCheckPublisherOptions>(o =>
    {
        o.Delay = TimeSpan.FromSeconds(15);
        o.Period = TimeSpan.FromSeconds(healthInterval);
        o.Timeout = TimeSpan.FromSeconds(30);
    });
    builder.Services.AddSingleton<IHealthCheckPublisher, HealthLogPublisher>();
}

var app = builder.Build();

// EnsureCreated for the SQLite db (prototype-grade; for prod use real EF migrations).
if (!string.IsNullOrWhiteSpace(sqliteCs))
{
    using var scope = app.Services.CreateScope();
    var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<EwsGraphProxyDbContext>>();
    using var ctx = factory.CreateDbContext();
    ctx.Database.EnsureCreated();
}

if (testModeEnabled)
{
    Log.Warning(
        "TestMode is ACTIVE: all outbound mail (CreateItem send*, SendItem) is redirected to {RedirectMailbox}. " +
        "Disable Proxy:TestMode:Enabled before go-live.", testModeRedirectMailbox);
}

var sendLimit = app.Services.GetRequiredService<MailboxSendLimiter>().Options;
if (sendLimit.Enabled)
    Log.Information(
        "Send limits per mailbox: {PerMinute} messages/min, {PerHour} recipients/h, {PerDay} recipients/24h; all mailboxes: {Total} recipients/h (0 = off)",
        sendLimit.MessagesPerMinute, sendLimit.RecipientsPerHour, sendLimit.RecipientsPerDay, sendLimit.TotalRecipientsPerHour);
else
    Log.Warning("Send limits are DISABLED (Proxy:SendLimit:Enabled=false); Exchange Online may block a mailbox that sends too much");

if (allowList.IsEnabled)
{
    var unresolved = await allowList.RefreshAsync();
    Log.Information("Inbound allow-list active: {Entries} (hostnames resolved to {Resolved})",
        string.Join(", ", allowList.Entries), string.Join(", ", allowList.ResolvedHostAddresses));
    if (unresolved.Count > 0)
        Log.Warning("Inbound allow-list: could not resolve {Hosts}, retried every 10 minutes", string.Join(", ", unresolved));
}
else
{
    Log.Warning("Inbound allow-list NOT configured (Proxy:IncomingAuth:AllowedIpRanges); every client that reaches the port can use the proxy");
}

app.UseSerilogRequestLogging(o => o.EnrichDiagnosticContext = (diag, http) =>
    diag.Set("ClientIp", http.Connection.RemoteIpAddress?.ToString()));

// Reject clients outside the allow-list before they reach the EWS endpoint or the WSDL.
// /health* stays open for the Docker HEALTHCHECK and monitoring.
app.Use(async (http, next) =>
{
    if (allowList.IsEnabled
        && !http.Request.Path.StartsWithSegments("/health")
        && !allowList.IsAllowed(http.Connection.RemoteIpAddress))
    {
        Log.Warning("Rejected request from {ClientIp} to {Path}: not in Proxy:IncomingAuth:AllowedIpRanges",
            http.Connection.RemoteIpAddress?.ToString(), http.Request.Path.Value);
        http.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    await next();
});

// EWS endpoint at /EWS/Exchange.asmx
app.UseEwsSoapEndpoint();

// Health: liveness for Docker, Graph check for monitoring (status text + description)
app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/graph", new HealthCheckOptions
{
    Predicate = c => c.Tags.Contains("graph"),
    ResponseWriter = (http, report) =>
    {
        http.Response.ContentType = "text/plain; charset=utf-8";
        var lines = report.Entries.Select(e => $"{e.Key}: {e.Value.Status} - {e.Value.Description}");
        return http.Response.WriteAsync(report.Status + Environment.NewLine
            + string.Join(Environment.NewLine, lines) + Environment.NewLine);
    },
});

// WSDL endpoint: rewrites <soap:address> to the request's own URL so test/prod
// auto-adapt. In prod, when behind a reverse proxy, add app.UseForwardedHeaders()
// to surface X-Forwarded-Host/Proto so Request.Host reflects the public hostname.
app.MapGet("/EWS/Services.wsdl", async ctx =>
{
    var path = Path.Combine(AppContext.BaseDirectory, "Schemas", "Services.wsdl");
    if (!File.Exists(path))
    {
        ctx.Response.StatusCode = 404;
        await ctx.Response.WriteAsync("WSDL not deployed. See Schemas/README.md.");
        return;
    }
    var publicUrl = $"{ctx.Request.Scheme}://{ctx.Request.Host}/EWS/Exchange.asmx";
    var wsdl = await File.ReadAllTextAsync(path);
    wsdl = System.Text.RegularExpressions.Regex.Replace(
        wsdl,
        @"<soap:address\s+location=""[^""]*""\s*/>",
        $@"<soap:address location=""{publicUrl}""/>");
    ctx.Response.ContentType = "text/xml; charset=utf-8";
    await ctx.Response.WriteAsync(wsdl);
});

app.MapGet("/", () => Results.Text(
    "EwsGraphProxy is running. EWS endpoint: /EWS/Exchange.asmx | WSDL: /EWS/Services.wsdl | Health: /health, /health/graph"));

app.Run();
