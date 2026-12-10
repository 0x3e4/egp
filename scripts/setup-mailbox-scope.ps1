<#
.SYNOPSIS
  Restricts the EGP Entra app to a selection of mailboxes using "RBAC for Applications"
  (Exchange Online). Run once per environment (test/prod); idempotent.

.DESCRIPTION
  1. Registers the Entra app as a service principal in Exchange Online.
  2. Creates a management scope that defines WHICH mailboxes are allowed:
       -GroupIdentity    a fixed group (members maintained by hand), OR
       -RecipientFilter  dynamic, based on a mailbox attribute, e.g.
                         "CustomAttribute10 -eq 'EGP-Test'". Every mailbox with this
                         value is included automatically, without a group.
  3. Assigns the roles "Application Mail.ReadWrite" and "Application Mail.Send" to
     this scope.
  4. Optional: spot check with Test-ServicePrincipalAuthorization. -AllowedMailbox is ONE
     mailbox that should be included (expected: allowed), -DeniedMailbox ONE mailbox that
     should not be included (expected: denied). Neither changes the configuration.

  IMPORTANT: the Entra Graph permissions Mail.ReadWrite/Mail.Send (application) apply
  IN ADDITION and tenant-wide. They must be removed from the app registration
  (API permissions -> Remove permission), otherwise access to ALL mailboxes remains.
  Do that no earlier than 2 hours after this run: Exchange only picks up the scope
  after 30 minutes to 2 hours (cache). Test-ServicePrincipalAuthorization shows the
  state immediately.

  Prerequisites: ExchangeOnlineManagement module, Exchange Administrator role.
  Group: a mail-enabled security or distribution group with the CRM mailboxes as
  DIRECT members. Nested and dynamic groups are NOT resolved; use -RecipientFilter
  for automatic selection.

