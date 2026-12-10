# Security Policy

## Reporting a Vulnerability

If you discover a security vulnerability in EwsGraphProxy, please report it
**privately** through GitHub's private vulnerability reporting:

**[Report a vulnerability](https://github.com/0x3e4/egp/security/advisories/new)**

Do **not** open a public GitHub issue, pull request, or discussion thread for
security reports — premature disclosure may put users at risk before a fix is
available.

### What to include

A useful report contains:

- A description of the vulnerability and its potential impact
- The affected version (from the GitHub release tag or the deployed image tag)
- Steps to reproduce, ideally a minimal proof-of-concept (a SOAP request body
  like the ones in `samples/` is ideal)
- Your assessment of severity (CVSS vector is welcome but not required)
- Whether the vulnerability is already public or known to be exploited
- How you would like to be credited in the eventual advisory (or anonymous)

### What to expect

- **Acknowledgement** within 3 business days
- **Initial triage** (severity, affected versions, scope) within 7 business days
- **Status updates** at least every 14 days while the report is open
- A **GitHub Security Advisory** published in this repository once a fix is available

Disclosure is coordinated with the reporter. Typical embargo windows are
30–90 days from triage, longer if a fix requires upstream coordination.
Critical issues with active exploitation may be disclosed faster after a fix
is shipped.

## Supported Versions

Security fixes are issued **only for the latest released major.minor line**.
There are no backports to older minors, and no extended support for older
majors — not even for critical vulnerabilities. To stay protected, keep
running the most recent release.

| Version              | Supported |
|----------------------|-----------|
| Latest `X.Y.*`       | yes       |
| Any older `X.Y.*`    | no        |

Container images: pin to the explicit semver tag (e.g.
`ghcr.io/0x3e4/egp:1.0.0`) and bump the pin when a new release ships.
`:latest` tracks `main` and is **not** a supported channel for production.

## Scope

In scope:

- The EWS SOAP endpoint (`/EWS/Exchange.asmx`, `/EWS/Services.wsdl`) —
  including SOAP/XML parsing, the impersonation header handling
  (`PrimarySmtpAddress`) and anything that lets a caller reach a mailbox it
  should not
- The Graph backend — token acquisition, certificate/secret handling, and the
  mapping of EWS operations to Graph calls
- Sync state persistence (SQLite) and logging, e.g. secrets or mail content
  ending up in logs
- The container image published to `ghcr.io/0x3e4/egp`

Out of scope:

- Vulnerabilities in Microsoft Graph, Exchange Online, Entra ID or Dynamics CE
  itself — report those to Microsoft
- Vulnerabilities in third-party dependencies without a concrete exploit path
  in EwsGraphProxy — report upstream
- Misconfigured deployments, e.g. an Entra app without RBAC for Applications
  mailbox scoping, or the endpoint exposed to untrusted networks; the README
  documents the intended setup
- Missing security headers without a concrete exploit path, and
  social-engineering reports targeting maintainers

## Safe Harbor

Good-faith security research conducted under this policy is authorized. We
will not pursue legal action against researchers who:

- Report privately as described above
- Avoid privacy violations, service disruption, and data destruction
- Do not access or modify data beyond what is needed to demonstrate the issue
- Give us reasonable time to fix before any public disclosure
