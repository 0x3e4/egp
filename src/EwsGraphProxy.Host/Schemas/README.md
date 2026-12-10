# EWS Schema Files

Three files belong in this folder before `dotnet-svcutil` runs:

- `Services.wsdl`: the EWS service contract
- `messages.xsd`: request/response element schemas
- `types.xsd`: shared element/type schemas

The files are included in the repo, so the project builds without Exchange access. They come from Microsoft and are not covered by this project's MIT license, see [NOTICE.md](../../../NOTICE.md). You only need the sources below to obtain them again.

## Where the files come from

There are three sources, the most practical first.

### Option A: Exchange Online via app-only token (automated in the repo)

Works without an on-premises Exchange server, as long as EWS is still available in Exchange Online (Microsoft is retiring it); after that, switch to source B.

Script: `scripts/fetch-ews-schemas.ps1`. Uses the Entra app to get an app-only token for the `https://outlook.office365.com/.default` scope and downloads the three files.

It needs:
- the `MSAL.PS` module (`Install-Module MSAL.PS -Scope CurrentUser`)
- a client secret for the Entra app (the script prompts for it)
- at least the `Mail.Read` application permission on the app (tenant-wide admin consent)

Conditional Access policies on the app can block the download; app-only with the `.default` scope is usually allowed, the device code flow often is not.

### Option B: On-premises Exchange Server

If you have one, this is the authoritative source:

```
%ExchangeInstallPath%\ClientAccess\exchweb\ews\Services.wsdl
%ExchangeInstallPath%\ClientAccess\exchweb\ews\messages.xsd
%ExchangeInstallPath%\ClientAccess\exchweb\ews\types.xsd
```

Default install path: `C:\Program Files\Microsoft\Exchange Server\V15\ClientAccess\exchweb\ews\`.

### Option C: Browser

If you are signed in to an OWA session, you can open the three URLs directly in the browser and use `Save Page As…`:

```
https://outlook.office365.com/EWS/Services.wsdl
https://outlook.office365.com/EWS/messages.xsd
https://outlook.office365.com/EWS/types.xsd
```

The browser's session cookie handles authentication, but this way cannot be scripted.

## Appending the `<wsdl:service>` block

Microsoft ships `Services.wsdl` with only the service contract definitions and no `<wsdl:service>` block, so it has no concrete endpoint binding. `dotnet-svcutil` (and many other WSDL tools) need one, otherwise generation fails with "no service".

`fetch-ews-schemas.ps1` appends the matching block automatically:

```xml
    </wsdl:binding>
    <wsdl:service name="ExchangeServices">
        <wsdl:port name="ExchangeServicePort" binding="tns:ExchangeServiceBinding">
            <soap:address location="https://localhost/EWS/Exchange.asmx"/>
        </wsdl:port>
    </wsdl:service>
</wsdl:definitions>
```

The `soap:address` URL in the file is purely cosmetic; the proxy's `/EWS/Services.wsdl` endpoint (`Program.cs`) rewrites it at runtime to the request URL, so the same WSDL works in test (`egp-test.contoso.local`) and in prod (`egp.contoso.local` behind a reverse proxy) without editing the file.

## Regenerating the DTOs

If the WSDL changes (new Exchange build, custom operation added), regenerate the DTOs with the wrapper script:

```powershell
.\scripts\generate-ews-dtos.ps1
```

The script does three things:
1. Sets `$env:DOTNET_ROLL_FORWARD = 'Major'`: `dotnet-svcutil 8.0.0` targets .NET 9, which may not be installed; rolling forward to .NET 10 works.
2. Calls `dotnet-svcutil`:
   ```
   dotnet-svcutil src/EwsGraphProxy.Host/Schemas/Services.wsdl `
     --namespace "*,EwsGraphProxy.Soap.Generated" `
     --outputDir Generated --outputFile EwsGenerated.cs
   ```
3. The output goes to `src/EwsGraphProxy.Soap/Generated/EwsGenerated.cs` (~74k LOC, ~2.7 MB).

To install the tool the first time:

```powershell
dotnet tool install --global dotnet-svcutil
```

## How the code uses the generated types

`Contracts/IExchangeService.cs` defines only the 8 operations that Dynamics actually calls and references the request/response `MessageContract` types from the `EwsGraphProxy.Soap.Generated` namespace. The generated types carry WCF attributes (`[ServiceContract]`, `[MessageContract]`, `[MessageHeader]`, `[MessageBodyMember]`), which SoapCore processes directly with `SoapSerializer.XmlSerializer`, so no XML has to be read or written by hand.

The generated `ExchangeServicePortType` interface with its 70+ operations is not used, because all the unused operations would then need stubs. Our `IExchangeService` lives next to the generated DTOs and declares only the operations EGP implements.