.EXAMPLE
  # Fixed group
  ./setup-mailbox-scope.ps1 -Name EGP-Prod `
      -AppId <CLIENT-ID> -ServicePrincipalObjectId <ENTERPRISE-APP-OBJECT-ID> `
      -GroupIdentity crm-mailboxes-prod@contoso.com `
      -AllowedMailbox crm-sales@contoso.com -DeniedMailbox ceo@contoso.com

.EXAMPLE
  # Dynamic: all mailboxes with CustomAttribute10 = EGP-Test
  # (set with: Set-Mailbox <mailbox> -CustomAttribute10 EGP-Test)
  ./setup-mailbox-scope.ps1 -Name EGP-Test `
      -AppId <CLIENT-ID> -ServicePrincipalObjectId <ENTERPRISE-APP-OBJECT-ID> `
      -RecipientFilter "CustomAttribute10 -eq 'EGP-Test'"
#>
[CmdletBinding(SupportsShouldProcess, DefaultParameterSetName = 'Group')]
param(
  # Prefix for the scope and role assignments, e.g. EGP-Test / EGP-Prod (no spaces)
  [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9-]+$')][string]$Name,
  # Application (client) ID of the Entra app
  [Parameter(Mandatory)][guid]$AppId,
  # Object ID of the enterprise application (Entra -> Enterprise applications -> Object ID),
  # NOT the object ID of the app registration
  [Parameter(Mandatory)][guid]$ServicePrincipalObjectId,
  # Fixed group containing the allowed mailboxes (SMTP address or name)
  [Parameter(Mandatory, ParameterSetName = 'Group')][string]$GroupIdentity,
  # OR: OPATH filter on mailbox attributes, e.g. "CustomAttribute10 -eq 'EGP-Test'"
  [Parameter(Mandatory, ParameterSetName = 'Filter')][string]$RecipientFilter,
  # Optional, spot check only: a mailbox that should be allowed
  [string]$AllowedMailbox,
  # Optional, spot check only: a mailbox that should be denied
  [string]$DeniedMailbox
)

$ErrorActionPreference = 'Stop'
$roles = @('Application Mail.ReadWrite', 'Application Mail.Send')
$scopeName = "$Name-Mailboxes"

if (-not (Get-Command Get-ManagementScope -ErrorAction SilentlyContinue)) {
  Import-Module ExchangeOnlineManagement
  Connect-ExchangeOnline -ShowBanner:$false
}

# 1. Service principal in Exchange Online
$sp = Get-ServicePrincipal -Identity $AppId.ToString() -ErrorAction SilentlyContinue
if (-not $sp) {
  if ($PSCmdlet.ShouldProcess($AppId, 'New-ServicePrincipal')) {
    $sp = New-ServicePrincipal -AppId $AppId -ObjectId $ServicePrincipalObjectId -DisplayName $Name
    Write-Host "Service principal created: $($sp.DisplayName)"
  }
} else {
  Write-Host "Service principal exists: $($sp.DisplayName)"
}

# 2. Management scope
if ($PSCmdlet.ParameterSetName -eq 'Group') {
  $group = Get-Group -Identity $GroupIdentity
  if ($group.RecipientTypeDetails -match 'Dynamic') {
    throw "$GroupIdentity is a dynamic group and is not resolved by the scope. Use -RecipientFilter instead."
  }
  $filter = "MemberOfGroup -eq '$($group.DistinguishedName)'"
} else {
  $filter = $RecipientFilter
}
$scope = Get-ManagementScope -Identity $scopeName -ErrorAction SilentlyContinue
if (-not $scope) {
  if ($PSCmdlet.ShouldProcess($scopeName, "New-ManagementScope ($filter)")) {
    $scope = New-ManagementScope -Name $scopeName -RecipientRestrictionFilter $filter
    Write-Host "Scope created: $scopeName ($filter)"
  }
} elseif ($scope.RecipientFilter -ne $filter) {
  if ($PSCmdlet.ShouldProcess($scopeName, "Set-ManagementScope ($filter)")) {
    Set-ManagementScope -Identity $scopeName -RecipientRestrictionFilter $filter
    Write-Host "Scope updated: $scopeName ($filter)"
  }
} else {
  Write-Host "Scope exists: $scopeName"
}

# 3. Role assignments
$existing = @(Get-ManagementRoleAssignment -RoleAssignee $AppId.ToString() -ErrorAction SilentlyContinue)
foreach ($role in $roles) {
  $match = $existing | Where-Object { $_.Role -eq $role -and $_.CustomResourceScope -eq $scopeName }
  if ($match) { Write-Host "Role exists: $role"; continue }
  $assignmentName = "$Name-" + ($role -replace '[^A-Za-z0-9]', '')
  if ($PSCmdlet.ShouldProcess($role, "New-ManagementRoleAssignment (Scope $scopeName)")) {
    New-ManagementRoleAssignment -Name $assignmentName -App $AppId.ToString() -Role $role -CustomResourceScope $scopeName | Out-Null
    Write-Host "Role assigned: $role"
  }
}

# 4. Spot check (optional)
function Test-Access([string]$mailbox) {
  Test-ServicePrincipalAuthorization -Identity $AppId.ToString() -Resource $mailbox |
    Where-Object { $_.RoleName -in $roles } |
    Select-Object RoleName, InScope
}
if ($AllowedMailbox) {
  Write-Host "`nExpected InScope=True:  $AllowedMailbox"
  Test-Access $AllowedMailbox | Format-Table -AutoSize
}
if ($DeniedMailbox) {
  Write-Host "Expected InScope=False: $DeniedMailbox"
  Test-Access $DeniedMailbox | Format-Table -AutoSize
}
if (-not $AllowedMailbox -and -not $DeniedMailbox) {
  Write-Host "`nNo spot check given. Check with:"
  Write-Host "  Test-ServicePrincipalAuthorization -Identity $AppId -Resource <mailbox@contoso.com>"
}

Write-Host @"

Next steps:
  - Check existing Application Access Policies: Get-ApplicationAccessPolicy
    (remove them once the RBAC check succeeds: Remove-ApplicationAccessPolicy)
  - No earlier than 2 hours after this run (Exchange cache): Entra -> app registration ->
    API permissions: REMOVE ALL mail permissions (application) - Mail.Read,
    Mail.ReadWrite, Mail.Send; even Mail.Read alone opens every mailbox. Otherwise
    access remains tenant-wide
  - EGP .env: Proxy__Health__ProbeMailbox=<an allowed mailbox> and watch the log for
    "EGP health Healthy" (a 403 there means: mailbox not in the scope)
  - Negative test: briefly set ProbeMailbox to a mailbox OUTSIDE the group and
    restart the proxy -> must show "Unhealthy ... Graph 403"
"@
