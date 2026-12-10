# Architecture: EwsGraphProxy

For developers who want to extend the proxy or harden it for production.

## Data flow per operation

### FindItem (most frequent call, every 5 minutes per mailbox)

```
Dynamics SSS                 Proxy                              Graph
     │                         │                                   │
     │ POST /EWS/Exchange.asmx │                                   │
     │ SOAPAction: FindItem    │                                   │
     │────────────────────────▶│                                   │
     │                         │ EwsHeaderInspector reads          │
     │                         │   PrimarySmtpAddress              │
     │                         │   RequestServerVersion            │
     │                         │                                   │
     │                         │ ExchangeService.FindItem()        │
     │                         │ ParseReceivedAfter(Restriction)   │
     │                         │ ResolveFolderId(ParentFolderIds)  │
     │                         │ MaxResults from IndexedPageView   │
     │                         │                                   │
     │                         │ GET /users/{smtp}/mailFolders/    │
     │                         │   {folder}/messages?              │
     │                         │   $filter=receivedDateTime gt ts  │
     │                         │   $top=50                         │
     │                         │   $select=id,subject,...          │
     │                         │──────────────────────────────────▶│
     │                         │            JSON list of messages  │
     │                         │◀──────────────────────────────────│
     │                         │                                   │
     │                         │ BuildMessageType per message      │
     │                         │ (ItemId = Graph RestId passthrough)│
     │                         │                                   │
     │ <m:FindItemResponse>... │                                   │
     │ <t:RootFolder>          │                                   │
     │  <t:Items>              │                                   │
     │   <t:Message>...</...>  │                                   │
     │  </t:Items>             │                                   │
     │ </t:RootFolder>         │                                   │
     │◀────────────────────────│                                   │
```

### CreateItem (SendAndSaveCopy, without attachments)

```
Dynamics                     Proxy                              Graph
     │ CreateItem disposition= │                                   │
     │  SendAndSaveCopy        │                                   │
     │────────────────────────▶│                                   │
     │                         │ MapToMailMessage(MessageType)     │
     │                         │ Subject, Body, To/Cc/Bcc, From    │
     │                         │                                   │
     │                         │ POST /users/{smtp}/sendMail       │
     │                         │   { message: {...},               │
     │                         │     saveToSentItems: true }       │
     │                         │──────────────────────────────────▶│
     │                         │ 202 Accepted (no body)            │
     │                         │◀──────────────────────────────────│
     │                         │                                   │
     │                         │ Response: SuccessWithoutItem      │
     │                         │ (no ItemId, EWS-compliant)        │
     │ <m:CreateItemResponse>  │                                   │
     │◀────────────────────────│                                   │
```

### GetItem with attachment metadata

```
     │ GetItem ItemIds=[id1]   │                                   │
     │────────────────────────▶│                                   │
     │                         │ EwsToGraphAsync(id1) → graphId    │
     │                         │ (passthrough, no Graph call)      │
     │                         │                                   │
     │                         │ GET /messages/{graphId}           │
     │                         │   $select=...full props           │
     │                         │   $expand=attachments(...metadata)│
     │                         │──────────────────────────────────▶│
     │                         │ JSON message + attachment list    │
     │                         │◀──────────────────────────────────│
     │                         │                                   │
     │                         │ BuildFullMessageType:             │
     │                         │  Body, From, Sender,              │
     │                         │  ToRecipients, CcRecipients,      │
     │                         │  ConversationId, InternetMsgId,   │
     │                         │  DateTimeSent, InternetHeaders[], │
     │                         │  Attachments[] with               │
     │                         │   AttachmentId = "msgId~attId"    │
     │ <m:GetItemResponse>     │                                   │
     │◀────────────────────────│                                   │
```

### SyncFolderHierarchy

```
     │ SyncFolderHierarchy     │                                   │
     │  SyncState=token?       │                                   │
     │────────────────────────▶│                                   │
     │                         │ ListFoldersAsync(mailbox)         │
     │                         │ GET /users/{smtp}/mailFolders     │
     │                         │──────────────────────────────────▶│
     │                         │ JSON folder list                  │
     │                         │◀──────────────────────────────────│
     │                         │                                   │
     │                         │ FolderSyncStateStore.TryGet(token)│
     │                         │  ↳ previous folderIdSet           │
     │                         │                                   │
     │                         │ Diff:                             │
     │                         │  • current \ previous → Create    │
     │                         │  • previous \ current → Delete    │
     │                         │  • intersection      → no event   │
     │                         │                                   │
     │                         │ newToken = Save(currentFolderIds) │
     │ <m:SyncFolderHierarchy- │                                   │
     │   Response>             │                                   │
     │  <SyncState>newToken</> │                                   │
     │  <Changes>              │                                   │
     │   <Create>...           │                                   │
     │   <Delete>...           │                                   │
     │  </Changes>             │                                   │
     │ </m:Sync...Response>    │                                   │
     │◀────────────────────────│                                   │
```

