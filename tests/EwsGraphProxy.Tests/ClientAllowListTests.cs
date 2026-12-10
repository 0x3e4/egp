using System.Net;
using EwsGraphProxy.Core.Security;
using FluentAssertions;
using Xunit;

namespace EwsGraphProxy.Tests;

public class ClientAllowListTests
{
    [Fact]
    public void Empty_spec_is_disabled_and_allows_everyone()
    {
        var list = ClientAllowList.Parse("");
        list.IsEnabled.Should().BeFalse();
        list.IsAllowed(IPAddress.Parse("203.0.113.9")).Should().BeTrue();
    }

    [Theory]
    [InlineData("10.1.2.3", true)]
    [InlineData("10.1.2.4", false)]
    [InlineData("10.9.0.77", true)]
    [InlineData("10.9.1.1", false)]
    [InlineData("::ffff:10.1.2.3", true)] // IPv4-mapped IPv6 as Kestrel may report it
    public void Single_ips_and_cidr_ranges_are_matched(string remote, bool expected)
    {
        var list = ClientAllowList.Parse("10.1.2.3, 10.9.0.0/24");
        list.IsAllowed(IPAddress.Parse(remote)).Should().Be(expected);
    }

    [Fact]
    public void Separators_comma_semicolon_and_space_are_accepted()
    {
        var list = ClientAllowList.Parse("10.0.0.1;10.0.0.2 10.0.0.3,10.0.0.4");
        list.Entries.Should().HaveCount(4);
    }

    [Fact]
    public void Null_remote_address_is_rejected_when_enabled()
    {
        ClientAllowList.Parse("10.1.2.3").IsAllowed(null).Should().BeFalse();
    }

    [Theory]
    [InlineData("10.1.2.0/33")]
    [InlineData("10.1.2.300")]
    [InlineData("not a host!")]
    public void Malformed_entries_fail_fast(string spec)
    {
        var act = () => ClientAllowList.Parse(spec);
        act.Should().Throw<FormatException>();
    }

    [Fact]
    public async Task Hostnames_are_resolved_and_matched()
    {
        var list = ClientAllowList.Parse("crm-async01.contoso.local",
            host => Task.FromResult(new[] { IPAddress.Parse("10.5.5.5") }));

        var failed = await list.RefreshAsync();

        failed.Should().BeEmpty();
        list.IsAllowed(IPAddress.Parse("10.5.5.5")).Should().BeTrue();
        list.IsAllowed(IPAddress.Parse("10.5.5.6")).Should().BeFalse();
    }

    [Fact]
    public async Task Unresolvable_hostname_is_reported_and_allows_nothing()
    {
        var list = ClientAllowList.Parse("gone.contoso.local",
            _ => throw new System.Net.Sockets.SocketException());

        var failed = await list.RefreshAsync();

        failed.Should().Equal("gone.contoso.local");
        list.IsAllowed(IPAddress.Parse("10.5.5.5")).Should().BeFalse();
    }
}
