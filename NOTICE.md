# Third-party material

## Exchange Web Services schemas

`src/EwsGraphProxy.Host/Schemas/Services.wsdl`, `messages.xsd` and `types.xsd` are the
Exchange Web Services (EWS) schema files published by Microsoft as part of the Exchange
Server Protocols Open Specifications (MS-OXWS* documents). `src/EwsGraphProxy.Soap/Generated/EwsGenerated.cs`
is generated from these files with `dotnet-svcutil`.

These files are © Microsoft Corporation. They are not covered by this project's MIT
license; they are included under the terms of Microsoft's Open Specifications intellectual
property notice and the Microsoft Open Specifications Promise, which permit their use for
implementing the described protocols. The only change is the `soap:address` placeholder
in `Services.wsdl`, which the proxy rewrites at runtime.

If you prefer to obtain them yourself, `scripts/fetch-ews-schemas.ps1` downloads them from
Exchange Online and `scripts/generate-ews-dtos.ps1` regenerates the C# DTOs.

Microsoft, Exchange, Exchange Online, Microsoft Graph and Dynamics 365 are trademarks of
the Microsoft group of companies. This project is not affiliated with or endorsed by Microsoft.
