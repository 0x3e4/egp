#requires -Version 5.1
<#
.SYNOPSIS
    Runs dotnet-svcutil against the EWS WSDL to regenerate the typed DTOs.

.DESCRIPTION
    Reads src/EwsGraphProxy.Host/Schemas/Services.wsdl, generates the C# DTOs
    into src/EwsGraphProxy.Soap/Generated/EwsGenerated.cs under the
    EwsGraphProxy.Soap.Generated namespace.

    Prerequisites:
      1. Schemas dropped in src/EwsGraphProxy.Host/Schemas/:
         - Services.wsdl  (with a <wsdl:service> block appended; see Schemas/README.md)
         - messages.xsd
         - types.xsd
      2. dotnet-svcutil installed:  dotnet tool install --global dotnet-svcutil
#>

$ErrorActionPreference = 'Stop'
$env:DOTNET_ROLL_FORWARD = 'Major'  # svcutil 8.0 targets .NET 9; roll forward to 10

$root      = $PSScriptRoot
$schemaDir = Join-Path $root 'src\EwsGraphProxy.Host\Schemas'
$wsdl      = Join-Path $schemaDir 'Services.wsdl'
$outDir    = Join-Path $root 'src\EwsGraphProxy.Soap\Generated'

if (-not (Test-Path $wsdl)) {
    throw "Schemas not found. Place Services.wsdl, messages.xsd, types.xsd in $schemaDir (see Schemas\README.md)."
}

if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Path $outDir | Out-Null }

Push-Location (Join-Path $root 'src\EwsGraphProxy.Soap')
try {
    dotnet-svcutil $wsdl `
        --namespace "*,EwsGraphProxy.Soap.Generated" `
        --outputDir Generated `
        --outputFile EwsGenerated.cs `
        --noLogo
} finally {
    Pop-Location
}

Write-Output "Done. Generated -> $outDir\EwsGenerated.cs"
