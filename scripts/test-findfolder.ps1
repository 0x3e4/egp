#requires -Version 5.1
<#
.SYNOPSIS
    Smoke-tests FindFolder against the running proxy using samples/FindFolder-Inbox.xml.

.DESCRIPTION
    Resolves the inbox DistinguishedFolderId and returns the folder's
    FolderId, DisplayName, TotalCount, UnreadCount, ChildFolderCount.
#>
. "$PSScriptRoot\_common.ps1"
Invoke-EwsSoap -SoapAction 'FindFolder' -SampleFile 'FindFolder-Inbox.xml' | Format-EwsResponse
