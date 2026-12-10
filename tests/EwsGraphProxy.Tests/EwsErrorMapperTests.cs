using EwsGraphProxy.Graph;
using EwsGraphProxy.Soap.Generated;
using EwsGraphProxy.Soap.Services;
using FluentAssertions;
using Microsoft.Graph.Models.ODataErrors;
using Xunit;

namespace EwsGraphProxy.Tests;

public class EwsErrorMapperTests
{
    private static ODataError Graph(int status, string code = "") =>
        new() { ResponseStatusCode = status, Error = new MainError { Code = code, Message = "msg" } };

    [Theory]
    [InlineData(429, "")]
    [InlineData(503, "")]
    [InlineData(504, "")]
    [InlineData(500, "")]
    [InlineData(400, "ApplicationThrottled")]
    [InlineData(400, "MailboxConcurrency")]
    [InlineData(400, "SubmissionQuotaExceeded")]
    public void Transient_graph_errors_become_ServerBusy(int status, string code)
    {
        var ex = Graph(status, code);
        EwsErrorMapper.Code(ex).Should().Be(ResponseCodeType.ErrorServerBusy);
        EwsErrorMapper.IsTransient(ex).Should().BeTrue();
    }

    [Theory]
    [InlineData(403, "ErrorAccessDenied", ResponseCodeType.ErrorAccessDenied)]
    [InlineData(401, "", ResponseCodeType.ErrorAccessDenied)]
    [InlineData(404, "ErrorItemNotFound", ResponseCodeType.ErrorItemNotFound)]
    [InlineData(413, "", ResponseCodeType.ErrorMessageSizeExceeded)]
    [InlineData(403, "ErrorSendAsDenied", ResponseCodeType.ErrorSendAsDenied)]
    [InlineData(507, "ErrorQuotaExceeded", ResponseCodeType.ErrorQuotaExceeded)]
    [InlineData(400, "ErrorInvalidRecipients", ResponseCodeType.ErrorInternalServerError)]
    public void Permanent_graph_errors_keep_their_meaning(int status, string code, ResponseCodeType expected)
    {
        var ex = Graph(status, code);
        EwsErrorMapper.Code(ex).Should().Be(expected);
        EwsErrorMapper.IsTransient(ex).Should().BeFalse();
    }

    [Fact]
    public void Own_mailbox_throttle_and_network_failures_are_transient()
    {
        EwsErrorMapper.Code(new MailboxThrottledException("a@contoso.com", "x")).Should().Be(ResponseCodeType.ErrorServerBusy);
        EwsErrorMapper.Code(new HttpRequestException("no route")).Should().Be(ResponseCodeType.ErrorServerBusy);
        EwsErrorMapper.Code(new TaskCanceledException()).Should().Be(ResponseCodeType.ErrorServerBusy);
        EwsErrorMapper.Code(new Azure.Identity.AuthenticationFailedException("AADSTS")).Should().Be(ResponseCodeType.ErrorServerBusy);
        EwsErrorMapper.Code(new AggregateException(Graph(503))).Should().Be(ResponseCodeType.ErrorServerBusy);
    }

    [Fact]
    public void Unknown_errors_stay_internal_server_error()
    {
        var ex = new InvalidOperationException("boom");
        EwsErrorMapper.Code(ex).Should().Be(ResponseCodeType.ErrorInternalServerError);
        EwsErrorMapper.Text(ex).Should().Be("boom");
    }
}
