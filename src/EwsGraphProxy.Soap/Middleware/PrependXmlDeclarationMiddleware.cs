using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace EwsGraphProxy.Soap.Middleware;

/// <summary>
/// Post-processes SoapCore responses on /EWS/* for two things that EWS Managed
/// API (used by Dynamics SSS) is strict about and SoapCore can't be configured
/// to produce out-of-the-box:
///
///   1. Prepend &lt;?xml version="1.0" encoding="utf-8"?&gt;; the EWS Managed API
///      throws "expected XmlDeclaration" without it.
///   2. Rewrite the ServerVersionInfo SOAP header. SoapCore serializes SOAP
///      headers with DataContractSerializer (regardless of body serializer
///      setting), producing child elements in the datacontract.org namespace.
///      EWS spec requires the version fields as XML attributes on a single
///      element in the EWS types namespace; ExchangeServerInfo.Parse expects
///      that form and throws InvalidCastException otherwise.
/// </summary>
public sealed class PrependXmlDeclarationMiddleware
{
    private const string XmlDecl = "<?xml version=\"1.0\" encoding=\"utf-8\"?>";

    // Self-closing or full open/close: both forms emitted by SoapCore for a
    // null vs. populated ServerVersionInfo.
    private static readonly Regex ServerVersionInfoRegex = new(
        @"<ServerVersionInfo\b[^>]*?(?:/>|>.*?</ServerVersionInfo>)",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private const string ServerVersionInfoReplacement =
        "<ServerVersionInfo MajorVersion=\"15\" MinorVersion=\"0\" MajorBuildNumber=\"1497\" " +
        "MinorBuildNumber=\"32\" Version=\"V2_53\" " +
        "xmlns=\"http://schemas.microsoft.com/exchange/services/2006/types\"/>";

    private readonly RequestDelegate _next;

    public PrependXmlDeclarationMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/EWS"))
        {
            await _next(context);
            return;
        }

        var originalBody = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await _next(context);
            buffer.Seek(0, SeekOrigin.Begin);

            // Read full body as UTF-8 text; SOAP envelopes are always small enough.
            var body = await new StreamReader(buffer, Encoding.UTF8).ReadToEndAsync();

            // Rewrite ServerVersionInfo to the EWS-spec attribute form.
            body = ServerVersionInfoRegex.Replace(body, ServerVersionInfoReplacement);

            // Ensure the XML declaration is present.
            if (!body.StartsWith("<?xml", StringComparison.Ordinal))
                body = XmlDecl + body;

            var bytes = Encoding.UTF8.GetBytes(body);
            context.Response.ContentLength = bytes.Length;
            await originalBody.WriteAsync(bytes, 0, bytes.Length);
        }
        finally
        {
            context.Response.Body = originalBody;
        }
    }
}
