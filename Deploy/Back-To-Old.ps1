# Puts the current player data back in the old server folder, so the old Server.exe can carry on from here.
. (Join-Path $PSScriptRoot 'Common.ps1')
Invoke-Script { Connect-Server; Invoke-Server 'back-to-old' }
