. (Join-Path $PSScriptRoot 'Common.ps1')
Invoke-Script { Connect-Server; Invoke-Server 'status' }
