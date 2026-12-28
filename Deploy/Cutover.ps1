# Once only: moves the live data from the old DevExpress server folder to the new one. Close the old Server.exe first.
. (Join-Path $PSScriptRoot 'Common.ps1')
Invoke-Script { Invoke-Server 'cutover' }
