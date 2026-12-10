using System.Net;

namespace EwsGraphProxy.Core.Security;

/// <summary>
/// Inbound client allow-list built from <c>Proxy:IncomingAuth:AllowedIpRanges</c>.
/// Entries are single IPs, CIDR ranges or hostnames; hostnames are resolved at startup and
/// re-resolved in the background every <see cref="HostnameRefreshInterval"/>.
/// </summary>
public sealed class ClientAllowList
{
    public static readonly TimeSpan HostnameRefreshInterval = TimeSpan.FromMinutes(10);

    private readonly IReadOnlyList<IPNetwork> _networks;
    private readonly IReadOnlyList<string> _hostnames;
    private readonly Func<string, Task<IPAddress[]>> _resolver;
    private volatile IPAddress[] _resolved = Array.Empty<IPAddress>();
    private DateTime _resolvedAtUtc = DateTime.MinValue;
    private int _refreshing;

    private ClientAllowList(IReadOnlyList<IPNetwork> networks, IReadOnlyList<string> hostnames,
        Func<string, Task<IPAddress[]>> resolver)
    {
        _networks = networks;
        _hostnames = hostnames;
        _resolver = resolver;
    }

    /// <summary>True if at least one entry is configured, i.e. the list is enforced.</summary>
    public bool IsEnabled => _networks.Count > 0 || _hostnames.Count > 0;

    /// <summary>Configured entries, for the startup log.</summary>
    public IEnumerable<string> Entries => _networks.Select(n => n.ToString()).Concat(_hostnames);

    /// <summary>Addresses the hostnames resolved to on the last refresh.</summary>
    public IReadOnlyList<IPAddress> ResolvedHostAddresses => _resolved;

    /// <summary>
    /// Parses the comma/semicolon/whitespace separated spec. Throws <see cref="FormatException"/>
    /// on a malformed IP/CIDR so a typo fails the start instead of silently allowing nothing.
    /// </summary>
    public static ClientAllowList Parse(string? spec, Func<string, Task<IPAddress[]>>? resolver = null)
    {
        var networks = new List<IPNetwork>();
        var hostnames = new List<string>();
        var entries = (spec ?? "").Split(new[] { ',', ';', ' ', '\t', '\n', '\r' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var entry in entries)
        {
            if (entry.Contains('/'))
            {
                if (!IPNetwork.TryParse(entry, out var net))
                    throw new FormatException($"Invalid CIDR range in AllowedIpRanges: '{entry}'.");
                networks.Add(net);
            }
            else if (IPAddress.TryParse(entry, out var ip))
            {
                ip = Normalize(ip);
                networks.Add(new IPNetwork(ip, ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128));
            }
            // "10.1.2.300" would pass as a DNS name; anything made of digits and dots only
            // is meant as an IPv4 address, so treat it as a typo.
            else if (Uri.CheckHostName(entry) == UriHostNameType.Dns && !entry.All(c => char.IsDigit(c) || c == '.'))
            {
                hostnames.Add(entry);
            }
            else
            {
                throw new FormatException($"Invalid entry in AllowedIpRanges: '{entry}'.");
            }
        }

        return new ClientAllowList(networks, hostnames, resolver ?? Dns.GetHostAddressesAsync);
    }

    /// <summary>Resolves the configured hostnames. Unresolvable names are skipped (and reported).</summary>
    public async Task<IReadOnlyList<string>> RefreshAsync()
    {
        var addresses = new List<IPAddress>();
        var failed = new List<string>();
        foreach (var host in _hostnames)
        {
            try { addresses.AddRange((await _resolver(host)).Select(Normalize)); }
            catch (Exception) { failed.Add(host); }
        }
        // Keep the previous addresses if every lookup failed (DNS hiccup), rather than
        // locking out all hostname-based clients.
        if (addresses.Count > 0 || failed.Count == 0)
            _resolved = addresses.Distinct().ToArray();
        _resolvedAtUtc = DateTime.UtcNow;
        return failed;
    }

    public bool IsAllowed(IPAddress? remote)
    {
        if (!IsEnabled) return true;
        if (remote is null) return false;
        var ip = Normalize(remote);

        foreach (var net in _networks)
            if (net.Contains(ip)) return true;

        if (_hostnames.Count == 0) return false;
        RefreshInBackgroundIfStale();
        return _resolved.Contains(ip);
    }

    private void RefreshInBackgroundIfStale()
    {
        if (DateTime.UtcNow - _resolvedAtUtc < HostnameRefreshInterval) return;
        if (Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try { await RefreshAsync(); }
            finally { Interlocked.Exchange(ref _refreshing, 0); }
        });
    }

    private static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
}
