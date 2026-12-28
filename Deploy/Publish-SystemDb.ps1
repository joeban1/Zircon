# Puts a System.db on the server, in both game clients and in MirBot. Either all of them get it, or none.
param([Parameter(Mandatory)][string]$File, [Parameter(Mandatory)][string]$ExpectedHash)
. (Join-Path $PSScriptRoot 'Common.ps1')

Invoke-Script {
    if (-not (Test-Free (Join-Path $settings.Client 'Zircon.exe'))) { throw 'The game client is open on this PC. Close it first.' }

    $root = Join-Path (Split-Path -Parent (Split-Path -Parent $File)) 'PublishBackups'
    New-Item -ItemType Directory -Force -Path $root | Out-Null
    Resolve-Journal (Join-Path $root 'update.pending')

    $targets = @(Join-Path $settings.Client 'Data\System.db')
    if ($settings.MirBot) { $targets += Join-Path $settings.MirBot 'Data\System.db' }

    # A copy of its own, so that saving in the editor meanwhile can't change what is being published.
    $backup = Join-Path $root "$stamp-pc"
    $source = Join-Path $backup 'published.db'
    Copy-Checked $File $source

    'Publishing. This takes two to four minutes while the server checks it.'
    Invoke-Both @($targets | ForEach-Object { [pscustomobject]@{ From = $source; To = $_ } }) $backup 'publish' $source $ExpectedHash
    Invoke-Tidy { Remove-OldBackups $root 'pc' 10 }

    "All $($targets.Count + 2) copies match$(if (-not $settings.MirBot) { ' (no MirBot folder is set, so its copy was skipped)' }). Start ServerHost on the server, then restart MirBot so the bots read the new database."
}
