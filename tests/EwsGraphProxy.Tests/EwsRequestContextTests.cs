using EwsGraphProxy.Core.Context;
using FluentAssertions;
using Xunit;

namespace EwsGraphProxy.Tests;

public class EwsRequestContextTests
{
    [Fact]
    public async Task Accessor_should_isolate_per_async_flow()
    {
        var accessor = new EwsRequestContextAccessor();
        accessor.Current = new EwsRequestContext { TargetMailboxSmtp = "alice@contoso.com" };

        await Task.Run(() =>
        {
            accessor.Current = new EwsRequestContext { TargetMailboxSmtp = "bob@contoso.com" };
            accessor.Current!.TargetMailboxSmtp.Should().Be("bob@contoso.com");
        });

        // Outer flow keeps its own value
        accessor.Current!.TargetMailboxSmtp.Should().Be("alice@contoso.com");
    }
}
