#requires -Version 5.1
<#
.SYNOPSIS
    Smoke-tests CreateItem (SendAndSaveCopy) against the running proxy.

.DESCRIPTION
    Sends an actual email from alice@contoso.com to alice@contoso.com via Graph's
    /sendMail and saves a copy to Sent Items. Verify by running test-finditem.ps1
    afterwards; the message will appear in the inbox within seconds.

    WARNING: this sends a real email. Subject is timestamped so you can tell
    multiple test runs apart.
#>
. "$PSScriptRoot\_common.ps1"
Invoke-EwsSoap -SoapAction 'CreateItem' -SampleFile 'CreateItem-SendMail.xml' | Format-EwsResponse
