#requires -Version 5.1
<#
.SYNOPSIS
    Smoke-tests SendItem against the running proxy using samples/SendItem-Draft.xml.

.DESCRIPTION
    Sends the draft whose ItemId you've pasted into the sample. Get a draft id by
    POSTing a CreateItem with MessageDisposition="SaveOnly" first (not currently
    a one-liner sample - copy CreateItem-SendMail.xml and change the disposition).
#>
. "$PSScriptRoot\_common.ps1"
Invoke-EwsSoap -SoapAction 'SendItem' -SampleFile 'SendItem-Draft.xml' | Format-EwsResponse
