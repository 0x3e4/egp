using EwsGraphProxy.Graph;
using FluentAssertions;
using Xunit;

namespace EwsGraphProxy.Tests;

public class AttachmentUploadTests
{
    [Fact]
    public void AttachmentIdFromLocation_should_return_id_from_outlook_location()
    {
        var location = new Uri(
            "https://outlook.office.com/api/v2.0/Users('00000000-0000-0000-0000-000000000001@00000000-0000-0000-0000-000000000002')" +
            "/Messages('AAMkADI5MAAIT3drCAAA=')/Attachments('AAMkADI5MAAIT3k0tAAABEgAQAEtH7p4Rh2pDuKWYFnXuLrE=')");

        GraphMailBackend.AttachmentIdFromLocation(location)
            .Should().Be("AAMkADI5MAAIT3k0tAAABEgAQAEtH7p4Rh2pDuKWYFnXuLrE=");
    }

    [Fact]
    public void AttachmentIdFromLocation_should_handle_percent_encoded_quotes()
    {
        var location = new Uri(
            "https://outlook.office.com/api/v2.0/Users(%27u%40x%27)/Messages(%27AAMkMsg%3D%27)/Attachments(%27AAMkAtt-_%3D%27)");

        GraphMailBackend.AttachmentIdFromLocation(location).Should().Be("AAMkAtt-_=");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://outlook.office.com/api/v2.0/Users('u')/Messages('m')")]
    public void AttachmentIdFromLocation_should_return_null_without_attachment_segment(string? url)
    {
        var location = url is null ? null : new Uri(url);

        GraphMailBackend.AttachmentIdFromLocation(location).Should().BeNull();
    }

    [Fact]
    public void Threshold_should_keep_single_post_below_graph_4mb_request_limit()
    {
        // Largest file still sent in one POST, base64-encoded, plus generous JSON overhead.
        var largestSinglePost = GraphMailBackend.UploadSessionThresholdBytes - 1;
        var base64Length = 4L * ((largestSinglePost + 2) / 3);

        (base64Length + 2048).Should().BeLessThan(4L * 1024 * 1024);
    }
}
