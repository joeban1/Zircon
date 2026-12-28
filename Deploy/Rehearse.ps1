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
    ($Folders | ForEach-Object { if (Test-Path -LiteralPath $_) { Get-ChildItem -LiteralPath $_ -Recurse -File | Where-Object Name -NotIn 'host.lock', 'update.pending' | ForEach-Object { "$($_.FullName) $(Get-Sha $_.FullName)" } } } | Sort-Object) -join "`n"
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

# The scripts for this PC, talking to a stand-in for ssh and scp that runs the server's half right here. $Lose cuts the
# connection for one action: 'publish:after' does the work but loses the answer, 'result:before' never gets there.
$pc = "$root\pc"; $bot = "$root\bot"; $desk = "$root\desk"
function Pc([string]$Script, [string[]]$Arguments, [string]$Lose) {
    $env:ZIRCON_DEPLOY_SETTINGS = "$root\settings.json"; $env:ZIRCON_LOSE = $Lose
    $script:output = (& powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot $Script) @Arguments) -join "`n"
    $env:ZIRCON_DEPLOY_SETTINGS = $null; $env:ZIRCON_LOSE = $null
    $LASTEXITCODE
}

function Copies { @("$server\Database\System.db", "$client\Data\System.db", "$pc\Data\System.db", "$bot\Data\System.db" | ForEach-Object { Get-Sha $_ } | Select-Object -Unique) }

function Next { $script:clock = $script:clock.AddMinutes(1); $script:clock.ToString('yyyyMMdd-HHmmss') }

function Upload([string]$Folder, [string]$Stamp) {
    $zip = "$work\incoming\$Stamp.zip"
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip }
    [IO.Compression.ZipFile]::CreateFromDirectory($Folder, $zip)
    Get-Sha $zip
}

