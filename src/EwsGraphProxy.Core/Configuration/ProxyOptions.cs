namespace EwsGraphProxy.Core.Configuration;

/// <summary>
/// Configuration root for the EWS-Graph proxy.
/// Bound from "Proxy" section in appsettings.json.
/// </summary>
public sealed class ProxyOptions
{
    public const string SectionName = "Proxy";

    /// <summary>Microsoft Graph + Entra ID app-only authentication settings.</summary>
    public GraphOptions Graph { get; set; } = new();

    /// <summary>Inbound EWS authentication policy (what we accept from Dynamics).</summary>
    public IncomingAuthOptions IncomingAuth { get; set; } = new();

    /// <summary>Behavior toggles.</summary>
    public BehaviorOptions Behavior { get; set; } = new();

    /// <summary>Persistence settings (sync-state store).</summary>
    public PersistenceOptions Persistence { get; set; } = new();

    /// <summary>Test-mode mail redirection (see <see cref="TestModeOptions"/>).</summary>
    public TestModeOptions TestMode { get; set; } = new();

    /// <summary>Which mail fields may appear in logs (see <see cref="LogPrivacyOptions"/>).</summary>
    public LogPrivacyOptions LogPrivacy { get; set; } = new();

    /// <summary>Per-mailbox Graph throttling (see <see cref="RateLimitOptions"/>).</summary>
    public RateLimitOptions RateLimit { get; set; } = new();

    /// <summary>Periodic Graph health probe (see <see cref="HealthOptions"/>).</summary>
    public HealthOptions Health { get; set; } = new();

    /// <summary>Outgoing mail limits per sender mailbox (see <see cref="SendLimitOptions"/>).</summary>
    public SendLimitOptions SendLimit { get; set; } = new();
}

public sealed class PersistenceOptions
{
    /// <summary>
    /// SQLite connection string for the sync-state store. If null/empty, the
    /// in-memory store is used (data is lost on restart).
    /// Example: "Data Source=ewsproxy.db"
    /// </summary>
    public string? ConnectionString { get; set; }
}

public sealed class GraphOptions
{
    /// <summary>Entra ID tenant ID (GUID or contoso.onmicrosoft.com).</summary>
    public string TenantId { get; set; } = "";

    /// <summary>Application (client) ID of the proxy's Entra app registration.</summary>
    public string ClientId { get; set; } = "";

    /// <summary>
    /// Optional: client secret for dev/test only.
    /// In production use ClientCertificateThumbprint instead.
    /// </summary>
    public string? ClientSecret { get; set; }

    /// <summary>Certificate thumbprint in CurrentUser\My or LocalMachine\My (preferred on Windows hosts).</summary>
    public string? ClientCertificateThumbprint { get; set; }

    /// <summary>
    /// Path to a PFX/PKCS#12 file containing the Graph auth certificate + private key.
    /// Preferred over <see cref="ClientCertificateThumbprint"/> in containers, which have
    /// no durable Windows certificate store. Takes precedence if both are set.
    /// </summary>
    public string? ClientCertificatePath { get; set; }

    /// <summary>Password for <see cref="ClientCertificatePath"/>, if the PFX is encrypted.</summary>
    public string? ClientCertificatePassword { get; set; }

    /// <summary>Graph base URL. Override only for sovereign clouds.</summary>
    public string GraphBaseUrl { get; set; } = "https://graph.microsoft.com/v1.0";

    /// <summary>Token authority. Override only for sovereign clouds.</summary>
    public string Authority { get; set; } = "https://login.microsoftonline.com";
}

public sealed class IncomingAuthOptions
{
    /// <summary>
    /// "None" = trust the X-AnchorMailbox / Impersonation header (dev only, internal network).
    /// "Bearer" = validate OAuth bearer token from Dynamics async service (not implemented yet).
    /// Independent of <see cref="AllowedIpRanges"/>, which is enforced whenever it is set.
    /// </summary>
    public string Mode { get; set; } = "None";

    /// <summary>Allowed appid claims (Dynamics Hybrid Connector app IDs).</summary>
    public string[] AllowedAppIds { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Clients allowed to call the proxy, separated by comma/semicolon/space: single IPs
    /// ("10.1.2.3"), CIDR ranges ("10.1.2.0/24") or hostnames ("crm-async01.contoso.local",
    /// re-resolved every 10 minutes). Empty = no restriction. /health* is always reachable.
    /// Example env var: Proxy__IncomingAuth__AllowedIpRanges=10.1.2.3,10.1.2.0/24
    /// </summary>
    public string AllowedIpRanges { get; set; } = "";
}

public sealed class BehaviorOptions
{
    /// <summary>If true, /sendMail is used for messages without attachments (single round-trip).</summary>
    public bool UseSendMailFastPath { get; set; } = true;

