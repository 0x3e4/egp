#requires -Version 5.1
<#
.SYNOPSIS
    Smoke-tests GetItem against the running proxy using samples/GetItem-Single.xml.

.DESCRIPTION
    Fetches one message by ItemId and returns the full property set (body, recipients,
    InternetMessageHeaders, ConversationId, etc.).

    NOTE: The sample file ships with one specific ItemId. Replace it with an Id you
    got back from a recent test-finditem.ps1 run; old IDs may have aged out.
#>
. "$PSScriptRoot\_common.ps1"
Invoke-EwsSoap -SoapAction 'GetItem' -SampleFile 'GetItem-Single.xml' | Format-EwsResponse