try {
    New-Item -ItemType Directory -Force -Path $old, "$client\Data", "$pc\Data", "$bot\Data", "$desk\Database" | Out-Null
    Set-Content "$root\ssh.ps1" -Encoding UTF8 -Value @'
$command = $args[-1]; $lose = $env:ZIRCON_LOSE -split ';'
$action = if ($command -match '-Action (\S+)') { $matches[1] }
if ($lose -contains "${action}:before") { exit 255 }
if ($lose -contains "${action}:after") { $null = cmd /c $command; exit 255 }
cmd /c $command
exit $LASTEXITCODE
'@
    Set-Content "$root\scp.ps1" -Encoding UTF8 -Value @'
$from, $to = $args[-2], $args[-1]
if ($to -match '^vm:/(.*)$') { Copy-Item -LiteralPath $from -Destination ($matches[1] -replace '/', '\') -Recurse -Force }
elseif ($from -match '^vm:/(.*)$') { Copy-Item -LiteralPath ($matches[1] -replace '/', '\') -Destination $to -Force }
exit 0
'@
    [pscustomobject]@{ SshKey = 'none'; JumpHost = ''; Vm = 'vm'; VmServer = $server; VmWork = $work; VmOldServer = $old; VmClient = $client; Client = $pc; MirBot = $bot; Ssh = "$root\ssh.ps1"; Scp = "$root\scp.ps1" } | ConvertTo-Json | Set-Content "$root\settings.json" -Encoding UTF8
    Copy-Item -Path "$OldServer\*" -Destination $old -Recurse
    if (-not (Test-Path "$old\Translations\x.ini")) { New-Item -ItemType Directory -Force -Path "$old\Translations" | Out-Null; 'x' | Set-Content "$old\Translations\x.ini" }
    Set-Content "$old\Server.exe" 'stand-in'
    foreach ($folder in $client, $pc, $bot) { Copy-Item "$old\Database\System.db" "$folder\Data\System.db" }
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
        $null = Call 'status' '' '' '' 'kill-undo-3'
        $null = Call 'status'
        Check "An update cut off at '$step', and again while undoing it, is put right" ($code -ne 0 -and $broken -and $output -match 'cut off' -and (Tree $server, $old, $client) -eq $before)
    }

    $s = Next; $hash = Upload "$root\b" $s
    $code = Call 'install' $s $hash '' 'kill-done'
    $null = Call 'status'
    Check 'An update cut off after its last step stays in place' ($output -match 'was finished' -and (Test-Path "$server\New.txt"))
    $code = Call 'rollback' (Next)
    Check 'and can be gone back from' ($code -eq 0 -and -not (Test-Path "$server\New.txt"))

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

    # A version that can't run the data is found out before it is installed. Its checking program always says no.
    Copy-Item "$root\b" "$root\bad" -Recurse; Copy-Item "$env:SystemRoot\System32\where.exe" "$root\bad\DatabaseTool.exe" -Force; New-Manifest "$root\bad" 'bad'
    $s = Next; $hash = Upload "$root\bad" $s
    Refused 'A version that can not run the player data is not installed' { Call 'install' $s $hash } 'would lose player data'

    # Cut off while going back, and asked again: one step back, not two.
    $s = Next; $hash = Upload $release $s
    $code = Call 'install' $s $hash
    $code = Call 'rollback' (Next) '' '' 'kill-undo-2'
    $code = Call 'rollback' (Next)
    Check 'Going back twice because the first was cut off is still one step' ($code -eq 0 -and (Read-Manifest "$server\installed.json").Commit -eq 'release-b')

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
    foreach ($step in 'copy-1', 'copy-2', 'after-copy') { Offer $Good; Refused "Publishing that breaks at '$step' is taken back" { Call 'publish' $s $h $current $step } 'put back' }
    foreach ($step in 'copy-2', 'after-copy') {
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

    # Both machines together, with the connection lost at the worst moments.
    $null = Pc 'Pull-SystemDb.ps1' @('-Output', "$desk\pulled.db")
    $current = Get-Sha "$server\Database\System.db"
    Check 'Getting the latest fetches the right file' ((Get-Sha "$desk\pulled.db") -eq $current)
    foreach ($folder in $pc, $bot) { Copy-Item "$desk\pulled.db" "$folder\Data\System.db" }

    Copy-Item $Harmful "$desk\Database\System.db"
    $code = Pc 'Publish-SystemDb.ps1' @('-File', "$desk\Database\System.db", '-ExpectedHash', $current)
    Check 'A refused database is taken back here too' ($code -eq 1 -and @(Copies).Count -eq 1 -and (Copies) -eq $current)

    Copy-Item $OldServer\Database\System.db "$desk\Database\System.db"
    $new = Get-Sha "$desk\Database\System.db"
    $publish = @('-File', "$desk\Database\System.db", '-ExpectedHash', $current)

    $code = Pc 'Publish-SystemDb.ps1' $publish 'publish:before'
    Check 'If the server never got the order, nothing changes anywhere' ($code -eq 1 -and @(Copies).Count -eq 1 -and (Copies) -eq $current)

    $code = Pc 'Publish-SystemDb.ps1' $publish 'publish:after;result:before'
    Check 'If the server did it and then can not be reached, that is said' ($code -eq 1 -and $output -match 'before playing')
    $code = Pc 'Pull-SystemDb.ps1' @('-Output', "$desk\pulled.db")
    Check 'and the next contact makes all four the same' ($code -eq 0 -and @(Copies).Count -eq 1 -and (Copies) -eq $new)

    Copy-Item $Good "$desk\Database\System.db"
    $code = Pc 'Publish-SystemDb.ps1' @('-File', "$desk\Database\System.db", '-ExpectedHash', $new) 'publish:after'
    Check 'If only the answer got lost, it counts as done' ($code -eq 0 -and @(Copies).Count -eq 1 -and (Copies) -eq (Get-Sha $Good))

    # An order the PC has given up on arrives after all.
    Offer "$OldServer\Database\System.db"
    $null = & powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'Server.ps1') -Action result -Server $server -Work $work -Old $old -Client $client -Stamp (Next) -Ask $s
    Refused 'A job that was called off can not run late' { Call 'publish' $s $h (Get-Sha $Good) } 'called off'
    $h = Get-Sha "$server\Database\System.db"

    # The old server was used again before anyone cleaned up.
    $before = Tree $server
    $code = Call 'back-to-old' (Next) '' '' 'kill-copy-2'
    Add-Content "$old\Database\System.db" 'played on'
    Refused 'Newer data in the old folder is never overwritten by a repair' { Call 'status' } 'changed by something else' @($old, $server)
    $backup = (Get-ChildItem "$work\backups" -Directory -Filter '*-old' | Sort-Object Name | Select-Object -Last 1).FullName
    Copy-Item "$server\Database\System.db" "$old\Database\System.db"
    $null = Call 'status'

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
