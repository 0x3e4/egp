#requires -Version 5.1
<#
.SYNOPSIS
    Smoke-tests GetAttachment against the running proxy using
    samples/GetAttachment-Single.xml.

.DESCRIPTION
    Fetches one attachment's Base64-encoded content. The sample file ships
    with a placeholder Id - update it from a previous GetItem response on a
    message where HasAttachments=true.
#>
. "$PSScriptRoot\_common.ps1"
Invoke-EwsSoap -SoapAction 'GetAttachment' -SampleFile 'GetAttachment-Single.xml' | Format-EwsResponse
