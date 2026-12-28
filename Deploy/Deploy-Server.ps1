# Sends the built server to the VM. The database, settings, maps and logs are never touched.
param([switch]$StopServer)
. (Join-Path $PSScriptRoot 'Common.ps1')

Invoke-Script {
    $release = Join-Path $repo 'artifacts\server'
    if (-not (Test-Path -LiteralPath (Join-Path $release 'manifest.json'))) { throw 'Run Build.ps1 first.' }

    'Sending the server. This takes about a minute.'
    $zip = New-Zip $release
    try { Invoke-Server 'install' $zip -StopFirst:$StopServer } finally { Remove-Item -LiteralPath $zip -Force }
    'Start ServerHost from its shortcut or folder on the server. A program started from here would stop with this connection.'
}
