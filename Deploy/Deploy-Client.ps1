# Sends the built game client to the server and to this PC. The server only lets in clients with exactly its own Zircon.dll,
# so both always get the same build. The bots read the one on this PC.
. (Join-Path $PSScriptRoot 'Common.ps1')

Invoke-Script {
    $release = Join-Path $repo 'artifacts\client'
    if (-not (Test-Path -LiteralPath (Join-Path $release 'manifest.json'))) { throw 'Run Build.ps1 first.' }
    if (-not (Test-Free (Join-Path $settings.Client 'Zircon.exe'))) { throw 'The game client is open on this PC. Close it first.' }

    Connect-Server
    'Sending the client...'
    $hash = Send-Release $release

    $backup = Join-Path $repo "artifacts\client-backups\$stamp-client"
    Install-Files $release $settings.Client $backup @('Data', 'Map', 'Sound', 'Config', 'Errors', 'Translations', 'Zircon.ini', 'client-installed.json') 'client-installed.json'

    try { Invoke-Server 'client' $hash }
    catch {
        $problem = $_
        Restore-Files $backup
        throw "$($problem.Exception.Message) The client on this PC was put back."
    }

    Remove-OldBackups (Join-Path $repo 'artifacts\client-backups') 'client' 3
    'Both clients match. Start ServerHost, or choose "Reread client version" under Settings.'
}