## EWS operation mapping

| EWS operation | Graph endpoint | Notes |
|---|---|---|
| `FindFolder` | `GET /users/{u}/mailFolders/{name}` | One `ResponseMessage` per `ParentFolderId`. Currently only the folder itself is projected, no child traversal. |
| `FindItem` (with restriction) | `GET .../messages?$filter=...` | Restriction parser for `IsGreaterThan` on `item:DateTimeReceived`, descends into `And` |
| `GetItem` | `GET /messages/{id}?$expand=attachments` | Full property projection + attachment metadata with composite IDs |
| `GetAttachment` | `GET /messages/{id}/attachments/{aid}` | Composite ID split on `~`, Base64 round trip via `byte[]` |
| `CreateItem` (SendAndSaveCopy) | `POST /sendMail` | Fast path, 1 round trip |
| `CreateItem` (SendOnly) | `POST /sendMail` (saveToSentItems=false) | |
| `CreateItem` (SaveOnly) | `POST /messages` | Returns the ItemId |
| `CreateAttachment` | `POST /messages/{id}/attachments` or `createUploadSession` | Below 3 MB: Base64 `byte[]` → `FileAttachment.ContentBytes` in one POST. From 3 MB: upload session, chunks of 3.125 MiB sent to the upload URL without a bearer token. Attachment ID determined by comparing the attachment list before/after the upload (ImmutableId; the ID in the `Location` header is a regular ID and changes when the message moves to Sent Items) |
| `SendItem` | `POST /messages/{id}/send` | The `SavedItemFolderId` element is currently ignored (Graph always saves to Sent Items) |
| `SyncFolderHierarchy` | `GET /mailFolders` (no delta) | EF Core `EfCoreFolderSyncStateStore` (default SQLite) or `InMemoryFolderSyncStateStore`, diff against a snapshot per mailbox+token |
| `CreateFolder` | `POST /users/{u}/mailFolders/{parent}/childFolders` | One `ResponseMessage` per `<t:Folder>`, Graph mail folder under the parent |
| `GetUserConfiguration` | n/a (no Graph equivalent) | Stub. Returns an empty `UserConfiguration`; Dynamics treats it as "not stored yet" |

## Item ID strategy

### Current approach: passthrough with immutable IDs

`GraphIdTranslator` is a no-op: `EwsToGraphAsync`/`GraphToEwsAsync` return their input unchanged. This is made possible by the global request header `Prefer: IdType="ImmutableId"`, injected by `PreferImmutableIdHandler` into the Graph client's HTTP pipeline (`GraphClientFactory.Build`).

Graph then returns IDs in `restImmutableEntryId` format in every response. These IDs stay stable across folder moves, soft deletes and archiving, so the same string can travel between Dynamics, the proxy and Graph without a translation call. Dynamics treats the ID as an opaque token and does not care which Graph format is behind it.

You can see this in the output: ItemId strings start with `AAkALg...` (immutable format) instead of `AAMk...` (classic restId).

### Why not `translateExchangeIds`?

`POST /users/{u}/translateExchangeIds` is the standard way to return real `ewsId`-format IDs (the ~250-character Base64 blobs that "real" EWS clients expect). In our test tenant, this endpoint consistently returned `Access is denied` with an app-only token, even after granting `Mail.Read` in addition to `Mail.ReadWrite`. Possible causes:
- A Conditional Access policy blocks the app specifically for this endpoint
- A permission routing bug in the tenant (Microsoft Q&A has reports about this)
- A mailbox region routing quirk

Dynamics SSS does not parse IDs, so it does not need the `ewsId` format, and the `Prefer: IdType="ImmutableId"` header makes translation unnecessary. If an EWS client that inspects the ID format connects in the future, the permission issue will have to be solved first.

