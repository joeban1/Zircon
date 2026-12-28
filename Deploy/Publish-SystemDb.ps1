# Puts a System.db on the server, in both game clients and in MirBot. Either all of them get it, or none.
param([Parameter(Mandatory)][string]$File, [Parameter(Mandatory)][string]$ExpectedHash)
. (Join-Path $PSScriptRoot 'Common.ps1')

Invoke-Script {
    if (-not (Test-Free (Join-Path $settings.Client 'Zircon.exe'))) { throw 'The game client is open on this PC. Close it first.' }

    $hash = Get-Sha $File
    Connect-Server
    'Sending the database...'
    Send-File $File "$($settings.VmWork)\incoming\$stamp.db"

    $targets = @(Join-Path $settings.Client 'Data\System.db')
    if ($settings.MirBot) { $targets += Join-Path $settings.MirBot 'Data\System.db' }

    # This PC first and the server last. The server does all of its own checks and either finishes or changes nothing.
    $backup = Join-Path (Join-Path (Split-Path -Parent (Split-Path -Parent $File)) 'PublishBackups') $stamp
    Set-Everywhere $File $targets $backup

    try {
        Invoke-Server 'publish' $hash $ExpectedHash
    }
    catch {
        $problem = $_
        Undo-Everywhere $backup
        throw "$($problem.Exception.Message) The copies on this PC were put back."
    }

    foreach ($target in $targets) { if ((Get-Sha $target) -ne $hash) { throw "$target is not the published file. Copy it again before playing." } }
    'All four copies match. Start ServerHost on the server, then restart MirBot so the bots read the new database.'
}
