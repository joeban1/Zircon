# Goes back to the server release before this one and keeps the current player data.
. (Join-Path $PSScriptRoot 'Common.ps1')
Invoke-Script { Connect-Server; Invoke-Server 'rollback' }
