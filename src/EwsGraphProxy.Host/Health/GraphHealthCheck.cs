using System.Diagnostics;
using EwsGraphProxy.Core.Configuration;
using EwsGraphProxy.Graph;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.Graph.Models.ODataErrors;

namespace EwsGraphProxy.Host.Health;

/// <summary>
/// Verifies the Graph side end-to-end: token acquisition (tenant, app, certificate) and, if
/// <see cref="HealthOptions.ProbeMailbox"/> is set, a cheap read on that mailbox, which also
/// proves the RBAC scope still grants access.
/// </summary>
public sealed class GraphHealthCheck : IHealthCheck
{
    public const string Name = "graph";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private readonly GraphClientFactory _factory;
    private readonly HealthOptions _opts;

    public GraphHealthCheck(GraphClientFactory factory, IOptions<ProxyOptions> options)
    {
        _factory = factory;
        _opts = options.Value.Health;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(Timeout);
        var sw = Stopwatch.StartNew();
        var probe = _opts.ProbeMailbox?.Trim();

        try
        {
            await _factory.ProbeTokenAsync(cts.Token);
            if (string.IsNullOrEmpty(probe))
                return HealthCheckResult.Healthy(
                    $"token ok in {sw.ElapsedMilliseconds}ms (no probe mailbox configured)");

            await _factory.Client.Users[probe].MailFolders["inbox"]
                .GetAsync(r => r.QueryParameters.Select = new[] { "id" }, cts.Token);
            return HealthCheckResult.Healthy($"token ok, mailbox {probe} reachable in {sw.ElapsedMilliseconds}ms");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return HealthCheckResult.Unhealthy($"timeout after {Timeout.TotalSeconds:0}s");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy(Describe(ex, probe));
        }
    }

    private static string Describe(Exception ex, string? probe)
    {
        var text = ex switch
        {
            ODataError od => $"Graph {od.ResponseStatusCode} {od.Error?.Code}: {od.Error?.Message}"
                             + (od.ResponseStatusCode == 403 && !string.IsNullOrEmpty(probe)
                                 ? $" (is {probe} inside the app's RBAC scope?)" : ""),
            _ => $"{ex.GetType().Name}: {ex.Message}",
        };
        // Azure.Identity wraps the actual cause (MSAL: AADSTS..., certificate errors) as inner exception.
        if (ex.InnerException is { } inner && !text.Contains(inner.Message))
            text += " " + inner.Message;
        // Azure.Identity puts the cause (AADSTS...) on the second line; keep it on one log line.
        var oneLine = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
        return oneLine.Length > 400 ? oneLine[..400] : oneLine;
    }
}

/// <summary>
/// Writes every health report to the log as one line per check, e.g.
/// <c>EGP health Healthy check=graph durationMs=85 token ok, mailbox ... reachable</c>,
/// with HealthStatus/HealthCheck as structured properties for Graylog alerts.
/// </summary>
public sealed class HealthLogPublisher : IHealthCheckPublisher
{
    private readonly ILogger<HealthLogPublisher> _logger;

    public HealthLogPublisher(ILogger<HealthLogPublisher> logger) => _logger = logger;

    public Task PublishAsync(HealthReport report, CancellationToken cancellationToken)
    {
        foreach (var (name, entry) in report.Entries)
        {
            var level = entry.Status switch
            {
                HealthStatus.Healthy => LogLevel.Information,
                HealthStatus.Degraded => LogLevel.Warning,
                _ => LogLevel.Error,
            };
            _logger.Log(level, "EGP health {HealthStatus} check={HealthCheck} durationMs={DurationMs} {HealthDescription}",
                entry.Status, name, (long)entry.Duration.TotalMilliseconds, entry.Description);
        }
        return Task.CompletedTask;
    }
}
