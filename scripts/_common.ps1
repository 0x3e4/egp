#requires -Version 5.1
# Shared helpers for the test-*.ps1 scripts in this folder.
# Dot-source from each script: . "$PSScriptRoot\_common.ps1"

$script:ProxyBaseUrl = 'https://egp-test.contoso.local'
$script:EwsEndpoint  = "$script:ProxyBaseUrl/EWS/Exchange.asmx"
$script:RepoRoot     = Split-Path -Parent $PSScriptRoot

function Invoke-EwsSoap {
    param(
        [Parameter(Mandatory)][string]$SoapAction,  # e.g. "FindItem"
        [Parameter(Mandatory)][string]$SampleFile   # e.g. "FindItem-Inbox.xml"
    )
    $body = Get-Content -Raw -Path (Join-Path $script:RepoRoot "samples\$SampleFile")
    $action = "http://schemas.microsoft.com/exchange/services/2006/messages/$SoapAction"
    $headers = @{ SOAPAction = "`"$action`"" }

    # Windows PowerShell 5.1 has no -SkipCertificateCheck; trust everything for this session.
    if ($PSVersionTable.PSVersion.Major -lt 7) {
        Add-Type @'
using System.Net;
using System.Security.Cryptography.X509Certificates;
public class TrustAll : ICertificatePolicy {
    public bool CheckValidationResult(ServicePoint sp, X509Certificate c, WebRequest r, int p) { return true; }
}
'@ -ErrorAction SilentlyContinue
        [System.Net.ServicePointManager]::CertificatePolicy = New-Object TrustAll
    }

    try {
        if ($PSVersionTable.PSVersion.Major -ge 7) {
            return Invoke-WebRequest -Uri $script:EwsEndpoint -Method Post `
                -ContentType 'text/xml; charset=utf-8' -Headers $headers -Body $body `
                -SkipCertificateCheck
        } else {
            return Invoke-WebRequest -Uri $script:EwsEndpoint -Method Post `
                -ContentType 'text/xml; charset=utf-8' -Headers $headers -Body $body
        }
    } catch {
        # Non-2xx: surface the response body (SOAP fault, error envelope, etc.) instead of swallowing it.
        $err = $_.Exception
        $resp = $err.Response
        if ($resp) {
            $code = [int]$resp.StatusCode
            try {
                $stream = $resp.GetResponseStream()
                $reader = New-Object System.IO.StreamReader($stream)
                $content = $reader.ReadToEnd()
            } catch { $content = "<could not read response body: $($_.Exception.Message)>" }
            Write-Host "HTTP $code returned. Body:" -ForegroundColor Red
            [pscustomobject]@{ StatusCode = $code; Content = $content; RawContentLength = $content.Length }
        } else {
            Write-Host "Request failed without a response: $($err.Message)" -ForegroundColor Red
            $null
        }
    }
}

function Format-EwsResponse {
    param([Parameter(Mandatory, ValueFromPipeline)]$Response)
    process {
        Write-Host "HTTP $($Response.StatusCode) - $($Response.RawContentLength) bytes" -ForegroundColor Green
        try {
            $xml = [xml]$Response.Content
            $sw = New-Object System.IO.StringWriter
            $xw = New-Object System.Xml.XmlTextWriter($sw)
            $xw.Formatting = 'Indented'
            $xml.WriteContentTo($xw)
            $sw.ToString()
        } catch {
            $Response.Content
        }
    }
}