### Composite attachment IDs

EWS AttachmentIds are opaque strings, but Graph needs `(messageId, attachmentId)`. EGP therefore encodes both as `{messageId}~{attachmentId}`. The GetItem response contains `<t:AttachmentId Id="AAMk...AAA=~AAMk...attA1"/>`, Dynamics sends the same composite ID back in its GetAttachment request, and the proxy splits it with `SplitCompositeAttachmentId` into `(msgId, attId)` for `graph.Users[].Messages[msgId].Attachments[attId].GetAsync()`.

`~` is not part of URL-safe base64 (Graph IDs use `A-Z`/`a-z`/`0-9`/`-`/`_`/`=`), so it cannot collide with an ID.

## Authentication

### Inbound: Dynamics to proxy

Configurable via `Proxy:IncomingAuth:Mode`, plus the IP allow list:

- `None` (default for test/dev) trusts the `ExchangeImpersonation` header. Only in closed networks behind a firewall, with an IP allow list at the network layer.
- `Bearer` expects `Authorization: Bearer <JWT>`. It is not implemented yet: a validation pipeline (JWKS, `iss`/`aud`/`exp`/`appid`) must be added before Mode=Bearer works.
- The IP allow list (`Proxy:IncomingAuth:AllowedIpRanges`) works independently of the mode and takes IPs, CIDR ranges or host names. If it is set, only these clients reach the EWS endpoint and the WSDL. Others get 403 and a warning log entry with their IP. `/health*` stays open. Implemented as middleware in `Program.cs`, logic in `Core/Security/ClientAllowList.cs`.

Before any internet exposure, implement `Bearer` or make a deliberate decision to rely on network segmentation alone. Neither is strictly required, but using both is safer.

### Outbound: proxy to Graph

Client credentials flow via Azure.Identity:

- `ClientCertificateCredential` (preferred): certificate loaded by thumbprint from the cert store (or from a PFX file in containers). Cert in `LocalMachine\My` with a private key; the ACL gives the proxy's user account read access to the key.
- `ClientSecretCredential` (dev): secret from user secrets or Key Vault.

The token cache is kept in memory by MSAL (singleton `GraphServiceClient`). For multi-instance deployments, add Redis via `MsalDistributedTokenCacheAdapter` so the instances share tokens instead of each re-authenticating individually.

## Restricting mailbox access

Without a scope, an app with the `Mail.ReadWrite` application permission can see every mailbox in the tenant. Use one of these two mechanisms:

