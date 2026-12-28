# Tries every server step on stand-in folders on this PC, breaking each one on purpose. Never touches the real server.
# Needs a built release, and an old server folder to copy that has player data: Rehearse.ps1 -OldServer <folder> -Good <db> -Harmful <db>
param([Parameter(Mandatory)][string]$OldServer, [Parameter(Mandatory)][string]$Good, [Parameter(Mandatory)][string]$Harmful)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
. (Join-Path $PSScriptRoot 'Files.ps1')
Add-Type -AssemblyName System.IO.Compression.FileSystem

$root = Join-Path ([IO.Path]::GetTempPath()) "zircon-rehearsal-$PID"
$server = "$root\new"; $work = "$root\work"; $old = "$root\old"; $client = "$root\client"
$release = Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts\server'
$failed = 0; $count = 0; $clock = Get-Date '2026-01-01'

function Tree([string[]]$Folders) {
    # Everything that matters, as one text. The lock file and backups come and go.
    ($Folders | ForEach-Object { if (Test-Path -LiteralPath $_) { Get-ChildItem -LiteralPath $_ -Recurse -File | Where-Object Name -NotIn 'host.lock' | ForEach-Object { "$($_.FullName) $(Get-Sha $_.FullName)" } } } | Sort-Object) -join "`n"
}

function Call([string]$Action, [string]$Stamp, [string]$Hash, [string]$Expected, [string]$Fail) {
    $arguments = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $PSScriptRoot 'Server.ps1'), '-Action', $Action, '-Server', $server, '-Work', $work, '-Old', $old, '-Client', $client)
    if ($Stamp) { $arguments += '-Stamp', $Stamp }; if ($Hash) { $arguments += '-Hash', $Hash }; if ($Expected) { $arguments += '-Expected', $Expected }; if ($Fail) { $arguments += '-Fail', $Fail }
    $script:output = (& powershell @arguments) -join "`n"
    $LASTEXITCODE
}

function Check([string]$Name, [bool]$Passed) {
    $script:count++
    if ($Passed) { "PASS  $Name" } else { $script:failed++; "FAIL  $Name`n$($script:output)" }
}

function Refused([string]$Name, [scriptblock]$Run, [string]$Because, [string[]]$Unchanged = @($server, $old, $client)) {
    $before = Tree $Unchanged
    $code = & $Run
    Check $Name ($code -eq 1 -and $script:output -match $Because -and (Tree $Unchanged) -eq $before)
}

function Next { $script:clock = $script:clock.AddMinutes(1); $script:clock.ToString('yyyyMMdd-HHmmss') }

function Upload([string]$Folder, [string]$Stamp) {
    $zip = "$work\incoming\$Stamp.zip"
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip }
    [IO.Compression.ZipFile]::CreateFromDirectory($Folder, $zip)
    Get-Sha $zip
}

