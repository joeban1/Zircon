# Sends the built server to the VM. The database, settings, maps and logs are never touched.
param([switch]$StopServer)
. (Join-Path $PSScriptRoot 'Common.ps1')

Invoke-Script {
    $release = Join-Path $repo 'artifacts\server'
    if (-not (Test-Path -LiteralPath (Join-Path $release 'manifest.json'))) { throw 'Run Build.ps1 first.' }

    Connect-Server
    'Sending the server...'
    $hash = Send-Release $release
    if ($StopServer) { Invoke-Server 'stop' }
    Invoke-Server 'install' $hash
    'Start ServerHost from its shortcut or folder on the server. A program started from here would stop with this connection.'
}