1. RBAC for Applications (recommended; automated in `scripts/setup-mailbox-scope.ps1`, see README step 4):
   ```powershell
   New-ManagementScope -Name "EGP-Prod-Mailboxes" `
       -RecipientRestrictionFilter "MemberOfGroup -eq '<GROUP-DN>'"
   New-ManagementRoleAssignment `
       -App <CLIENT-ID> -Role "Application Mail.ReadWrite" `
       -CustomResourceScope "EGP-Prod-Mailboxes"
   ```
   With an RBAC scope in place, the Entra API permissions on mail must be removed from the app registration, otherwise the union of both applies (tenant-wide access). Verify with `Test-ServicePrincipalAuthorization`.

2. Application Access Policy (legacy, superseded by RBAC for Applications):
   ```powershell
   New-ApplicationAccessPolicy -AppId <CLIENT-ID> `
       -PolicyScopeGroupId "CRM-Mailboxes@contoso.com" `
       -AccessRight RestrictAccess
   ```
   The group must be a mail-enabled security group whose members are the allowed mailboxes. Verify with `Test-ApplicationAccessPolicy`.

## Throttling strategy

Graph quotas per mailbox:
- 10,000 requests / 10 minutes
- 4 concurrent requests
- Bursts of ~25 requests/second

Example: 25 mailboxes × 5-minute polling × ~5 calls per poll cycle = ~3,000 calls/hour per mailbox. That is well within the limit, but `GetAttachment` bursts (threads with many attachments) can briefly push a single mailbox into 429.

EGP implements three layers:

- Polly retry policy in `GraphMailBackend` (4 attempts, exponential backoff, honors `Retry-After`).
- `MailboxThrottlingHandler`: per-mailbox limit on concurrent calls and calls per sliding window (`Proxy:RateLimit`). Counters are per process.
- `MailboxSendLimiter`: per-sender-mailbox send limits below Exchange Online's own limits (`Proxy:SendLimit`), see README "Behavior during outages".

## Known gaps

1. `translateExchangeIds` with app-only auth returns 403. Workaround in place: `Prefer: IdType="ImmutableId"` + passthrough translator (see ID strategy above). Sufficient for Dynamics SSS, which does not parse IDs.

2. `SendItem` ignores `SavedItemFolderId`. Graph's `/send` always saves to Sent Items; EWS allows a different folder. Fine for setups that use Outlook rules to redirect Sent Items.

3. `/sendMail` returns no ItemId. EWS clients formally expect one. CreateItem(SendAndSaveCopy) returns an `ItemInfoResponseMessageType` without items (= empty `<t:Items/>`). Dynamics SSS does not store the ItemId of SendAndSaveCopy calls, so this does no harm.

4. Streaming notifications are not implemented. Dynamics SSS does not use them (verified via trace). If a future CU starts using them, they could be emulated as pseudo-pull via `/messages/delta`.

5. `ResolveNames` is not implemented. If Dynamics 9.x calls `ResolveNames` in a custom CU (GAL lookups), the proxy fails with a SOAP fault. The mapping would be `POST /me/findPeople` or `/users?$search=...`.

6. `UpdateItem` is not implemented. Dynamics SSS normally does not mark imported mails as read via EWS (the user does that in Outlook). If needed: `_backend.UpdateMessageAsync` is wired up (IsRead only); the handler still has to be added.

7. The WSDL has no `<wsdl:service>` block. Microsoft ships the WSDL as a pure service contract document without a binding endpoint. `fetch-ews-schemas.ps1` appends a `<wsdl:service>` block automatically, otherwise `dotnet-svcutil` fails. The dynamic WSDL endpoint `/EWS/Services.wsdl` rewrites `<soap:address>` to the request URL at runtime.

8. `PrependXmlDeclarationMiddleware` works around SoapCore quirks. The EWS Managed API, which the CRM async service uses to parse responses, is strict:
   - Without the `<?xml ?>` declaration it throws `XmlException: expected XmlDeclaration`. SoapCore omits the declaration and has no config switch for it, so the middleware prepends it.
   - SoapCore puts the `<ServerVersionInfo>` header in the wrong namespace. It always serializes SOAP headers with the DataContractSerializer, whatever the body serializer is, so the properties become child elements in the `schemas.datacontract.org/...` namespace instead of attributes in the EWS types namespace. `ExchangeServerInfo.Parse` looks for attributes, finds null and throws `InvalidCastException`. The middleware replaces the whole block via regex with the spec-compliant attribute form (`MajorVersion="15" ... xmlns="...types"/>`).

9. CreateItem, CreateAttachment and SendItem can arrive without an `ExchangeImpersonation` header. Dynamics' "mailbox connected" welcome mail (and probably other service-account actions) arrives without an impersonation header, as confirmed during the first test of a new mailbox: `CreateItem` falls back to `Message.From`/`Sender` from the body, but the subsequent `CreateAttachment`/`SendItem` calls on the same draft id also arrive without the header and have no sender in the body to fall back on (`CreateAttachmentRequest`/`SendItemRequest` only carry ItemIds). Before the fix, `CreateAttachment` threw an unhandled `InvalidOperationException` that became a SOAP fault (HTTP 500), so the draft in the target mailbox was never completed and every Dynamics retry created another orphaned draft.
   Fix: `IPendingItemMailboxCache` (`src/EwsGraphProxy.Core/Context/PendingItemMailboxCache.cs`, backed by `IMemoryCache`, 30-minute TTL) remembers `ewsId → mailboxSmtp` in the `CreateItem` `SaveOnly` branch; `CreateAttachment`/`SendItem` now resolve the mailbox via `ExchangeService.ResolveMailbox(itemId)`: header first, otherwise the cache fallback. If both fail, `CreateAttachment` now returns a proper EWS error response instead of a SOAP fault; `SendItem` resolves the mailbox per ItemId (an unresolvable item fails individually, not the whole batch).
   Remaining risk: without inbound auth (`IncomingAuth:Mode=None`), the body/cache fallback is trusted blindly if the endpoint becomes publicly reachable.

## Runtime & dependencies

Target framework: .NET 10 (LTS) for all five projects, set centrally in `Directory.Build.props`. Host requirement: `Microsoft.NETCore.App 10.0.x` + `Microsoft.AspNetCore.App 10.0.x`. Originally .NET 8; the upgrade was purely configuration (TFM + package versions), without changes to the application logic.

Update policy: packages, SDK and Docker base images are only updated to versions that have been out for at least 7 days. Docker images are therefore pinned to exact patch tags (`sdk:10.0.404`, `aspnet:10.0.15`) instead of the floating `10.0`.

Latest patch state (2026-12-01): `Microsoft.Extensions.*`, `Microsoft.EntityFrameworkCore(.Sqlite)` and `System.Security.Cryptography.Xml` 10.0.14 → 10.0.15 (security release of 2026-11-10); `Polly` 8.9.0 → 8.9.1; `Microsoft.NET.Test.Sdk` 18.11.0 → 18.12.0; Docker images on `sdk:10.0.404` / `aspnet:10.0.15`. Deliberately not adopted: .NET 11 and `Serilog.AspNetCore` 11 (new major), `Microsoft.Graph` v6, `SoapCore` 1.2.1.x, `System.ServiceModel.*` 10.x. Vulnerability scan clean.

Previous state (2026-11-12): `Microsoft.Extensions.*` and `Microsoft.EntityFrameworkCore(.Sqlite)` 10.0.9 → 10.0.14 (pulls `SQLitePCLRaw` 2.1.11 → 2.1.13, fixes GHSA-2m69-gcr7-jv3q); `Polly` 8.7.0 → 8.9.0; `Microsoft.NET.Test.Sdk` 17.14.1 → 18.11.0; `xunit.runner.visualstudio` 2.8.2 → 4.0.1; Docker images on 10.0.14. Deliberately not adopted yet: .NET 10.0.15 and the 11.0 packages (both released on 2026-11-10, eligible from 2026-11-17 at the earliest), .NET 11 as a new major, as well as `Microsoft.Graph` v6 and `SoapCore` 1.2.1.x (see pins below). `dotnet list package --vulnerable --include-transitive` was clean afterwards.

### Deliberately pinned packages (do not bump without a SOAP regression test)

| Package | Version | Why pinned |
|---|---|---|
| `SoapCore` | `1.2.0` | The EWS workarounds in `PrependXmlDeclarationMiddleware` depend on the exact serialization output of this version. A bump can change envelope/namespace/whitespace and silently break EWS Managed API parsing in Dynamics. |
| `System.ServiceModel.*` | `8.1.2` | WCF client line, versioned independently of the .NET TFM (no 10.x needed). Pinned to 8.1.2 instead of the floating `8.*` since 2026-11-12 (reproducible builds, 7-day rule). 10.x exists but, like SoapCore, is only bumped after a Dynamics smoke test in the test environment. |
| `Microsoft.Graph` | `5.56.0` | v5 API surface that `GraphMailBackend` is written against. v6 is a breaking major. |
| `FluentAssertions` | `6.12.2` | Last permissively licensed line; 7+/8 are commercially licensed. |

### Security pins (fix transitive vulnerabilities without a major bump)

| Package | Version | Fixes |
|---|---|---|
| `Microsoft.Graph.Core` | `3.2.6` | Pulls the whole Kiota stack to the patched `1.22.1`: GHSA-7j59-v9qr-6fq9 (Kiota `RedirectHandler` leaked `Cookie`/`Proxy-Authorization` headers on cross-host redirects). Referenced directly because even the newest Graph 5.x only pulls `Graph.Core 3.2.5` → Kiota `1.21.x`; the Graph metapackage stays on `5.56.0`. |
| `System.Security.Cryptography.Xml` | `10.0.15` | Fixes CVE-2026-26171, CVE-2026-50648 and CVE-2026-96958/-96959/-96960 (Oct 2026, fixed from 10.0.13; also pulls `System.Security.Cryptography.Pkcs` past CVE-2026-84008/-70162), transitively via `System.ServiceModel.*`. Referenced only in the test project; Host/Soap get the patched in-box version via the `Microsoft.AspNetCore.App` framework reference. |

## Code map

| Layer | File | Purpose |
|---|---|---|
| Host | `src/EwsGraphProxy.Host/Program.cs` | Builder + Kestrel + TLS cert loading + WSDL endpoint |
| Host | `src/EwsGraphProxy.Host/appsettings.json` | Kestrel endpoints, Tls block, Proxy block |
| Host | `src/EwsGraphProxy.Host/Schemas/` | Services.wsdl + messages.xsd + types.xsd (from Microsoft, see NOTICE.md) |
| Soap | `src/EwsGraphProxy.Soap/Contracts/IExchangeService.cs` | 8-operation service contract |
| Soap | `src/EwsGraphProxy.Soap/Services/ExchangeService.cs` | Handler implementation, mapping in both directions |
| Soap | `src/EwsGraphProxy.Soap/Middleware/EwsHeaderInspector.cs` | Extracts PrimarySmtp from the SOAP header |
| Soap | `src/EwsGraphProxy.Soap/Middleware/PrependXmlDeclarationMiddleware.cs` | XML declaration prepend + ServerVersionInfo rewrite for EWS Managed API compatibility |
| Soap | `src/EwsGraphProxy.Soap/Generated/EwsGenerated.cs` | svcutil output, 74k LOC, MessageContract pattern |
| Core | `src/EwsGraphProxy.Core/Abstractions/IMailBackend.cs` | Backend interface |
| Core | `src/EwsGraphProxy.Core/Models/` | Provider-neutral MailMessage/Folder/Attachment |
| Core | `src/EwsGraphProxy.Core/Context/EwsRequestContext.cs` | AsyncLocal per request with TargetMailboxSmtp |
| Core | `src/EwsGraphProxy.Core/Context/IFolderSyncStateStore.cs` | Interface, scoped per `(mailbox, token)` |
| Core | `src/EwsGraphProxy.Core/Context/FolderSyncStateStore.cs` | `InMemoryFolderSyncStateStore`, default if no connection string is set |
| Core | `src/EwsGraphProxy.Core/Mail/MailRedirector.cs` | `Proxy:TestMode` recipient redirect + subject annotation, applied before every Graph send call (`CreateDraftAsync`/`SendMailDirectAsync`) |
| Core | `src/EwsGraphProxy.Core/Context/PendingItemMailboxCache.cs` | `ItemId → mailboxSmtp`, 30-minute TTL; mailbox fallback for `CreateAttachment`/`SendItem` without an impersonation header (see Known gaps #9) |
| Host | `src/EwsGraphProxy.Host/Persistence/EwsGraphProxyDbContext.cs` | EF Core DbContext with a unique index on `(MailboxSmtp, Token)` |
| Host | `src/EwsGraphProxy.Host/Persistence/FolderSyncStateEntity.cs` | Row with `MailboxSmtp`, `Token`, `FolderIdsJson`, `CreatedUtc` |
| Host | `src/EwsGraphProxy.Host/Persistence/EfCoreFolderSyncStateStore.cs` | EF implementation via `IDbContextFactory<>` |
| Graph | `src/EwsGraphProxy.Graph/GraphMailBackend.cs` | IMailBackend implementation against Microsoft Graph |
| Graph | `src/EwsGraphProxy.Graph/GraphClientFactory.cs` | Singleton GraphServiceClient with cert/secret credential + PreferImmutableIdHandler |
| Graph | `src/EwsGraphProxy.Graph/PreferImmutableIdHandler.cs` | DelegatingHandler that sets `Prefer: IdType="ImmutableId"` on every request |
| Graph | `src/EwsGraphProxy.Graph/GraphIdTranslator.cs` | Passthrough; with the ImmutableId header no real translation is needed |

## Test strategy

The repo has xunit unit tests in `tests/EwsGraphProxy.Tests` (request context, error mapping, send limits, throttling, log privacy, test-mode redirect, attachment upload, client allow list, pending item cache). End-to-end verification is done with the `scripts/test-*.ps1` smoke tests against a live mailbox.

Tests worth adding:
- Unit tests per mapping function (Graph DTO ↔ domain model ↔ EWS XML).
- Snapshot tests that compare response XML against expected bytes (approval tests).
- Integration tests with `WebApplicationFactory<>` and Graph mocks (e.g. `Moq` with a `Microsoft.Graph` `RequestAdapter` stub).
- E2E tests in an isolated test tenant with dedicated test mailboxes, driven by the sample XMLs in `samples/`.
- Load tests with k6 or NBomber: parallel FindItem calls across several mailboxes to check the rate-limit behavior.

Coverage target: 70% for the mapping layer and 90% for `EwsHeaderInspector` and `FolderSyncStateStore`, which hold state and are therefore the most likely to break.