try {
    New-Item -ItemType Directory -Force -Path $old, "$client\Data" | Out-Null
    Copy-Item -Path "$OldServer\*" -Destination $old -Recurse
    if (-not (Test-Path "$old\Translations\x.ini")) { New-Item -ItemType Directory -Force -Path "$old\Translations" | Out-Null; 'x' | Set-Content "$old\Translations\x.ini" }
    Set-Content "$old\Server.exe" 'stand-in'
    Copy-Item "$old\Database\System.db" "$client\Data\System.db"
    $null = Call 'prepare'

    # Release B: one file changed, one gone, one new.
    Copy-Item $release "$root\b" -Recurse
    Add-Content "$root\b\ServerHost.deps.json" ' '
    Remove-Item "$root\b\DatabaseTools.pdb"
    Set-Content "$root\b\New.txt" 'new'
    New-Manifest "$root\b" 'release-b'

    $s = Next; $hash = Upload $release $s
    Refused 'A damaged upload is refused' { Call 'install' $s ('0' * 64) } 'one piece'
    Refused 'Moving the data needs an installed server' { Call 'cutover' (Next) } 'Install the new server first'
    Check 'The first install works' ((Call 'install' $s $hash) -eq 0)
    $a = Tree $server

    Refused 'A move that breaks half way leaves nothing behind' { Call 'cutover' (Next) '' '' 'copy-4' } 'put back'
    $open = [IO.File]::Open("$old\Server.exe", 'Open', 'Read', 'Read')
    $code = Call 'cutover' (Next)
    Check 'The move waits for the old server to be closed' ($code -eq 1 -and $output -match 'still open')
    $open.Dispose()
    $before = Tree "$old\Database"
    $code = Call 'cutover' (Next)
    Check 'The move copies the data and leaves the old folder alone' ($code -eq 0 -and (Tree "$old\Database") -eq $before -and (Get-Sha "$old\Database\Users.db") -eq (Get-Sha "$server\Database\Users.db"))
    Refused 'The move can not run twice' { Call 'cutover' (Next) } 'already has player data'

    $data = Tree "$server\Database", "$server\Config", "$server\Translations"
    foreach ($step in 'after-backup', 'half-copied', 'after-copy') {
        $s = Next; $hash = Upload "$root\b" $s
        Refused "An update that breaks at '$step' is taken back" { Call 'install' $s $hash '' $step } 'on purpose'
    }

    foreach ($step in 'half-copied', 'after-copy') {
        $s = Next; $hash = Upload "$root\b" $s
        $before = Tree $server, $old, $client
        $code = Call 'install' $s $hash '' "kill-$step"
        $broken = (Tree $server, $old, $client) -ne $before
        $null = Call 'status'
        Check "An update cut off at '$step' is noticed and undone" ($code -ne 0 -and $broken -and $output -match 'cut off' -and (Tree $server, $old, $client) -eq $before)
    }

    $s = Next; $hash = Upload "$root\b" $s
    $lock = [IO.File]::Open("$server\host.lock", 'OpenOrCreate', 'ReadWrite', 'None')
    $code = Call 'install' $s $hash
    Check 'An update waits for the server to be closed' ($code -eq 1 -and $output -match 'still open')
    $lock.Dispose()

    $evil = "$root\sneaky"; New-Item -ItemType Directory -Force -Path "$evil\Database" | Out-Null
    Copy-Item $Good "$evil\Database\Users.db"; New-Manifest $evil 'evil'
    (Get-Content "$evil\manifest.json" -Raw).Replace('Database\\Users.db', 'x/../Database/Users.db') | Set-Content "$evil\manifest.json" -Encoding UTF8
    $s = Next; $hash = Upload $evil $s
    Refused 'and not with a disguised name either' { Call 'install' $s $hash } 'belongs to the installation'

    $s = Next; $hash = Upload "$root\b" $s
    $code = Call 'install' $s $hash
    Check 'An update replaces, adds and removes files' ($code -eq 0 -and (Test-Path "$server\New.txt") -and -not (Test-Path "$server\DatabaseTools.pdb"))
    Check 'An update leaves the data alone' ((Tree "$server\Database", "$server\Config", "$server\Translations") -eq $data)

    $evil = "$root\evil"; New-Item -ItemType Directory -Force -Path "$evil\Database" | Out-Null
    Copy-Item $Good "$evil\Database\Users.db"; New-Manifest $evil 'evil'
    $s = Next; $hash = Upload $evil $s
    Refused 'A release can not overwrite player data' { Call 'install' $s $hash } 'belongs to the installation'

    # A failed attempt in between must not become the thing to go back to.
    $s = Next; $hash = Upload $release $s
    Refused 'A failed update after a good one is taken back' { Call 'install' $s $hash '' 'half-copied' } 'on purpose'
    $code = Call 'rollback' (Next)
    $now = (Tree $server) -split "`n" | Where-Object { $a.Contains($_) }
    Check 'Going back restores the earlier release exactly' ($code -eq 0 -and @($now).Count -eq @($a -split "`n").Count -and -not (Test-Path "$server\New.txt"))
    Check 'Going back leaves the data alone' ((Tree "$server\Database", "$server\Config", "$server\Translations") -eq $data)

    $current = Get-Sha "$server\Database\System.db"
    function Offer([string]$File) { $script:s = Next; Copy-Item $File "$work\incoming\$script:s.db"; $script:h = Get-Sha $File }
    Offer $Good
    Refused 'A database based on an older copy is refused' { Call 'publish' $s $h ('1' * 64) } 'changed after'
    Offer $Harmful
    Refused 'A database that harms players is refused' { Call 'publish' $s $h $current } 'harm the players'
    Check 'and it says who would be harmed' ($output -match 'UserItem|CharacterBeltLink|AutoPotionLink|UserQuest')
    foreach ($step in 'copy-1', 'copy-2', 'after-copies') { Offer $Good; Refused "Publishing that breaks at '$step' is taken back" { Call 'publish' $s $h $current $step } 'put back' }
    foreach ($step in 'copy-2', 'after-copies') {
        Offer $Good
        $before = Tree $server, $old, $client
        $code = Call 'publish' $s $h $current "kill-$step"
        $broken = (Tree $server, $old, $client) -ne $before
        $null = Call 'master'
        Check "Publishing cut off at '$step' is noticed and undone" ($code -ne 0 -and $broken -and $output -match "HASH $current" -and (Tree $server, $old, $client) -eq $before)
    }

    Offer $Good
    $code = Call 'publish' $s $h $current
    Check 'Publishing updates the server and its client' ($code -eq 0 -and (Get-Sha "$server\Database\System.db") -eq $h -and (Get-Sha "$client\Data\System.db") -eq $h)

    Refused 'Going back to the old server that breaks changes nothing' { Call 'back-to-old' (Next) '' '' 'copy-2' } 'put back'
    $players = Get-Sha "$server\Database\Users.db"
    $code = Call 'back-to-old' (Next)
    Check 'Going back to the old server brings the current data' ($code -eq 0 -and (Get-Sha "$old\Database\Users.db") -eq $players -and (Get-Sha "$old\Database\System.db") -eq $h -and -not (Test-Path "$server\Database\Users.db"))
    Refused 'A second move that breaks keeps the settings that were there' { Call 'cutover' (Next) '' '' 'copy-4' } 'put back'
    Check 'and the move can be done again later' ((Call 'cutover' (Next)) -eq 0)
}
finally { Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue }

"$($count - $failed) passed, $failed failed."
exit [int]($failed -gt 0)