    /// <summary>If true, save sent items to Sent Items folder (Dynamics OrgDB default behavior).</summary>
    public bool SaveToSentItems { get; set; } = true;

    /// <summary>Item-ID translation cache TTL (minutes).</summary>
    public int IdTranslationCacheMinutes { get; set; } = 60;
}

/// <summary>
/// Controls which mail metadata is written to logs (file, console, Graylog). Defaults log
/// everything (testing); in prod switch off what isn't needed, e.g. only recipients.
/// Mailbox addresses of the CRM queues themselves are always logged (operational data).
/// </summary>
public sealed class LogPrivacyOptions
{
    /// <summary>Log mail subjects.</summary>
    public bool LogSubject { get; set; } = true;

    /// <summary>Log sender (From) addresses of individual mails.</summary>
    public bool LogSender { get; set; } = true;

    /// <summary>Log recipient (To) addresses of individual mails.</summary>
    public bool LogRecipients { get; set; } = true;
}

/// <summary>
/// Client-side throttling of Graph calls per mailbox, below Exchange Online's own limits
/// (4 concurrent requests and 10,000 requests per 10 minutes per app and mailbox), so the
/// proxy backs off before Graph starts answering 429.
/// </summary>
public sealed class RateLimitOptions
{
    /// <summary>Master switch for both limits below.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Max concurrent Graph calls per mailbox; further calls wait in a queue.</summary>
    public int MaxConcurrentPerMailbox { get; set; } = 4;

    /// <summary>Max Graph calls per mailbox within <see cref="WindowSeconds"/>; excess calls fail fast.</summary>
    public int RequestsPerWindow { get; set; } = 9000;

    /// <summary>Sliding window length in seconds.</summary>
    public int WindowSeconds { get; set; } = 600;
}

/// <summary>
/// Limits on what EGP itself sends, per sender mailbox, kept well below Exchange Online's
/// per-mailbox limits (30 messages/min, 10,000 recipients/day, outbound spam policy
/// recipients/hour; exceeding the latter can block the mailbox from sending). Exchange's
/// budget is shared with the user's own Outlook and other EGP instances, which EGP cannot see.
/// A send over a limit is answered with ErrorServerBusy (Dynamics retries later); a single
/// message larger than a recipient limit is rejected permanently. 0 = that limit is off.
/// Defaults are meant for production; restrict the test instance much further via .env.
/// </summary>
public sealed class SendLimitOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Messages per sender mailbox per minute (Exchange: 30).</summary>
    public int MessagesPerMinute { get; set; } = 20;

    /// <summary>Recipients (To+Cc+Bcc) per sender mailbox per hour (outbound policy: 2,000).</summary>
    public int RecipientsPerHour { get; set; } = 1000;

    /// <summary>Recipients per sender mailbox per rolling 24 h (Exchange: 10,000).</summary>
    public int RecipientsPerDay { get; set; } = 5000;

    /// <summary>Recipients per hour across all mailboxes of this EGP instance; 0 = off.</summary>
    public int TotalRecipientsPerHour { get; set; } = 0;
}

/// <summary>
/// Periodic health probe whose result is written to the log ("EGP health ...") and exposed
/// at /health/graph. /health itself stays a pure liveness check for the Docker HEALTHCHECK.
/// </summary>
public sealed class HealthOptions
{
    /// <summary>
    /// Mailbox read during the probe (GET inbox folder id). Must be inside the app's RBAC
    /// scope. Empty = only the Graph token acquisition is probed.
    /// </summary>
    public string? ProbeMailbox { get; set; }

    /// <summary>Probe/log interval in seconds; 0 disables periodic logging.</summary>
    public int IntervalSeconds { get; set; } = 60;
}

public sealed class TestModeOptions
{
    /// <summary>
    /// If true, every outbound mail (CreateItem SendOnly/SendAndSaveCopy, SendItem) is
    /// redirected to <see cref="RedirectMailbox"/> instead of its real recipients. The
    /// original To/Cc/Bcc list is preserved in the subject so redirected mail stays
    /// traceable. Use this to smoke-test the full Dynamics → Proxy → Graph pipeline
    /// against a live tenant without risking mail to real customers. Must be disabled
    /// before go-live.
    /// </summary>
    public bool Enabled { get; set; } = false;

    /// <summary>Mailbox that receives all redirected mail while TestMode is enabled.</summary>
    public string? RedirectMailbox { get; set; }
}
