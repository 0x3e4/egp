#requires -Version 5.1
<#
.SYNOPSIS
    Smoke-tests FindItem against the running proxy using samples/FindItem-Inbox.xml.

.DESCRIPTION
    Lists inbox messages received after the DateTimeReceived cutoff in the sample.
    Prints the pretty-printed SOAP response to stdout. Each <Message> in the result
    carries an ItemId you can copy into samples/GetItem-Single.xml for the next test.
#>
. "$PSScriptRoot\_common.ps1"
Invoke-EwsSoap -SoapAction 'FindItem' -SampleFile 'FindItem-Inbox.xml' | Format-EwsResponse
