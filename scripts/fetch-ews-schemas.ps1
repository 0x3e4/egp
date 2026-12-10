# Usage: ./fetch-ews-schemas.ps1 -TenantId <TENANT-ID> -ClientId <CLIENT-ID>   (the secret is prompted interactively; never store it in the script)
param(
  [Parameter(Mandatory)][string]$TenantId,
  [Parameter(Mandatory)][string]$ClientId,
  [securestring]$ClientSecret = (Read-Host "Client-Secret" -AsSecureString)
)

Install-Module MSAL.PS -Scope CurrentUser

$token = Get-MsalToken `
  -TenantId $TenantId `
  -ClientId $ClientId `
  -ClientSecret $ClientSecret `
  -Scopes "https://outlook.office365.com/.default"

Invoke-WebRequest `
  "https://outlook.office365.com/EWS/Services.wsdl" `
  -Headers @{ Authorization = "Bearer $($token.AccessToken)" } -OutFile Services.wsdl

  Invoke-WebRequest "https://outlook.office365.com/EWS/messages.xsd" -Headers @{ Authorization = "Bearer $($token.AccessToken)" } -OutFile "messages.xsd"
Invoke-WebRequest "https://outlook.office365.com/EWS/types.xsd" -Headers @{ Authorization = "Bearer $($token.AccessToken)" } -OutFile "types.xsd"