#requires -Version 5.1
<#
.SYNOPSIS
    Smoke-tests SyncFolderHierarchy against the running proxy.

.DESCRIPTION
    First run: send SyncFolderHierarchy-Initial.xml (no SyncState). Response
    returns all current folders as <t:Create> plus a fresh SyncState token.

    Subsequent runs: paste that token into a copy of the sample as
    <m:SyncState>...</m:SyncState> (between FolderShape/SyncFolderId and the
    closing tag), and re-run. Response will then return only Create/Delete
    diffs since the previous call.

    NOTE: State store is in-memory - lost on proxy restart. Restart =
    re-issue token = treat as first sync.
#>
. "$PSScriptRoot\_common.ps1"
Invoke-EwsSoap -SoapAction 'SyncFolderHierarchy' -SampleFile 'SyncFolderHierarchy-Initial.xml' | Format-EwsResponse
