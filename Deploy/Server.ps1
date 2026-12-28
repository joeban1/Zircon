# Runs on the server itself. The other scripts copy it over and call it.
param(
    [Parameter(Mandatory)][string]$Action,
    [Parameter(Mandatory)][string]$Server,
    [Parameter(Mandatory)][string]$Work,
    [string]$Old, [string]$Client, [string]$Stamp, [string]$Expected, [string]$Hash, [string]$Fail, [string]$Ask, [switch]$StopFirst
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
$serverJournal = Join-Path $Server 'update.pending'
$clientJournal = if ($Client) { Join-Path $Client 'update.pending' }
$script:journal = $serverJournal
$cancelled = Join-Path $Work 'cancelled'

function Enter-Lock([int]$Wait = 0) {
    # The same file ServerHost holds while it is open. Holding it keeps the server from starting until this is done.
    if ($script:lock) { return }
    if (-not (Test-Path -LiteralPath $Server)) { New-Item -ItemType Directory -Force -Path $Server | Out-Null }
    $end = (Get-Date).AddSeconds($Wait)
    while (-not $script:lock) {
        try { $script:lock = [IO.File]::Open((Join-Path $Server 'host.lock'), 'OpenOrCreate', 'ReadWrite', 'None') }
        catch {
            if ((Get-Date) -ge $end) { throw 'ServerHost is still open on the server, or another job is running. Stop it and close its window first. Nothing was changed.' }
            Start-Sleep -Milliseconds 500
        }
    }

    # This PC may have given up on a job that only started now. Then it must not go ahead any more.
    if ($Stamp -and $Action -ne 'result' -and (Test-Path -LiteralPath (Join-Path $cancelled $Stamp))) { throw 'This job was called off in the meantime. Nothing was changed.' }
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

# The program that is going to run has to load the real data, player by player, before it gets it. A table or record it
# doesn't know would be dropped at its first save. $Program is the folder of that program.
function Assert-CanRun([string]$Program, [string]$System, [string]$Users, [string]$Config) {
    'Checking that this version can run the player data...'
    & (Join-Path $Program 'DatabaseTool.exe') check $System $System --players $Users --config $Config --strict
    if ($LASTEXITCODE -ne 0) { throw 'This version of the server would lose player data or not start. Nothing was changed.' }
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

    # First the server has to stop, as everything after this needs the lock it holds.
    if ($Action -eq 'stop' -or $StopFirst) { Stop-ServerHost }
    if ($Action -in 'install', 'rollback', 'cutover', 'back-to-old', 'publish', 'client') { Enter-Lock }
    if ($Action -eq 'result') { Enter-Lock 240 }

    # Whatever is asked, a job that was cut off is put right first.
    foreach ($note in $serverJournal, $clientJournal) {
        if (-not $note -or -not (Test-Path -LiteralPath $note)) { continue }
        Enter-Lock
        Assert-OldClosed
        $script:journal = $note
        Repair-Change
    }
    $script:journal = $serverJournal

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

        'stop' { }

        # Whether a job got finished. If not, it is called off for good, so that both sides know the same.
        'result' {
            $finished = @(Get-ChildItem -LiteralPath $backups -Directory -Filter "$Ask-*" | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'done.txt') })
            if ($finished.Count) { 'RESULT done' }
            else {
                New-Item -ItemType Directory -Force -Path $cancelled | Out-Null
                Set-Content -LiteralPath (Join-Path $cancelled $Ask) -Value (Get-Date -Format s)
                'RESULT cancelled'
            }
        }

        'install' {
            Assert-Space 300
            Expand-Stage
            $items = @(Get-ReleaseItems $stage $Server $protected 'installed.json')
            if (Test-Path -LiteralPath $players) { Assert-CanRun $stage $master $players (Join-Path $Server 'Server.ini') }
            Invoke-Change $items (Join-Path $backups "$Stamp-app") $Stamp
            "Installed $((Read-Manifest (Join-Path $Server 'installed.json')).Commit)."
            Invoke-Tidy { Remove-Item -LiteralPath $stage -Recurse -Force; Remove-OldBackups $backups 'app' 3 }
        }

        'rollback' {
            if ($script:repaired -eq 'rollback') { "Back to $((Read-Manifest (Join-Path $Server 'installed.json')).Commit). The database and settings were not touched."; break }

            # The first release has nothing before it, and undoing that would leave no server at all.
            $backup = Get-ChildItem -LiteralPath $backups -Directory | Where-Object { $_.Name -match '^\d{8}-\d{6}(-[0-9a-f]{8})?-app$' -and (Test-Path -LiteralPath (Join-Path $_.FullName 'done.txt')) } | Sort-Object Name -Descending | Select-Object -First 1
            if (-not $backup -or -not (Get-Content -LiteralPath (Join-Path $backup.FullName 'undo.json') -Raw | ConvertFrom-Json | ForEach-Object { $_ } | Where-Object { $_.To -like '*\installed.json' -and $_.Before -ne $missing })) { throw 'There is no earlier release to go back to.' }

            if (Test-Path -LiteralPath $players) {
                # Put the earlier version together somewhere else and let it try first.
                $trial = Join-Path $Work "trial-$Stamp"
                foreach ($file in (Read-Manifest (Join-Path $Server 'installed.json')).Files) { $name = Resolve-Inside $Server $file.Path; Copy-Checked (Join-Path $Server $name) (Join-Path $trial $name) }
                $entries = Get-Content -LiteralPath (Join-Path $backup.FullName 'undo.json') -Raw | ConvertFrom-Json
                foreach ($entry in $entries) {
                    $target = Join-Path $trial (Resolve-Inside $Server $entry.To.Substring($Server.TrimEnd('\').Length + 1))
                    if ($entry.Before -ne $missing) { Copy-Checked (Join-Path $backup.FullName $entry.Keep) $target } elseif (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Force }
                }
                try { Assert-CanRun $trial $master $players (Join-Path $Server 'Server.ini') } finally { Remove-Item -LiteralPath $trial -Recurse -Force -ErrorAction SilentlyContinue }
            }

            [IO.File]::WriteAllText($script:journal, ([pscustomobject]@{ Action = 'rollback'; Backup = $backup.FullName; Stamp = $Stamp; Started = (Get-Date -Format s) } | ConvertTo-Json))
            Undo-Change $backup.FullName
            "Back to $((Read-Manifest (Join-Path $Server 'installed.json')).Commit). The database and settings were not touched."
        }

        'cutover' {
            Assert-Space 300
            Assert-OldClosed
            if (-not (Test-Path -LiteralPath (Join-Path $Server 'ServerHost.exe'))) { throw 'Install the new server first, with Deploy-Server.ps1.' }
            if (Test-Path -LiteralPath $players) { throw 'The new server already has player data. Nothing was changed.' }

            foreach ($name in 'Database\System.db', 'Database\Users.db', 'Server.ini', 'Config', 'Translations') {
                if (-not (Test-Path -LiteralPath (Join-Path $Old $name))) { throw "$name is missing in the old folder. Nothing was changed." }
            }

            Assert-CanRun $Server (Join-Path $Old 'Database\System.db') (Join-Path $Old 'Database\Users.db') (Join-Path $Old 'Server.ini')

            # Store holds payments that were not handled yet.
            $folders = @('Config', 'Translations', 'Database\Store' | ForEach-Object { Join-Path $Old $_ } | Where-Object { Test-Path -LiteralPath $_ })
            $files = @(Get-ChildItem -LiteralPath $folders -Recurse -File | ForEach-Object { $_.FullName.Substring($Old.TrimEnd('\').Length + 1) })
            $files += 'Logs.txt', 'Chat Logs.txt' | Where-Object { Test-Path -LiteralPath (Join-Path $Old $_) }
            $files += 'Server.ini', 'Database\System.db', 'Database\Users.db'
            Invoke-Change @($files | ForEach-Object { [pscustomobject]@{ From = (Join-Path $Old $_); To = (Join-Path $Server $_) } }) (Join-Path $backups "$Stamp-cutover") $Stamp

            Invoke-Tidy { Set-Content -LiteralPath (Join-Path $Old 'MOVED.txt') -Encoding UTF8 -Value "The live server moved to $Server on $(Get-Date -Format g). Starting Server.exe here would run on old player data. Back-To-Old.ps1 brings the current data back first." }
            "Moved $($files.Count) files. The old folder still has everything, but is out of date from now on."
        }

        'back-to-old' {
            Assert-Installed
            Assert-OldClosed

            # The old program can't be asked, but its own files show every table and field it knows.
            foreach ($name in 'System.db', 'Users.db') {
                & (Join-Path $Server 'DatabaseTool.exe') format (Join-Path $Old "Database\$name") (Join-Path $Server "Database\$name")
                if ($LASTEXITCODE -ne 0) { throw "The old server can't read everything in the current $name, and would drop it. Nothing was changed." }
            }

            $files = @()
            $store = Join-Path $Server 'Database\Store'
            if (Test-Path -LiteralPath $store) { $files += Get-ChildItem -LiteralPath $store -Recurse -File | ForEach-Object { $_.FullName.Substring($Server.TrimEnd('\').Length + 1) } }
            $files += 'Database\System.db', 'Database\Users.db'

            # The data moves in one go: afterwards only the old server has it, so the two can never both be played on.
            # The backup keeps a copy of all of it.
            $items = @($files | ForEach-Object { [pscustomobject]@{ From = (Join-Path $Server $_); To = (Join-Path $Old $_) } })
            $items += $files | ForEach-Object { [pscustomobject]@{ From = $null; To = (Join-Path $Server $_) } }
            Invoke-Change $items (Join-Path $backups "$Stamp-old") $Stamp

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
            if ((Get-Sha $master) -ne $Expected) { throw "The server's database changed after you got your copy. Get the latest first. Nothing was changed." }

            'Checking against the player data, with a trial start...'
            & (Join-Path $Server 'DatabaseTool.exe') check $master $file --players $players --config (Join-Path $Server 'Server.ini')
            if ($LASTEXITCODE -ne 0) { throw 'This database would harm the players or stop the server. Nothing was changed.' }
            if ((Get-Sha $file) -ne $Hash) { throw 'The upload changed while it was being checked. Nothing was changed.' }

            $backup = Join-Path $backups "$Stamp-db"
            Copy-Checked $players (Join-Path $backup 'Users.db')
            Invoke-Change @($master, (Join-Path $Client 'Data\System.db') | ForEach-Object { [pscustomobject]@{ From = $file; To = $_ } }) $backup $Stamp
            'The server and its client copy have the new database.'
            Invoke-Tidy { Remove-Item -LiteralPath $file -Force; Remove-OldBackups $backups 'db' 10 }
        }

        'client' {
            Assert-Space 300
            Expand-Stage
            if (-not (Test-Free (Join-Path $Client 'Zircon.exe'))) { throw 'The game client is open on the server. Close it first. Nothing was changed.' }
            Assert-OldClosed
            $script:journal = $clientJournal
            Invoke-Change @(Get-ReleaseItems $stage $Client $clientProtected 'client-installed.json') (Join-Path $backups "$Stamp-client") $Stamp
            'The server has the new client.'
            Invoke-Tidy { Remove-Item -LiteralPath $stage -Recurse -Force; Remove-OldBackups $backups 'client' 3 }
        }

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
