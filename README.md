# EwsGraphProxy: EWS-to-Graph SOAP proxy for Dynamics CE 9.x on-premises

EwsGraphProxy (EGP) exposes an EWS SOAP endpoint and translates incoming EWS requests into Microsoft Graph app-only calls against Exchange Online. Dynamics 365 CE 9.1 on-premises can use it unchanged as the target of an email server profile.

Other applications that only speak EWS can use it too, as long as they stick to the operations EGP implements (see [Using EGP with other EWS clients](#using-egp-with-other-ews-clients)).

## Status

All EWS operations that Dynamics server-side synchronization uses are wired end to end against a real tenant. Tested with Dynamics CE 9.1 on-premises: "Test & Enable Mailbox" succeeds for outgoing email, and mails composed in CRM, including large attachments, reach external recipients.

| Operation | Backend call |
|---|---|
| `FindFolder` | `GET /users/{u}/mailFolders/{name}` (soft error for tasks/contacts/calendar; Graph does not have these in the mailFolders namespace) |
| `FindItem` | `GET /mailFolders/{folder}/messages?$filter=receivedDateTime gt ...` |
| `GetItem` | `GET /messages/{id}?$expand=attachments` |
| `CreateItem` (all 3 dispositions) | `POST /sendMail` or `POST /messages`; falls back to `Message.From` if there is no impersonation header |
| `CreateFolder` | `POST /users/{u}/mailFolders/{parent}/childFolders` |
| `GetUserConfiguration` | Stub. There is no Graph equivalent, so EGP returns an empty `UserConfiguration` |
| `GetAttachment` | `GET /messages/{id}/attachments/{aid}` |
| `CreateAttachment` | `POST /messages/{id}/attachments`; from 3 MB via `createUploadSession` (up to 150 MB) |
| `SendItem` | `POST /messages/{id}/send` |
| `SyncFolderHierarchy` | `GET /mailFolders`, diffed against the last snapshot (stored via EF Core/SQLite or in memory) |

What is still missing before production use with real CRM mailboxes is listed under [Production hardening](#production-hardening-checklist-before-go-live).

### Fixes for Dynamics compatibility

The EWS Managed API, which the CRM asynchronous service uses to parse responses, is strict, and SoapCore's defaults do not satisfy it. [`PrependXmlDeclarationMiddleware.cs`](src/EwsGraphProxy.Soap/Middleware/PrependXmlDeclarationMiddleware.cs) makes two corrections:

1. It prepends the `<?xml version="1.0" encoding="utf-8"?>` declaration. Without it the EWS Managed API throws `expected XmlDeclaration`.
2. It rewrites the `<ServerVersionInfo>` header with a regex into the attribute form the EWS spec defines (`MajorVersion="15" MinorVersion="0" MajorBuildNumber="1497" MinorBuildNumber="32" Version="V2_53"`). SoapCore always serializes SOAP headers with the DataContractSerializer, whatever body serializer is configured, so the values end up as child elements in the wrong namespace and `ExchangeServerInfo.Parse` throws `InvalidCastException`.

## Project structure

```
EwsGraphProxy/
├── EwsGraphProxy.sln
├── Directory.Build.props          # shared build settings (net10.0, nullable)
├── NuGet.config                   # project-local nuget.org source
├── Dockerfile                     # multi-stage build, see the Docker section
├── docker-compose.yml.example     # template: test + prod as two services (egp-test, egp-prod) from one checkout
├── .env.example                   # template for .env (secrets, PFX passwords)
├── src/
│   ├── EwsGraphProxy.Core/        # config, models, abstractions, in-memory state
│   ├── EwsGraphProxy.Graph/       # Microsoft Graph backend
│   ├── EwsGraphProxy.Soap/        # SoapCore endpoint + 8 handlers + generated DTOs
│   └── EwsGraphProxy.Host/        # ASP.NET Core entry point + appsettings + schemas
├── tests/
│   └── EwsGraphProxy.Tests/       # xunit + FluentAssertions
├── samples/                       # XML bodies per operation
├── scripts/                       # PowerShell scripts (tests, certificates, mailbox access,
│                                  #   fetch-ews-schemas.ps1, generate-ews-dtos.ps1)
└── docs/
    └── Architecture.md            # architecture details, mapping tables, limits
```

### Layer model

```
┌─────────────────────────────────────────────────────────┐
│ Dynamics CRM Async Service (on-premises)                │
│   └─→ HTTPS SOAP /EWS/Exchange.asmx                     │
└─────────────────────────────────────────────────────────┘
                       ↓
┌─────────────────────────────────────────────────────────┐
│ EwsGraphProxy.Host (ASP.NET Core 10 + Kestrel)          │
│  ├─ Serilog request logging                             │
│  ├─ TLS cert by thumbprint from LocalMachine\My         │
│  ├─ /EWS/Exchange.asmx → SoapCore endpoint              │
│  └─ /EWS/Services.wsdl → dynamic soap:address           │
└─────────────────────────────────────────────────────────┘
                       ↓
┌─────────────────────────────────────────────────────────┐
│ EwsGraphProxy.Soap                                      │
│  ├─ EwsHeaderInspector  (extracts PrimarySmtpAddress)   │
│  ├─ IExchangeService    (8-operation contract)          │
│  ├─ ExchangeService     (handler implementations)       │
│  └─ Generated/EwsGenerated.cs (~74k LOC svcutil)        │
└─────────────────────────────────────────────────────────┘
                       ↓ (IMailBackend interface)
┌─────────────────────────────────────────────────────────┐
│ EwsGraphProxy.Graph                                     │
│  ├─ GraphClientFactory  (cert/secret + MSAL token cache)│
│  ├─ GraphMailBackend    (IMailBackend impl)             │
│  └─ GraphIdTranslator   (passthrough, see note)         │
└─────────────────────────────────────────────────────────┘
                       ↓
┌─────────────────────────────────────────────────────────┐
│ Microsoft Graph v1.0 (Exchange Online)                  │
│   App-only auth: Mail.ReadWrite + Mail.Send             │
│   Scoped via RBAC for Applications                      │
└─────────────────────────────────────────────────────────┘
```

## Quickstart

### Prerequisites

- .NET 10.0 Runtime and ASP.NET Core 10.0 Runtime on the host (`dotnet --list-runtimes` must show `Microsoft.NETCore.App 10.0.x` and `Microsoft.AspNetCore.App 10.0.x`).
- .NET SDK 10 to build (`dotnet --version` shows `10.0.x`).
- A Windows host for the TLS cert in `LocalMachine\My`. Linux works too if you switch `appsettings.json` to a cert file path, or use [Docker](#docker).
- Tenant admin rights for the Entra app, and the Exchange Online PowerShell module to restrict mailbox access.

Packages, the SDK and Docker images are only updated to versions that have been out for at least 7 days. The current state and the deliberate pins are in [docs/Architecture.md](docs/Architecture.md#runtime--dependencies).

### Step 1: Unpack and build

```powershell
cd EwsGraphProxy
dotnet restore
dotnet build
```

If `dotnet restore` fails with `NU1100: Unable to resolve`, a NuGet source is missing. The bundled `NuGet.config` declares `nuget.org`; adjust it if a global config overrides it.

### Step 2: Entra ID app registration

In the Azure portal, go to Entra ID → App registrations → New registration:

1. Name: e.g. `EwsGraphProxy`
2. Supported account types: Single tenant
3. Redirect URI: empty (app-only)
4. Note the Application (client) ID and the Directory (tenant) ID.

Under API permissions → Add permission → Microsoft Graph → Application permissions, add `Mail.ReadWrite` and `Mail.Send` and grant admin consent. You only need these until RBAC for Applications is set up in step 4; remove them again after that.

Under Certificates & secrets, upload a public-key certificate (recommended, see step 3). For development, a client secret works too.

### Step 3: Graph auth certificate (recommended)

PowerShell (admin):

```powershell
$cert = New-SelfSignedCertificate -Subject "CN=EwsGraphProxy-Graph" `
    -CertStoreLocation "Cert:\LocalMachine\My" `
    -KeyExportPolicy Exportable -KeySpec Signature `
    -KeyLength 2048 -KeyAlgorithm RSA -HashAlgorithm SHA256
$cert.Thumbprint            # put into user secrets (step 7)

# .cer to upload in Entra:
Export-Certificate -Cert $cert -FilePath EwsGraphProxy-Graph.cer
```

### Step 4: Restrict mailbox access with RBAC for Applications

Do not skip this step. Without it the proxy can read and write every mailbox in the tenant.

Run [scripts/setup-mailbox-scope.ps1](scripts/setup-mailbox-scope.ps1) once per environment (test and prod, each with its own Entra app) as Exchange admin; it is idempotent. It creates a management scope on a group containing the CRM mailboxes, assigns `Application Mail.ReadWrite` and `Application Mail.Send` to it, and checks one allowed and one denied mailbox:

```powershell
./scripts/setup-mailbox-scope.ps1 -Name EGP-Prod `
    -AppId <CLIENT-ID> -ServicePrincipalObjectId <ENTERPRISE-APP-OBJECT-ID> `
    -GroupIdentity crm-mailboxes-prod@contoso.com `
    -AllowedMailbox <crm-mailbox@contoso.com> -DeniedMailbox <other-mailbox@contoso.com>
```

Then remove all application permissions on mail from the app registration under API permissions: `Mail.Read`, `Mail.ReadWrite` and `Mail.Send`. Even `Mail.Read` alone opens every mailbox for reading. Ideally the list ends up empty, since EGP does not use delegated permissions either. Entra permissions apply tenant-wide on top of the scope, so as long as they exist the scope has no effect.

Group members must be direct members; nested and dynamic groups are not resolved. To select mailboxes by attribute instead of `-GroupIdentity`, use `-RecipientFilter "CustomAttribute10 -eq 'EGP-Test'"`, which allows every mailbox with that attribute value (`Set-Mailbox <mailbox> -CustomAttribute10 EGP-Test`). `-AllowedMailbox` and `-DeniedMailbox` are optional sample mailboxes for the check. Changes take 30 minutes to 2 hours to apply.

To verify the scope, temporarily set `Proxy__Health__ProbeMailbox` to a mailbox outside the group and restart the proxy. The health line must show `Unhealthy … Graph 403`. If it shows `Healthy`, the app still has tenant-wide Entra permissions.

<details><summary>Legacy: Application Access Policy (superseded by RBAC for Applications)</summary>

```powershell
Connect-ExchangeOnline

# Fill a security group with the CRM mailboxes
New-DistributionGroup -Name "CRM-EWS-Proxy-Mailboxes" -Type "Security"
# ...add members...

New-ApplicationAccessPolicy `
    -AppId "<APPLICATION-CLIENT-ID>" `
    -PolicyScopeGroupId "CRM-EWS-Proxy-Mailboxes@contoso.com" `
    -AccessRight RestrictAccess `
    -Description "EwsGraphProxy may only access CRM user mailboxes"

# Verify:
Test-ApplicationAccessPolicy -Identity "user@contoso.com" -AppId "<CLIENT-ID>"   # Granted
Test-ApplicationAccessPolicy -Identity "ceo@contoso.com"  -AppId "<CLIENT-ID>"   # Denied
```

</details>

### Step 5: EWS schemas and DTOs

Microsoft's EWS WSDL/XSD files are already included under `src/EwsGraphProxy.Host/Schemas/` (origin and license: see [NOTICE.md](NOTICE.md)). You only need this step to obtain them again. `fetch-ews-schemas.ps1` downloads them from Exchange Online with an app-only token:

```powershell
.\scripts\fetch-ews-schemas.ps1 -TenantId <TENANT-ID> -ClientId <CLIENT-ID>   # requires the MSAL.PS module; prompts for the client secret
```

It writes the three files to `src/EwsGraphProxy.Host/Schemas/` and appends the `<wsdl:service>` block that Microsoft's WSDL lacks.

If the WSDL changes, regenerate the DTOs. The generated `EwsGenerated.cs` is already included, so this is not needed otherwise:

```powershell
.\scripts\generate-ews-dtos.ps1
```

Details are in [src/EwsGraphProxy.Host/Schemas/README.md](src/EwsGraphProxy.Host/Schemas/README.md).

### Step 6: TLS certificate for Kestrel

The HTTPS binding needs its own certificate, separate from the Graph auth cert:

```powershell
$tls = New-SelfSignedCertificate -Subject "CN=egp-test.contoso.local" `
    -CertStoreLocation "Cert:\LocalMachine\My" `
    -KeyAlgorithm RSA -KeyLength 2048 -HashAlgorithm SHA256 `
    -NotAfter (Get-Date).AddYears(2) `
    -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.1")   # Server Auth EKU
$tls.Thumbprint                                              # into appsettings.json
```

Enter the thumbprint under `Tls:Thumbprint` in `src/EwsGraphProxy.Host/appsettings.json`. `Program.cs` loads the certificate directly from the store at startup, which is more reliable than Kestrel's subject lookup in JSON.

For production, use a certificate signed by your enterprise CA so Dynamics does not have to skip TLS validation with a `ServicePointManager` override.

### Step 7: Configuration (user secrets)

```powershell
cd src/EwsGraphProxy.Host
dotnet user-secrets set "Proxy:Graph:TenantId"                    "<TENANT-GUID>"
dotnet user-secrets set "Proxy:Graph:ClientId"                    "<APP-CLIENT-ID>"
dotnet user-secrets set "Proxy:Graph:ClientCertificateThumbprint" "<GRAPH-CERT-THUMBPRINT>"
# Alternatively, dev only:
dotnet user-secrets set "Proxy:Graph:ClientSecret" "<SECRET>"
```

### Step 8: Run

The proxy binds to port 443, a privileged port below 1024, so it must run as Administrator. Create a firewall rule once:

```powershell
# Elevated PowerShell:
New-NetFirewallRule -DisplayName "EwsGraphProxy HTTPS" `
                    -Direction Inbound -Protocol TCP -LocalPort 443 `
                    -Action Allow -Profile Any
```

Then:
```powershell
cd src/EwsGraphProxy.Host
dotnet run
```

Expected:

```
[INF] Now listening on: http://0.0.0.0:8080
[INF] Now listening on: https://0.0.0.0:443
```

If the log shows `localhost` instead of `0.0.0.0:443`, `Properties/launchSettings.json` and `appsettings.Development.json` override the bindings. Both must be set to `0.0.0.0`, as they are in the repo.

If you get `Failed to bind to address https://0.0.0.0:443`, either the shell is not elevated or another service holds port 443 (`Get-NetTCPConnection -State Listen -LocalPort 443 | Select OwningProcess`).

Smoke test:
```powershell
curl -k https://localhost/
curl -k https://localhost/health
curl -k https://localhost/EWS/Services.wsdl     # rewritten soap:address
```

### Step 9: End-to-end test with scripts/

The scripts in `scripts/` send the SOAP calls with `Invoke-WebRequest`, handle certificate trust and print error bodies:

```powershell
.\scripts\test-finditem.ps1            # lists the inbox (with date restriction)
.\scripts\test-getitem.ps1             # full message with body, headers, recipients
.\scripts\test-createitem.ps1          # sends a real mail (SendAndSaveCopy)
.\scripts\test-findfolder.ps1          # inbox folder properties
.\scripts\test-syncfolderhierarchy.ps1 # all folders as Create + SyncState
.\scripts\test-getattachment.ps1       # insert an AttachmentId from GetItem manually
.\scripts\test-senditem.ps1            # insert a draft id manually
```

The sample XMLs in `samples/` use the example mailbox `alice@contoso.com`. Before use, change it to a real mailbox inside the RBAC scope, and set `$ProxyBaseUrl` in `scripts/_common.ps1`.

### Step 10: Tests

```powershell
dotnet test
```

## Connecting Dynamics CRM

After a successful smoke test:

1. Make the CRM server trust the proxy certificate. A certificate from your internal enterprise CA is trusted automatically if the CA's root certificate is in the computer store of the server running the Asynchronous Processing Service; the service does not use the user store. A self-signed test certificate must be imported there:
   ```powershell
   # On the proxy host: export the public-key certificate
   Export-Certificate -Cert Cert:\LocalMachine\My\<THUMBPRINT> -FilePath C:\temp\proxy-tls.cer
   # On the CRM server: import it
   Import-Certificate -FilePath C:\temp\proxy-tls.cer -CertStoreLocation Cert:\LocalMachine\Root
   ```

2. Test DNS and the firewall from the CRM server:
   ```powershell
   Test-NetConnection egp-test.contoso.local -Port 18443      # prod: egp.contoso.local -Port 19443
   Invoke-WebRequest https://egp-test.contoso.local:18443/health -UseBasicParsing
   ```

3. Create an email server profile under Settings → Email Configuration → Email Server Profiles → New → Exchange Server. Example for a prod instance at `egp.contoso.local` on host port `19443`, tested with Dynamics CE 9.1 on-premises:

   | Field | Value | Note |
   |---|---|---|
   | Name | `EWS Graph Proxy - Production` | any name |
   | Server Type | Exchange Server | |
   | Auto Discover Server Location | No | EGP has no Autodiscover endpoint |
   | Incoming Server Location | `https://egp.contoso.local:19443/EWS/Exchange.asmx` | test: `https://egp-test.contoso.local:18443/EWS/Exchange.asmx` |
   | Outgoing Server Location | same as incoming | |
   | Authenticate Using | Windows Integrated Authentication | "Credentials Specified by a User" works too, see below |
   | Use Same Settings for Outgoing | Yes | |
   | Advanced → Incoming Port / Outgoing Port | `19443` | must be the port from the URL, see below |
   | Advanced → Use SSL for Incoming / Outgoing Connection | Yes | |
   | Advanced → Incoming / Outgoing Authentication Protocol | NTLM | the tested setting, see below |

   If the port under Advanced is missing, Dynamics connects to `443` despite the port in the URL and reaches a different service on the host. The symptom is `Could not establish trust relationship for the SSL/TLS secure channel`, even though the certificate is valid in the browser.

   EGP does not check the credentials Dynamics sends (`IncomingAuth:Mode=None`) and never answers with an authentication challenge (HTTP 401), so the authentication method and protocol make no difference to EGP. Dynamics still requires values in these fields; NTLM with Windows Integrated Authentication is the combination this setup was tested with. Access is controlled by `Proxy:IncomingAuth:AllowedIpRanges` and the firewall.

4. Configure the mailbox record (Mailboxes → open the user mailbox):

   | Field | Value |
   |---|---|
   | Server Profile | the profile created above |
   | Incoming Email | Server-Side Synchronization or Email Router |
   | Outgoing Email | Server-Side Synchronization or Email Router |
   | Appointments, Contacts, and Tasks | None (Graph has no mailFolders mapping for these; the Outlook client handles them better) |

5. Approve Email, then Test & Enable Mailbox. The proxy log then shows, in order:
   - `FindFolder` for inbox and tasks (tasks fails with `ErrorFolderNotFound`, which is expected)
   - `CreateFolder` for the CRM tracking folders
   - `CreateItem` for the "mailbox connected" welcome mail
   - `GetUserConfiguration` for `CategoryList` and similar
   - then `FindItem` for inbox polling about every 5 minutes

6. Switch further mailboxes only after the first one shows a green status, and restrict mailbox access first (step 4). Otherwise the app can see every mailbox in the tenant.

### Which CRM mails go through EGP?

Only mails sent by server-side synchronization. The sending mailbox is the one in the From field of the email activity, regardless of who created or distributed it. The mail goes through the proxy only if that mailbox uses server-side synchronization with the EGP profile.

Campaigns with the channel "Email via Mail Merge" never go through EGP. Word creates the mails on the user's PC and Outlook sends them directly to Exchange Online; CRM only supplies the recipient data. Nothing shows up in the EGP log, whatever profile the mailbox has. Outlook must be installed on the PC and set up as the default mail client, and if Outlook is closed, the mails can sit in the outbox until it is opened. EGP's send limits, test mode and logging do not apply. The EWS retirement does not affect mail merge, because Outlook does not send via EWS.

To send a campaign through EGP, choose the channel "Email" in the campaign activity and write the text as a CRM email template (Settings → Templates → Email Templates: HTML, placeholders, fixed attachments). Distributing the activity then creates one email activity per recipient, and server-side synchronization sends each one through EGP. You get less layout freedom than in Word and no per-recipient attachments. The per-sender-mailbox send limits apply here too (defaults: 20 mails/min, 1,000 recipients/hour, 5,000/day, see `Proxy:SendLimit`); Dynamics sends anything above them later on its own.

To check how a campaign was sent, look at the Channel field under Campaign → Campaign Activities, and search Advanced Find for email activities with the campaign subject. If there are none, the mails were sent outside of CRM.

## Using EGP with other EWS clients

EGP is built for Dynamics server-side synchronization, but any application that talks EWS can use it if it stays within what EGP implements. Tools that only fetch and send mail from a mailbox (mail-to-ticket, scan-to-mail, notification senders) usually fit. Tools that move, delete or flag mails, work with calendars, or rely on push notifications need EGP to be extended first.

### Compatibility checklist

| Requirement | Why |
|---|---|
| A fixed EWS URL can be configured (Autodiscover can be turned off) | EGP has no Autodiscover endpoint. |
| The client sends an `ExchangeImpersonation` header with `<t:PrimarySmtpAddress>` on every request | This is the only way EGP learns which mailbox to use. Without it every operation fails, except `CreateItem` with a sender in the body (falls back to `From`/`Sender`) and `CreateAttachment`/`SendItem` on an item created moments earlier. The `SmtpAddress`, `PrincipalName` and `SID` variants of the header are not recognized. |
| The client only uses the operations listed below | Any other SOAPAction is not routed and returns a SOAP fault. |
| `FindItem` filters only by received date | The restriction parser understands `IsGreaterThan` on `item:DateTimeReceived` (also inside `And`). Other conditions are ignored, so the client may get more items than it asked for. |
| The client can work without real authentication | EGP does not validate credentials. Restrict callers with `Proxy:IncomingAuth:AllowedIpRanges` and the firewall. A client that used to authenticate as a specific user now reaches every mailbox in the RBAC scope through the impersonation header. |
| The target mailboxes are inside the RBAC scope of the EGP app | Otherwise Graph returns 403, which EGP passes on as `ErrorAccessDenied`. |

Implemented operations: `FindFolder`, `FindItem`, `GetItem`, `GetAttachment`, `CreateItem` (SaveOnly / SendOnly / SendAndSaveCopy), `CreateAttachment`, `SendItem`, `SyncFolderHierarchy`, `CreateFolder`, `GetUserConfiguration` (stub).

Operations clients often need that are not implemented: `UpdateItem` (e.g. mark as read), `MoveItem`, `DeleteItem`, `GetFolder`, `SyncFolderItems`, `ResolveNames`, `Subscribe`/`GetEvents`/streaming notifications, calendar and contact operations, Autodiscover.

### Example request

This is the minimal request EGP expects. The header is what matters; [`samples/`](samples/) has complete samples for every operation.

```xml
<soap:Envelope xmlns:soap="http://schemas.xmlsoap.org/soap/envelope/"
               xmlns:t="http://schemas.microsoft.com/exchange/services/2006/types"
               xmlns:m="http://schemas.microsoft.com/exchange/services/2006/messages">
  <soap:Header>
    <t:RequestServerVersion Version="Exchange2013"/>
    <t:ExchangeImpersonation>
      <t:ConnectingSID>
        <t:PrimarySmtpAddress>alice@contoso.com</t:PrimarySmtpAddress>
      </t:ConnectingSID>
    </t:ExchangeImpersonation>
  </soap:Header>
  <soap:Body>
    <m:FindItem Traversal="Shallow">
      <m:ItemShape><t:BaseShape>IdOnly</t:BaseShape></m:ItemShape>
      <m:IndexedPageItemView MaxEntriesReturned="50" Offset="0" BasePoint="Beginning"/>
      <m:ParentFolderIds><t:DistinguishedFolderId Id="inbox"/></m:ParentFolderIds>
    </m:FindItem>
  </soap:Body>
</soap:Envelope>
```

Send it as `POST https://egp.contoso.local:19443/EWS/Exchange.asmx` with `Content-Type: text/xml; charset=utf-8` and `SOAPAction: "http://schemas.microsoft.com/exchange/services/2006/messages/FindItem"`. The `scripts/test-*.ps1` scripts do exactly this.

### Trying a client

1. Point the client at the test instance with `Proxy:TestMode:Enabled=true`, so nothing reaches real recipients.
2. Run its normal workflow and watch the log. Each request with an impersonation header is logged as `Request … action … mailbox …`; requests without that line are missing the header. For more detail, set `Serilog__MinimumLevel__Default=Debug` temporarily, and `has no ExchangeImpersonation header` shows up explicitly. Also look for SOAP faults and `Target mailbox not resolved`.
3. If an operation is missing, add it as described below.

### Adding an operation

1. Add the operation to [`IExchangeService`](src/EwsGraphProxy.Soap/Contracts/IExchangeService.cs) with its SOAPAction, using the generated request/response types from `EwsGraphProxy.Soap.Generated`.
2. Implement it in [`ExchangeService`](src/EwsGraphProxy.Soap/Services/ExchangeService.cs) (mailbox via `Mailbox`/`ResolveMailbox`, errors via `EwsErrorMapper`).
3. Add the Graph call to `IMailBackend` and [`GraphMailBackend`](src/EwsGraphProxy.Graph/GraphMailBackend.cs). For example, `UpdateMessageAsync` (IsRead) already exists for `UpdateItem`.
4. Add a sample to `samples/` and a test.

Pull requests are welcome.

## Logging

Each operation logs one line, followed by indented lines with the details.

CRM mails arrive in three calls: `CreateItem` (a draft with subject and body, where `attachments` is almost always 0), one `CreateAttachment` per file, then `SendItem`. The final `Sent mail` line summarizes the mail. `bodyLen` counts only the characters of the body text, not the attachments.

```
[INF] CreateItem for alice@contoso.com disposition=SaveOnly items=1
[INF]   → subject="Quote" from=alice@contoso.com to=customer@example.com cc=0 bcc=0 bodyType=HTML bodyLen=234 attachments=0
[INF] CreateAttachment for alice@contoso.com parent=AAkALg... count=1
[INF]   → name="plan.pdf" type="application/pdf" size=14513 KB
[INF] Attachment of 14860881 bytes for alice@contoso.com: uploading via upload session
[INF] Attachment of 14860881 bytes for alice@contoso.com: upload session completed in 3120 ms
[INF]   → attached 14513 KB in 3150 ms
[INF] Sent mail for alice@contoso.com subject="Quote" to=customer@example.com cc=0 bcc=0 attachments=1 attachmentSize=14513 KB

[INF] FindItem for alice@contoso.com folder=inbox maxResults=50 receivedAfter=...
[INF] Graph returned 3 messages for FindItem
[INF]   → 2026-06-02T10:38:11Z from=it@contoso.com subject="Re: ..."

[INF] GetItem for alice@contoso.com ids=1
[INF]   → fetched subject="..." from=... received=... attachments=2

[INF] CreateFolder for alice@contoso.com parent=msgfolderroot folders=1
[INF]   → name="Dynamics 365 Tracked" class=IPF.Note
```

Logs are written to `src/EwsGraphProxy.Host/logs/ewsproxy-YYYYMMDD.log`, rotated daily and kept for 14 days.

`Proxy:LogPrivacy` controls which mail data ends up in the log. Subject (including attachment file names), sender and recipients can each be turned off; disabled fields appear as `<redacted>`. Mail content is never logged. To log recipients only:

```ini
Proxy__LogPrivacy__LogSubject=false
Proxy__LogPrivacy__LogSender=false
Proxy__LogPrivacy__LogRecipients=true
```

### Health status in the log

Every `Proxy:Health:IntervalSeconds` (default 60) the proxy writes a line with the Graph status:

```
[INF] EGP health Healthy check=graph durationMs=85 token ok, mailbox crm@contoso.com reachable in 85ms
[ERR] EGP health Unhealthy check=graph durationMs=41 AuthenticationFailedException: ... AADSTS700027: ...
```

The check covers token acquisition (tenant, app, certificate) and, if `Proxy:Health:ProbeMailbox` is set, read access to that mailbox, which also tests the RBAC scope. In Graylog, `HealthStatus` and `HealthCheck` are separate fields you can alert on. `GET /health/graph` returns the same result (200/503, text). `/health` stays a plain liveness probe for the Docker `HEALTHCHECK`.

## Configuration reference

`appsettings.json` section `Proxy`, plus `Tls` and `Graylog` as separate top-level sections next to it:

| Path | Default | Meaning |
|---|---|---|
| `Graph:TenantId` | `""` | Entra tenant GUID |
| `Graph:ClientId` | `""` | App registration client ID |
| `Graph:ClientCertificateThumbprint` | `null` | Preferred auth on Windows hosts; cert in CurrentUser\My or LocalMachine\My |
| `Graph:ClientCertificatePath` | `null` | PFX file path, for containers without a Windows cert store. Takes precedence over `ClientCertificateThumbprint` if both are set. |
| `Graph:ClientCertificatePassword` | `null` | Password for `ClientCertificatePath` if the PFX is encrypted |
| `Graph:ClientSecret` | `null` | Dev only; put it in user secrets, not appsettings |
| `Graph:GraphBaseUrl` | `https://graph.microsoft.com/v1.0` | Change only for sovereign clouds |
| `Graph:Authority` | `https://login.microsoftonline.com` | Change only for sovereign clouds |
| `IncomingAuth:Mode` | `"None"` | `None` \| `Bearer` (not implemented yet) |
| `IncomingAuth:AllowedAppIds` | `[]` | Expected `appid` claims for bearer mode |
| `IncomingAuth:AllowedIpRanges` | `""` | Who may call the proxy: IPs, CIDR ranges or host names, comma-separated (e.g. `10.1.2.3,10.1.5.0/24,crm-async01.contoso.local`). Empty means no restriction (warning at startup). Host names are re-resolved every 10 minutes. Other clients get 403 and a warning with their IP in the log. `/health*` is always reachable. Invalid entries prevent startup. |
| `Behavior:UseSendMailFastPath` | `true` | CreateItem(SendAndSaveCopy) without attachments goes through `/sendMail` (1 round trip) |
| `Behavior:SaveToSentItems` | `true` | sendMail body flag |
| `Behavior:IdTranslationCacheMinutes` | `60` | Currently unused, because the translator is passthrough |
| `Persistence:ConnectionString` | `"Data Source=ewsproxy.db"` | SQLite by default; empty means in-memory; another provider needs its csproj package and a `UseXxx` override |
| `Tls:Thumbprint` | - | Kestrel TLS cert in LocalMachine\My (Windows host) |
| `Tls:Store` | `"My"` | Store name |
| `Tls:Location` | `"LocalMachine"` | Store location |
| `Tls:PfxPath` | - | PFX file path for containers. Takes precedence over `Tls:Thumbprint` if both are set. |
| `Tls:PfxPassword` | - | Password for `Tls:PfxPath` if the PFX is encrypted |
| `TestMode:Enabled` | `false` | If `true`, every outgoing mail (`CreateItem` Send*, `SendItem`) is redirected to `TestMode:RedirectMailbox`. See [Test mode](#test-mode-mail-redirect-for-testing). |
| `TestMode:RedirectMailbox` | `null` | Target mailbox for redirected mails. Required if `Enabled=true`; otherwise the proxy refuses to start. |
| `Graylog:Enabled` | `false` | If `true`, an additional Serilog sink sends all logs via GELF/UDP to `Graylog:Host`. Off for local/dev runs; enable it in `.env` for Docker. |
| `Graylog:Host` | `"graylog.contoso.local"` (example) | GELF endpoint host name or IP. Required if `Enabled=true`; otherwise the proxy refuses to start. |
| `Graylog:Port` | `12201` | GELF UDP port |
| `LogPrivacy:LogSubject` | `true` | Subject and attachment file names in logs |
| `LogPrivacy:LogSender` | `true` | Sender in logs |
| `LogPrivacy:LogRecipients` | `true` | Recipients (To) in logs |
| `RateLimit:Enabled` | `true` | Throttling of Graph calls per mailbox (both values below) |
| `RateLimit:MaxConcurrentPerMailbox` | `4` | Concurrent Graph calls per mailbox (Graph limit: 4); further calls wait |
| `RateLimit:RequestsPerWindow` | `9000` | Graph calls per mailbox per window (Graph limit: 10,000/10 min). Above that, the EWS call fails immediately and Dynamics retries in its next cycle. |
| `RateLimit:WindowSeconds` | `600` | Window length (sliding) |
| `Health:ProbeMailbox` | `null` | Mailbox for the read check in the health probe (must be inside the RBAC scope); empty means token check only |
| `Health:IntervalSeconds` | `60` | Interval for the `EGP health` log line; `0` turns it off |
| `SendLimit:Enabled` | `true` | Send limits per sender mailbox (values below). Above them EGP answers `ErrorServerBusy` and Dynamics sends later. |
| `SendLimit:MessagesPerMinute` | `20` | Mails per mailbox per minute (Exchange: 30) |
| `SendLimit:RecipientsPerHour` | `1000` | Recipients (To+Cc+Bcc) per mailbox per hour (outbound policy: 2,000) |
| `SendLimit:RecipientsPerDay` | `5000` | Recipients per mailbox in 24 hours (Exchange: 10,000) |
| `SendLimit:TotalRecipientsPerHour` | `0` | Recipients per hour across all mailboxes of this instance; `0` turns it off |

## Behavior during outages (Exchange Online, Graph, EGP)

EGP has no mail queue of its own; Dynamics is the queue. EGP reports errors the way a real Exchange server would (`Soap/Services/EwsErrorMapper.cs`), so server-side synchronization reacts as it would with Exchange:

| Cause | EWS response to Dynamics | Effect in Dynamics |
|---|---|---|
| Graph/Exchange Online unreachable, 5xx, timeout | `ErrorServerBusy` | waits and retries; outgoing mails stay in Pending Send |
| Throttling: Graph 429, Exchange send limit (30 mails/min per mailbox), EGP's own throttling | `ErrorServerBusy` | as above |
| Token cannot be acquired (login.microsoftonline.com down, certificate expired) | `ErrorServerBusy` | as above; affects all mailboxes and shows up in the health log and monitoring |
| Mailbox not in the RBAC scope (403) | `ErrorAccessDenied` | mailbox error in Dynamics; add the mailbox to the group |
| Mailbox full | `ErrorQuotaExceeded` | permanent error for this mailbox |
| Anything else | `ErrorInternalServerError` | unchanged |

Transient errors appear in the log as a warning (`… (transient, Dynamics will retry): …`) without a stack trace. After an outage the held-back mails go out on their own. Only mails that Dynamics has marked as Failed need to be resent from Dynamics.

EGP deliberately has no SMTP fallback. Mails sent through an external relay are missing from Sent Items, can go out twice on timeouts, and bypass Exchange transport rules, DLP and journaling; a relay would also give EGP a way to send on behalf of any CRM user. If you need an emergency fallback, set it up in Dynamics: a second email server profile with POP3/SMTP to the relay, switched over manually for outgoing mail.

Exchange Online limits each mailbox through the license and the outbound spam policy: 30 messages/min, 10,000 recipients/day, and 2,000 recipients/hour (external or internal) under the outbound policy. Exceeding the hourly outbound-policy limit can, depending on the policy action, block the mailbox from sending. You then have to release it in the Defender portal under *Restricted entities*.

EGP therefore keeps its own count (`Proxy:SendLimit`, `Graph/MailboxSendLimiter.cs`) and holds mails back at its own, lower limits by answering `ErrorServerBusy`, so Dynamics sends them later. It counts per sender mailbox after any test-mode redirect, i.e. what actually reaches Exchange. A single mail with more recipients than a limit allows is rejected permanently (`ErrorExceededMaxRecipientLimit`) instead of being retried forever.

A mailbox's Exchange quota is shared by the person's own Outlook, the prod instance and the test instance. Even in test mode, the test instance sends from the real mailboxes. EGP only sees what it sends itself, and each instance has its own counters. Recommended values:

| | Test | Prod |
|---|---|---|
| `MessagesPerMinute` | `3` | `20` |
| `RecipientsPerHour` | `20` | `1000` |
| `RecipientsPerDay` | `50` | `5000` |
| `TotalRecipientsPerHour` | `60` | `0` (off) |

With these values, test uses at most 1 % of a mailbox's hourly quota and prod at most half, which leaves the rest for Outlook. EGP logs the active values at startup (`Send limits per mailbox: …`) and logs each hit as the warning `Send limit reached for …`.

## Test mode: mail redirect for testing

Before you switch a real CRM mailbox to production, run the complete send path (Dynamics → proxy → Graph → delivery) once without any mail reaching a real customer. `Proxy:TestMode` does this:

```json
"Proxy": {
  "TestMode": {
    "Enabled": true,
    "RedirectMailbox": "test@contoso.com"
  }
}
```

With `Enabled=true`, every outgoing mail goes only to `RedirectMailbox` instead of the real To/Cc/Bcc recipients. That covers `CreateItem` with disposition `SendOnly`/`SendAndSaveCopy`, and `SendItem` on a draft created earlier with `SaveOnly`. The subject gets the original recipients added (`[TEST → customer@example.com, cc:sales@contoso.com] Quote no. 4711`), so redirected mails can still be told apart in the test mailbox. Body, attachments and sender stay unchanged and only the recipient fields are replaced, so the test runs through the whole pipeline (formatting, attachments, auth).

Each redirect is logged as a `Warning` (`TestMode active: redirecting mail ...`), and while the mode is active the proxy also logs a warning at startup. If `Enabled=true` is set without `RedirectMailbox`, the proxy refuses to start, so nobody runs a half-configured test mode against a production mailbox by accident.

Set `TestMode:Enabled` back to `false` (the default) before go-live. There is deliberately no per-request switch: the mode can only be set through configuration or environment variables, so nobody can turn it on from outside with a header.

## Docker

The proxy runs as a Linux container. Two things differ from running on a Windows host (steps 3 and 6 above): the TLS cert and the Graph auth cert come as PFX files instead of from the Windows cert store, and Kestrel binds internally to the unprivileged ports 8080/8443 instead of 443.

### Prerequisites

1. The EWS schemas are in `src/EwsGraphProxy.Host/Schemas/` (included in the repo, see step 5). The Docker build copies `src/EwsGraphProxy.Host/Schemas/*.wsdl`/`*.xsd` from disk, not from an external source.
2. Export both certificates as PFX on a machine that already has them in the Windows cert store, e.g. a previous Windows host:
   ```powershell
   Export-PfxCertificate -Cert Cert:\LocalMachine\My\<TLS-THUMBPRINT> `
       -FilePath .\certs\tls.pfx -Password (Read-Host -AsSecureString)
   Export-PfxCertificate -Cert Cert:\LocalMachine\My\<GRAPH-CERT-THUMBPRINT> `
       -FilePath .\certs\graph-auth.pfx -Password (Read-Host -AsSecureString)
   ```
3. For a new environment (e.g. prod), create the Graph auth cert directly on the Docker host instead of copying one, so the private key never leaves the host:
   ```bash
   cd EwsGraphProxy && mkdir -p prod/certs && cd prod/certs
   openssl req -x509 -newkey rsa:2048 -sha256 -days 730 -nodes \
     -keyout graph-auth.key -out graph-auth.cer -subj "/CN=EwsGraphProxy-Graph-Prod"
   openssl pkcs12 -export -inkey graph-auth.key -in graph-auth.cer -out graph-auth.pfx   # prompts for the PFX password → .env.production
   shred -u graph-auth.key && chmod 640 graph-auth.pfx && sudo chown root:5678 graph-auth.pfx
   ```
   Upload `graph-auth.cer` (public key only) to the Entra app under Certificates & secrets → Upload certificate, then delete it from the host. `.cer`, `.pfx` and `.key` files are gitignored; never commit them.

### Build & run

One checkout runs test and prod as two services of one compose file (`egp-test`, `egp-prod`). Each instance has its own `.env` file, its own `data/`, `logs/` and `certs/` under `./test` or `./prod`, its own host port (test `18443`, prod `19443`) and its own image tag.

```bash
cd EwsGraphProxy
cp docker-compose.yml.example docker-compose.yml   # gitignored, a git pull won't overwrite it
cp .env.example .env.test                          # or .env.production; gitignored, contains passwords
# certs: test/certs/tls.pfx + graph-auth.pfx or prod/certs/... (see prerequisites)

# Create the data/log directories BEFORE the first start and chown them to the container UID
# (5678, "ewsproxy" in the Dockerfile), otherwise Docker creates them as root on bind mount
# and the non-root container process gets "SQLite Error 14: unable to open database file".
mkdir -p test/data test/logs test/certs
sudo chown -R 5678:5678 test/data test/logs

sudo docker compose up -d --build egp-test
```

Always name the service. A bare `docker compose up -d --build`, `restart` or `down` hits both instances; to stop one instance, use `stop egp-test`, not `down`. To update, run `git pull` and `up -d --build egp-test`, check the test instance, and later run `up -d --build egp-prod`. Prod only gets new code when it is built itself.

The database (`ewsproxy.db`) and the Serilog logs live outside the container and survive a `docker compose up --build`. A single instance works just as well; the second service is then never started.

Smoke test as in step 8, against the Docker host instead of `localhost` if you test remotely:
```powershell
curl -k https://<docker-host>:18443/health   # test; prod: :19443
```

### Without compose

```powershell
docker build -t ewsgraphproxy .
docker run -d -p 443:8443 `
  -v ${PWD}/data:/app/data -v ${PWD}/logs:/app/logs -v ${PWD}/certs:/certs:ro `
  -e Proxy__Graph__TenantId=<TENANT-GUID> `
  -e Proxy__Graph__ClientId=<CLIENT-ID> `
  -e Proxy__Graph__ClientCertificatePath=/certs/graph-auth.pfx `
  -e Proxy__Graph__ClientCertificatePassword=<PFX-PASSWORD> `
  -e Tls__PfxPath=/certs/tls.pfx `
  -e Tls__PfxPassword=<PFX-PASSWORD> `
  ewsgraphproxy
```

Every `Proxy:*` and `Tls:*` setting from the [configuration reference](#configuration-reference) can be set as an environment variable, with `__` (double underscore) in place of `:`. That includes `Proxy__TestMode__Enabled` and `Proxy__TestMode__RedirectMailbox`.

### What the container covers

The image runs as a non-root user (`ewsproxy`, UID 5678) and uses a multi-stage build, so the runtime image contains no SDK. A `HEALTHCHECK` probes `/health` on the internal HTTP endpoint, independent of the TLS cert. `/app/data` and `/app/logs` are volumes, so data and logs survive container restarts.

Kestrel does not start without a TLS cert. If neither `Tls__PfxPath` nor `Tls__Thumbprint` is set, Kestrel throws `InvalidOperationException` for the HTTPS endpoint at startup. That is intentional, since EWS traffic should never go unencrypted in production, but it means the container crash-loops until it has a cert.

Create and chown `./data` and `./logs` before the first start. If Docker creates the bind-mount directories itself, they belong to `root`, and the container process (UID 5678) fails with `SQLite Error 14: unable to open database file`. The `mkdir`/`chown` lines in the build & run step above take care of this.

The container does not restrict mailbox access or segment the network. Those steps happen in the tenant and the network (see [Production hardening](#production-hardening-checklist-before-go-live)).

## Deliberate simplifications

The following points are not production-grade on purpose. Address them as your environment requires.

1. `GraphIdTranslator` is passthrough and relies on immutable IDs. `PreferImmutableIdHandler` adds `Prefer: IdType="ImmutableId"` to every Graph request, so Graph returns IDs in `restImmutableEntryId` format. These stay stable across folder moves, and no `translateExchangeIds` call is needed (that call returned 403 with app-only auth in our test tenant). The EWS ItemId is the Graph immutable ID; both are passed through as opaque tokens, which is how Dynamics treats ItemIds anyway. Real EWS `ewsId`-format IDs (Base64 blobs) are only needed if an EWS client other than Dynamics connects and parses the ID.

2. `SyncFolderHierarchy` state is stored in SQLite by default (`ewsproxy.db` next to the host binary; the path is set via `Proxy:Persistence:ConnectionString`). If the connection string is empty, the proxy falls back to the in-memory `InMemoryFolderSyncStateStore`, which suits stateless container setups. For SQL Server, change the connection string, swap in the `Microsoft.EntityFrameworkCore.SqlServer` package, and replace `UseSqlite` with `UseSqlServer` in `Program.cs`.

3. AttachmentIds are composite. EWS AttachmentIds are opaque strings, but Graph needs `(messageId, attachmentId)` to fetch an attachment. EGP encodes `{messageId}~{attachmentId}` as the EWS id, and GetAttachment splits on `~`. This only works because `~` never appears in Graph IDs, which are URL-safe base64.

4. Per-mailbox throttling is local. `MailboxThrottlingHandler` limits concurrent calls and calls per window per mailbox (`Proxy:RateLimit`). The counters live in the process, so several instances using the same Entra app for the same mailboxes share Graph's limit without knowing about each other. Test and prod use separate apps, so this only matters when scaling out.

5. Inbound auth is `None`. The `ExchangeImpersonation` header is trusted without verification. That is acceptable in a closed network if `Proxy:IncomingAuth:AllowedIpRanges` is set to the CRM servers and a firewall is in place. Before any internet exposure, enable `Mode = Bearer` and add JWT validation in `EwsHeaderInspector`.

6. CreateItem falls back to `Message.From`. Dynamics sends the "mailbox connected" welcome mail, and probably other service-account calls, without an `ExchangeImpersonation` header. In that case the proxy takes the mailbox from `Message.From` (or `Sender`) in the body and uses it as the Graph user context. This works as long as Dynamics sets a sensible sender, but without auth a malicious caller could exploit it. Enable bearer auth before the endpoint becomes reachable from outside.

7. `FindFolder` for `tasks`, `contacts` and `calendar` returns `ErrorFolderNotFound`. Graph does not have these folders under `mailFolders`; they live under `/users/{u}/contacts`, `/users/{u}/events` and `/users/{u}/todo/lists`. Dynamics server-side sync tolerates this if "Appointments, Contacts, and Tasks" is set to "None" on the mailbox. To sync these, you would need separate operation mappers.

8. `GetUserConfiguration` returns an empty success. Dynamics queries named Exchange user configuration blobs (e.g. `CategoryList`). Graph has no equivalent, so we return an empty `UserConfiguration`, which Dynamics reads as "nothing stored yet" and carries on.

## Production hardening (checklist before go-live)

Already in place: certificate-based auth against Graph, so production needs no client secret; the `Prefer: IdType="ImmutableId"` header on every Graph request (`PreferImmutableIdHandler`); persisted sync state (`EfCoreFolderSyncStateStore` with SQLite by default, or another EF provider); per-mailbox throttling (`MailboxThrottlingHandler`, configured via `Proxy:RateLimit`); per-field control over subject, sender and recipients in the logs (`Proxy:LogPrivacy`; mail content is never logged); a health check with a Graph probe (`/health/graph` and the `EGP health ...` log line; set `Proxy:Health:ProbeMailbox`); and a Dockerfile (see [Docker](#docker)).

Still to do before go-live:

- [ ] Restrict access to the CRM mailbox group with RBAC for Applications: run [scripts/setup-mailbox-scope.ps1](scripts/setup-mailbox-scope.ps1) and remove the Entra `Mail.*` permissions (see step 4)
- [ ] Put a TLS cert signed by your enterprise CA on the proxy and make sure the CRM server trusts the CA
- [ ] Set inbound auth to `Bearer` with `AllowedAppIds`
- [ ] For multi-instance setups, share the MSAL token cache, e.g. in Redis via `MsalDistributedTokenCacheAdapter`
- [ ] Add OpenTelemetry next to Serilog for distributed tracing across the Graph hops
- [ ] Behind a reverse proxy, enable the ForwardedHeaders middleware in `Program.cs` so `X-Forwarded-Host`/`-Proto` produce correct soap:address rewrites
- [ ] Segment the network: set `Proxy:IncomingAuth:AllowedIpRanges` to the CRM async servers, and let the firewall allow only the CRM subnet and no inbound internet traffic
- [ ] Route outbound traffic to `graph.microsoft.com` and `login.microsoftonline.com` through a forward proxy with an audit log
- [ ] Set up a CI pipeline for the build (e.g. GitHub Actions)
- [ ] Check that `Proxy:TestMode:Enabled` is `false` (see [Test mode](#test-mode-mail-redirect-for-testing))

## Further documentation

- [docs/Architecture.md](docs/Architecture.md) covers each operation, the ID strategy, the auth flows and known limitations.
- [src/EwsGraphProxy.Host/Schemas/README.md](src/EwsGraphProxy.Host/Schemas/README.md) explains where the EWS WSDL/XSDs come from and how the DTOs are generated with dotnet-svcutil.

## License

[MIT](LICENSE). The EWS schemas from Microsoft and the code generated from them are excluded, see [NOTICE.md](NOTICE.md). This project is not affiliated with or endorsed by Microsoft.
