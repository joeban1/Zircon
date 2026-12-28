# Puts a System.db on the server, in both game clients and in MirBot. Either all of them get it, or none.
param([Parameter(Mandatory)][string]$File, [Parameter(Mandatory)][string]$ExpectedHash)
. (Join-Path $PSScriptRoot 'Common.ps1')

Invoke-Script {
    if (-not (Test-Free (Join-Path $settings.Client 'Zircon.exe'))) { throw 'The game client is open on this PC. Close it first.' }

    $hash = Get-Sha $File
    'Publishing. This takes about a minute.'

    $targets = @(Join-Path $settings.Client 'Data\System.db')
    if ($settings.MirBot) { $targets += Join-Path $settings.MirBot 'Data\System.db' }

    $root = Join-Path (Split-Path -Parent (Split-Path -Parent $File)) 'PublishBackups'
    New-Item -ItemType Directory -Force -Path $root | Out-Null
    $script:journal = Join-Path $root 'update.pending'
    Repair-Change $script:journal

    # This PC first and the server last. The server does all of its own checks and either finishes or changes nothing.
    $backup = Join-Path $root $stamp
    Set-Everywhere $File $targets $backup

    try {
        Invoke-Server 'publish' $File $ExpectedHash
    }
    catch {
        $problem = $_.Exception.Message

        # It may have worked with only the connection lost. The server knows, and tidies up first if it was cut off.
        $now = try { Invoke-Server 'master' } catch { @() }
        if ($now -contains "HASH $hash") { 'The server does have the new database after all.' }
        elseif ($now -match '^HASH ') { Undo-Everywhere $backup; throw "$problem The copies on this PC were put back." }
        else { throw "$problem The server can't be asked how it ended, so the copies on this PC are still the new ones. When it answers again, choose 'Get latest from server' to see which database it has." }
    }

    foreach ($target in $targets) { if ((Get-Sha $target) -ne $hash) { throw "$target is not the published file. Copy it again before playing." } }
    "All $($targets.Count + 2) copies match$(if (-not $settings.MirBot) { ' (no MirBot folder is set, so its copy was skipped)' }). Start ServerHost on the server, then restart MirBot so the bots read the new database."
}
