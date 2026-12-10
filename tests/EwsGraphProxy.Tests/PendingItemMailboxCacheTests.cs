using EwsGraphProxy.Core.Context;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace EwsGraphProxy.Tests;

public class PendingItemMailboxCacheTests
{
    private static PendingItemMailboxCache CreateSut() =>
        new(new MemoryCache(new MemoryCacheOptions()));

    [Fact]
    public void TryResolve_should_return_null_for_unknown_item()
    {
        var sut = CreateSut();

        sut.TryResolve("unknown-item-id").Should().BeNull();
    }

    [Fact]
    public void TryResolve_should_return_the_remembered_mailbox()
    {
        var sut = CreateSut();

        sut.Remember("item-1", "alice@contoso.com");

        sut.TryResolve("item-1").Should().Be("alice@contoso.com");
    }

    [Fact]
    public void Remember_should_ignore_empty_itemId_or_mailbox()
    {
        var sut = CreateSut();

        sut.Remember("", "alice@contoso.com");
        sut.Remember("item-2", "");

        sut.TryResolve("").Should().BeNull();
        sut.TryResolve("item-2").Should().BeNull();
    }
}

public class PendingDraftSummariesTests
{
    private static PendingDraftSummaries CreateSut() =>
        new(new MemoryCache(new MemoryCacheOptions()));

    [Fact]
    public void Take_should_return_summary_with_added_attachments_once()
    {
        var sut = CreateSut();
        sut.Remember("item-1", new DraftSummary { Subject = "Angebot", To = "kunde@example.com" });

        sut.AddAttachment("item-1", 14_860_881);
        sut.AddAttachment("item-1", 1_000);

        var s = sut.Take("item-1");
        s.Should().NotBeNull();
        s!.Subject.Should().Be("Angebot");
        s.Attachments.Should().Be(2);
        s.AttachmentBytes.Should().Be(14_861_881);
        sut.Take("item-1").Should().BeNull();
    }

    [Fact]
    public void AddAttachment_should_ignore_unknown_item()
    {
        var sut = CreateSut();

        sut.AddAttachment("unknown", 100);

        sut.Take("unknown").Should().BeNull();
    }
}
