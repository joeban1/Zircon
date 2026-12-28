. (Join-Path $PSScriptRoot 'Common.ps1')
Invoke-Script { Invoke-Server 'status' }
