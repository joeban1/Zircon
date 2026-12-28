# Sends the built game client to the server and to this PC. The server only lets in clients with exactly its own Zircon.dll,
# so both always get the same build. The bots read the one on this PC.
. (Join-Path $PSScriptRoot 'Common.ps1')

Invoke-Script {
    $release = Join-Path $repo 'artifacts\client'
    if (-not (Test-Path -LiteralPath (Join-Path $release 'manifest.json'))) { throw 'Run Build.ps1 first.' }
    if (-not (Test-Free (Join-Path $settings.Client 'Zircon.exe'))) { throw 'The game client is open on this PC. Close it first.' }

    'Sending the client. This takes a few minutes.'
    $zip = New-Zip $release

    $script:journal = Join-Path $settings.Client 'update.pending'
    Repair-Change $script:journal
    $backup = Join-Path $repo "artifacts\client-backups\$stamp-client"
    Install-Files $release $settings.Client $backup @('Data', 'Map', 'Sound', 'Config', 'Errors', 'Translations', 'Zircon.ini', 'update.pending', 'client-installed.json') 'client-installed.json'

    try { Invoke-Server 'client' $zip }
    catch {
        $problem = $_.Exception.Message
        $now = try { Invoke-Server 'client-hash' } catch { @() }
        if ($now -contains "HASH $(Get-Sha (Join-Path $release 'Zircon.dll'))") { 'The server does have the new client after all.' }
        else { Restore-Files $backup; throw "$problem The client on this PC was put back. Run this again before playing if the server could not be reached." }
    }
    finally { Remove-Item -LiteralPath $zip -Force }

    Remove-OldBackups (Join-Path $repo 'artifacts\client-backups') 'client' 3
    'Both clients match. Start ServerHost, or choose "Reread client version" under Settings.'
}
