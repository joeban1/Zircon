# Runs on the server itself. The other scripts copy it over and call it.
param(
    [Parameter(Mandatory)][string]$Action,
    [Parameter(Mandatory)][string]$Server,
    [Parameter(Mandatory)][string]$Work,
    [string]$Old, [string]$Client, [string]$Stamp, [string]$Expected, [string]$Hash, [string]$Fail, [switch]$StopFirst
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
. (Join-Path $PSScriptRoot 'Files.ps1')

$protected = 'Database', 'Backup', 'Config', 'Translations', 'Server.ini', 'Server.ini.bak', 'Logs.txt', 'Chat Logs.txt', 'Errors.txt', 'Errors', 'HostErrors.txt', 'host.lock', 'stop.request', 'stop.receipt', 'update.pending', 'Datas', 'installed.json'
$clientProtected = 'Data', 'Map', 'Sound', 'Config', 'Errors', 'Translations', 'Zircon.ini', 'update.pending', 'client-installed.json'
$stage = Join-Path (Join-Path $Work 'incoming') $Stamp
$backups = Join-Path $Work 'backups'
$master = Join-Path $Server 'Database\System.db'
$players = Join-Path $Server 'Database\Users.db'
$script:lock = $null
$script:journal = Join-Path $Server 'update.pending'
$clientJournal = if ($Client) { Join-Path $Client 'update.pending' }

function Enter-Lock {
    # The same file ServerHost holds while it is open. Holding it keeps the server from starting until this is done.
    if ($script:lock) { return }
    if (-not (Test-Path -LiteralPath $Server)) { New-Item -ItemType Directory -Force -Path $Server | Out-Null }
    try { $script:lock = [IO.File]::Open((Join-Path $Server 'host.lock'), 'OpenOrCreate', 'ReadWrite', 'None') }
    catch { throw 'ServerHost is still open on the server. Stop it and close its window first. Nothing was changed.' }
}

function Stop-ServerHost {
    if (Test-Free (Join-Path $Server 'host.lock')) { 'ServerHost is already closed.'; return }
    $receipt = Join-Path $Server 'stop.receipt'
    Remove-Item -LiteralPath $receipt -Force -ErrorAction SilentlyContinue
    [IO.File]::WriteAllText((Join-Path $Server 'stop.new'), $Stamp)
    Move-Item -LiteralPath (Join-Path $Server 'stop.new') -Destination (Join-Path $Server 'stop.request') -Force
    $end = (Get-Date).AddSeconds(90)
    while (-not (Test-Free (Join-Path $Server 'host.lock'))) {
        if ((Get-Date) -gt $end) { throw 'ServerHost did not close within 90 seconds. Look at its window. Nothing was changed.' }
        Start-Sleep -Milliseconds 500
    }
    # A closed program could also have crashed, so it has to say itself that everything was saved.
    $answer = if (Test-Path -LiteralPath $receipt) { @(Get-Content -LiteralPath $receipt) } else { @() }
    if ($answer.Count -lt 2 -or $answer[0] -ne $Stamp -or $answer[1] -ne 'clean') { throw "ServerHost closed without confirming that everything was saved. $($answer | Select-Object -Skip 1) Look at Logs.txt on the server before going on. Nothing was changed." }
    'ServerHost has saved and closed.'
}

function Assert-OldClosed {
    if ($Old -and -not (Test-Free (Join-Path $Old 'Server.exe'))) { throw 'The old Server.exe is still open on the server. Close it first. Nothing was changed.' }
}

function Assert-Installed {
    if (-not (Test-Path -LiteralPath $players)) { throw 'The new server has no player data yet. Run Cutover.ps1 first.' }
}

function Assert-Space([int]$Megabytes) {
    $free = [int]((Get-PSDrive -Name $Work.Substring(0, 1)).Free / 1MB)
    if ($free -lt $Megabytes) { throw "Only $free MB is free on the server, and this needs $Megabytes MB. Nothing was changed." }
}

function Expand-Stage {
    $zip = "$stage.zip"
    if (-not (Test-Path -LiteralPath $zip)) { throw 'The upload is missing.' }
    if ((Get-Sha $zip) -ne $Hash) { throw 'The upload did not arrive in one piece. Nothing was changed.' }
    Expand-Archive -LiteralPath $zip -DestinationPath $stage -Force
    Remove-Item -LiteralPath $zip -Force
}

try {
    foreach ($folder in (Join-Path $Work 'incoming'), $backups) { if (-not (Test-Path -LiteralPath $folder)) { New-Item -ItemType Directory -Force -Path $folder | Out-Null } }
    # Uploads that never finished.
    Get-ChildItem -LiteralPath (Join-Path $Work 'incoming') | Where-Object { $_.LastWriteTime -lt (Get-Date).AddDays(-1) } | Remove-Item -Recurse -Force

    # Whatever is asked, a job that was cut off is put right first.
    foreach ($note in @($script:journal, $clientJournal)) { if ($note -and (Test-Path -LiteralPath $note)) { Enter-Lock; Repair-Change $note } }

    switch ($Action) {
        'prepare' { }

        'status' {
            $installed = Read-Manifest (Join-Path $Server 'installed.json')
            "New server:   $(if ($installed) { $installed.Commit + ', installed ' + $installed.Made } else { 'not installed' })"
            "Player data:  $(if (Test-Path -LiteralPath $players) { 'in ' + $Server } else { 'still in the old folder' })"
            "ServerHost:   $(if (Test-Free (Join-Path $Server 'host.lock')) { 'closed' } else { 'open' })"
            "Old server:   $(if (-not $Old -or -not (Test-Path -LiteralPath (Join-Path $Old 'Server.exe'))) { 'not there' } elseif (Test-Free (Join-Path $Old 'Server.exe')) { 'closed' } else { 'open' })"
            "Free space:   $([Math]::Round((Get-PSDrive -Name $Work.Substring(0, 1)).Free / 1GB, 1)) GB"
        }

        'stop' { Stop-ServerHost }

        'install' {
            Assert-Space 300
            Expand-Stage
            if ($StopFirst) { Stop-ServerHost }
            Enter-Lock
            $backup = Join-Path $backups "$Stamp-app"
            Install-Files $stage $Server $backup $protected 'installed.json'
            Invoke-Tidy { Remove-Item -LiteralPath $stage -Recurse -Force; Remove-OldBackups $backups 'app' 3 }
        }

        'rollback' {
            Enter-Lock
            $backup = Get-ChildItem -LiteralPath $backups -Directory | Where-Object { $_.Name -match '^\d{8}-\d{6}-app$' -and (Test-Path -LiteralPath (Join-Path $_.FullName 'installed.json')) -and (Test-Path -LiteralPath (Join-Path $_.FullName 'installed.txt')) } | Sort-Object Name -Descending | Select-Object -First 1
            if (-not $backup) { throw 'There is no earlier release to go back to.' }
            Start-Change 'files' $backup.FullName
            Restore-Files $backup.FullName
            Complete-Change
            Invoke-Tidy { Rename-Item -LiteralPath $backup.FullName -NewName ($backup.Name -replace 'app$', 'used'); Remove-OldBackups $backups 'used' 1 }
            "Back to $((Read-Manifest (Join-Path $Server 'installed.json')).Commit). The database and settings were not touched."
        }

        'cutover' {
            Assert-Space 300
            Assert-OldClosed
            Enter-Lock
            if (-not (Test-Path -LiteralPath (Join-Path $Server 'ServerHost.exe'))) { throw 'Install the new server first, with Deploy-Server.ps1.' }
            if (Test-Path -LiteralPath $players) { throw 'The new server already has player data. Nothing was changed.' }

            foreach ($name in 'Database\System.db', 'Database\Users.db', 'Server.ini', 'Config', 'Translations') {
                if (-not (Test-Path -LiteralPath (Join-Path $Old $name))) { throw "$name is missing in the old folder. Nothing was changed." }
            }

            # Users.db goes last: it is what marks the move as finished. Store holds payments that were not handled yet.
            $folders = @('Config', 'Translations', 'Database\Store' | ForEach-Object { Join-Path $Old $_ } | Where-Object { Test-Path -LiteralPath $_ })
            $files = @(Get-ChildItem -LiteralPath $folders -Recurse -File | ForEach-Object { $_.FullName.Substring($Old.TrimEnd('\').Length + 1) })
            $files += 'Logs.txt', 'Chat Logs.txt' | Where-Object { Test-Path -LiteralPath (Join-Path $Old $_) }
            $files += 'Server.ini', 'Database\System.db', 'Database\Users.db'
            Set-Everywhere '' @($files | ForEach-Object { Join-Path $Server $_ }) (Join-Path $backups "$Stamp-cutover") @($files | ForEach-Object { Join-Path $Old $_ })

            Set-Content -LiteralPath (Join-Path $Old 'MOVED.txt') -Encoding UTF8 -Value "The live server moved to $Server on $(Get-Date -Format g). Starting Server.exe here would run on old player data. Back-To-Old.ps1 brings the current data back first."
            "Moved $($files.Count) files. The old folder still has everything, but is out of date from now on."
        }

        'back-to-old' {
            Assert-Installed
            Assert-OldClosed
            Enter-Lock
            $backup = Join-Path $backups "$Stamp-old"
            New-Item -ItemType Directory -Force -Path $backup | Out-Null
            $files = @()
            $store = Join-Path $Server 'Database\Store'
            if (Test-Path -LiteralPath $store) { $files += Get-ChildItem -LiteralPath $store -Recurse -File | ForEach-Object { $_.FullName.Substring($Server.TrimEnd('\').Length + 1) } }
            $files += 'Database\System.db', 'Database\Users.db'
            Set-Everywhere '' @($files | ForEach-Object { Join-Path $Old $_ }) $backup @($files | ForEach-Object { Join-Path $Server $_ })

            # Without its player data the new server can't be started by mistake, and a later cutover can run again.
            $parked = Join-Path $Server "Database\before-$Stamp"
            New-Item -ItemType Directory -Force -Path $parked | Out-Null
            foreach ($name in 'Users.db', 'System.db') { Move-Item -LiteralPath (Join-Path $Server "Database\$name") -Destination $parked }
            Remove-Item -LiteralPath (Join-Path $Old 'MOVED.txt') -Force -ErrorAction SilentlyContinue
            'The current data is back in the old folder. Start Server.exe there.'
        }

        'master' {
            $path = if (Test-Path -LiteralPath $players) { $master } else { Join-Path $Old 'Database\System.db' }
            "PATH $path"
            "HASH $(Get-Sha $path)"
        }

        'publish' {
            Assert-Space 100
            Assert-Installed
            $file = "$stage.db"
            if ((Get-Sha $file) -ne $Hash) { throw 'The upload did not arrive in one piece. Nothing was changed.' }
            Enter-Lock

            if ((Get-Sha $master) -ne $Expected) { throw "The server's database changed after you got your copy. Get the latest first. Nothing was changed." }

            'Checking against the player data...'
            & (Join-Path $Server 'DatabaseTool.exe') check $master $file --players $players --config (Join-Path $Server 'Server.ini')
            if ($LASTEXITCODE -ne 0) { throw 'This database would harm the players or stop the server. Nothing was changed.' }

            $backup = Join-Path $backups "$Stamp-db"
            Copy-Checked $players (Join-Path $backup 'Users.db')
            Set-Everywhere $file @($master, (Join-Path $Client 'Data\System.db')) $backup
            Invoke-Tidy { Remove-Item -LiteralPath $file -Force; Remove-OldBackups $backups 'db' 10 }
            'The server and its client copy have the new database.'
        }

        'client' {
            Assert-Space 300
            Expand-Stage
            if (-not (Test-Free (Join-Path $Client 'Zircon.exe'))) { throw 'The game client is open on the server. Close it first. Nothing was changed.' }
            Enter-Lock
            Assert-OldClosed
            $script:journal = $clientJournal
            Install-Files $stage $Client (Join-Path $backups "$Stamp-client") $clientProtected 'client-installed.json'
            Invoke-Tidy { Remove-Item -LiteralPath $stage -Recurse -Force; Remove-OldBackups $backups 'client' 3 }
        }

        'client-hash' { "HASH $(Get-Sha (Join-Path $Client 'Zircon.dll'))" }

        default { throw "Unknown action $Action." }
    }

    exit 0
}
catch {
    "PROBLEM: $($_.Exception.Message)"
    exit 1
}
finally {
    if ($script:lock) { $script:lock.Dispose() }
}
