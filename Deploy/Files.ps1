# Used on this PC and on the server. Every change here can be taken back, and is, if any step fails.

function Get-Sha([string]$Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

function Resolve-Inside([string]$Root, [string]$Name) {
    # Windows takes both kinds of slash and dots in between, so a name is only judged after it has been worked out.
    $base = [IO.Path]::GetFullPath($Root).TrimEnd('\') + '\'
    $full = [IO.Path]::GetFullPath((Join-Path $base ($Name -replace '/', '\')))
    if (-not $full.StartsWith($base, 'OrdinalIgnoreCase') -or $full.Length -le $base.Length) { throw "The name $Name points outside $Root." }
    $full.Substring($base.Length)
}

function Test-Free([string]$Path) {
    # A program that is running keeps its own file locked, also in another user's session.
    if (-not (Test-Path -LiteralPath $Path)) { return $true }
    try { [IO.File]::Open($Path, 'Open', 'ReadWrite', 'None').Dispose(); return $true } catch { return $false }
}

function Stop-IfAsked([string]$Step) {
    # Lets a rehearsal break things on purpose.
    if ($env:ZIRCON_FAIL_AT -eq $Step -or $script:Fail -eq $Step) { throw "Stopped on purpose at '$Step'." }
    # Like a lost connection: Windows ends the script on the spot and nothing below gets to run.
    if ($script:Fail -eq "kill-$Step") { Stop-Process -Id $PID -Force; Start-Sleep 10 }
}

# A note next to the files that are being changed. If it is still there later, the job was cut off and has to be undone.
$script:journal = $null

function Start-Change([string]$Kind, [string]$Backup) {
    if (-not $script:journal) { throw 'There is no place to note the change.' }
    $text = [pscustomobject]@{ Kind = $Kind; Backup = $Backup; Started = (Get-Date -Format s) } | ConvertTo-Json
    [IO.File]::WriteAllText("$script:journal.new", $text)
    if (Test-Path -LiteralPath $script:journal) { Remove-Item -LiteralPath $script:journal -Force }
    [IO.File]::Move("$script:journal.new", $script:journal)
}

function Complete-Change { Remove-Item -LiteralPath $script:journal -Force }

function Repair-Change([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return }
    $change = Read-Manifest $Path
    switch ($change.Kind) {
        'files' { Restore-Files $change.Backup }
        'copies' { Undo-Everywhere $change.Backup }
        default { throw "The note $Path can't be read. Look at the newest folder in the backups by hand." }
    }
    Remove-Item -LiteralPath $Path -Force
    "An earlier job was cut off on $($change.Started). Its changes have been undone."
}

function Copy-Checked([string]$From, [string]$To) {
    # Written next to the target first, so the target is always either the old file or the new one.
    $folder = Split-Path -Parent $To
    if (-not (Test-Path -LiteralPath $folder)) { New-Item -ItemType Directory -Force -Path $folder | Out-Null }

    $new = "$To.new"
    Copy-Item -LiteralPath $From -Destination $new -Force
    $wanted = Get-Sha $From
    if ((Get-Sha $new) -ne $wanted) { Remove-Item -LiteralPath $new -Force; throw "The copy of $To is damaged." }

    if (Test-Path -LiteralPath $To) { [IO.File]::Replace($new, $To, [NullString]::Value) } else { [IO.File]::Move($new, $To) }
    if ((Get-Sha $To) -ne $wanted) { throw "$To is not what was copied." }
}

function New-Manifest([string]$Folder, [string]$Commit) {
    $root = (Resolve-Path -LiteralPath $Folder).Path.TrimEnd('\') + '\'
    $files = Get-ChildItem -LiteralPath $Folder -Recurse -File | Where-Object { $_.Name -ne 'manifest.json' } | ForEach-Object {
        [pscustomobject]@{ Path = $_.FullName.Substring($root.Length); Sha = (Get-Sha $_.FullName) }
    }
    [pscustomobject]@{ Commit = $Commit; Made = (Get-Date -Format s); Files = @($files) } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $Folder 'manifest.json') -Encoding UTF8
}

function Read-Manifest([string]$Path) {
    if (Test-Path -LiteralPath $Path) { Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json }
}

# Puts a release in place: checks it, keeps what it replaces, copies, checks again. $Protected is never touched.
function Install-Files([string]$Stage, [string]$Target, [string]$Backup, [string[]]$Protected, [string]$Record) {
    $new = Read-Manifest (Join-Path $Stage 'manifest.json')
    if (-not $new -or @($new.Files).Count -eq 0) { throw "There is no release in $Stage." }

    foreach ($file in $new.Files) {
        $file.Path = Resolve-Inside $Target $file.Path
        $top = ($file.Path -split '\\')[0]
        if ($Protected -contains $top) { throw "The release contains $($file.Path), which belongs to the installation. Nothing was changed." }
        $staged = Join-Path $Stage $file.Path
        if (-not (Test-Path -LiteralPath $staged) -or (Get-Sha $staged) -ne $file.Sha) { throw "$($file.Path) did not arrive in one piece. Nothing was changed." }
    }

    if (-not (Test-Path -LiteralPath $Target)) { New-Item -ItemType Directory -Force -Path $Target | Out-Null }

    $recordPath = Join-Path $Target $Record
    $old = Read-Manifest $recordPath
    $names = @($new.Files | ForEach-Object Path)
    $obsolete = @()
    if ($old) { $obsolete = @($old.Files | ForEach-Object { Resolve-Inside $Target $_.Path } | Where-Object { $names -notcontains $_ -and $Protected -notcontains ($_ -split '\\')[0] }) }

    # Keep everything that is about to be replaced or removed.
    New-Item -ItemType Directory -Force -Path (Join-Path $Backup 'files') | Out-Null
    $kept = @(); $added = @()
    foreach ($name in $names + $obsolete) {
        $current = Join-Path $Target $name
        if (Test-Path -LiteralPath $current) { Copy-Checked $current (Join-Path (Join-Path $Backup 'files') $name); $kept += $name } else { $added += $name }
    }
    if ($old) { Copy-Checked $recordPath (Join-Path $Backup $Record) }
    [pscustomobject]@{ Target = $Target; Record = $Record; Kept = $kept; Added = $added; Commit = $new.Commit } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $Backup 'undo.json') -Encoding UTF8
    Stop-IfAsked 'after-backup'
    Start-Change 'files' $Backup

    try {
        $done = 0
        foreach ($name in $names) {
            Copy-Checked (Join-Path $Stage $name) (Join-Path $Target $name)
            if (++$done -eq [Math]::Ceiling($names.Count / 2)) { Stop-IfAsked 'half-copied' }
        }
        foreach ($name in $obsolete) { $path = Join-Path $Target $name; if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force } }
        foreach ($file in $new.Files) { if ((Get-Sha (Join-Path $Target $file.Path)) -ne $file.Sha) { throw "$($file.Path) is wrong after copying." } }
        Stop-IfAsked 'after-copy'
        Copy-Checked (Join-Path $Stage 'manifest.json') $recordPath
        Complete-Change
        # Only a release that went in properly can be gone back from.
        Set-Content -LiteralPath (Join-Path $Backup 'installed.txt') -Value $new.Commit
    }
    catch {
        $problem = $_
        Restore-Files $Backup
        Complete-Change
        throw "The release was taken back and the previous files are in place. $problem"
    }

    "Installed $($names.Count) files from $($new.Commit)$(if ($obsolete.Count) { ", removed $($obsolete.Count) old ones" })."
}

function Restore-Files([string]$Backup) {
    $undo = Read-Manifest (Join-Path $Backup 'undo.json')
    if (-not $undo) { throw "$Backup is not a complete backup." }

    # Everything has to be there before anything is changed.
    foreach ($name in @($undo.Kept)) { if ($name) { $null = Resolve-Inside $undo.Target $name; if (-not (Test-Path -LiteralPath (Join-Path (Join-Path $Backup 'files') $name))) { throw "The backup $Backup is missing $name. Nothing was changed." } } }
    foreach ($name in @($undo.Added)) { if ($name) { $null = Resolve-Inside $undo.Target $name } }

    foreach ($name in @($undo.Kept)) { if ($name) { Copy-Checked (Join-Path (Join-Path $Backup 'files') $name) (Join-Path $undo.Target $name) } }
    foreach ($name in @($undo.Added)) { if ($name) { $path = Join-Path $undo.Target $name; if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force } } }

    $record = Join-Path $Backup $undo.Record
    $target = Join-Path $undo.Target $undo.Record
    if (Test-Path -LiteralPath $record) { Copy-Checked $record $target } elseif (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Force }
}

# Puts one file in several places, or in none of them. With $Sources, every target gets its own file.
function Set-Everywhere([string]$File, [string[]]$Targets, [string]$Backup, [string[]]$Sources) {
    New-Item -ItemType Directory -Force -Path $Backup | Out-Null
    $i = 0
    $undo = foreach ($target in $Targets) {
        $i++
        $had = Test-Path -LiteralPath $target
        if ($had) { Copy-Checked $target (Join-Path $Backup "$i.db") }
        [pscustomobject]@{ Target = $target; Copy = "$i.db"; Had = $had }
    }
    ConvertTo-Json -InputObject @($undo) | Set-Content -LiteralPath (Join-Path $Backup 'undo-copies.json') -Encoding UTF8
    Start-Change 'copies' $Backup

    try {
        $i = 0
        foreach ($target in $Targets) { $i++; Stop-IfAsked "copy-$i"; Copy-Checked $(if ($Sources) { $Sources[$i - 1] } else { $File }) $target }
        Stop-IfAsked 'after-copies'
        Complete-Change
    }
    catch {
        $problem = $_
        Undo-Everywhere $Backup
        Complete-Change
        throw "Every copy was put back. $problem"
    }
}

function Undo-Everywhere([string]$Backup) {
    # In two steps: Windows PowerShell hands over a whole JSON list as one object when it is read inside the loop.
    $entries = Get-Content -LiteralPath (Join-Path $Backup 'undo-copies.json') -Raw | ConvertFrom-Json
    foreach ($entry in $entries) {
        if ($entry.Had) { Copy-Checked (Join-Path $Backup $entry.Copy) $entry.Target }
        elseif (Test-Path -LiteralPath $entry.Target) { Remove-Item -LiteralPath $entry.Target -Force }
    }
}

function Invoke-Tidy([scriptblock]$Body) {
    # The job itself is finished. Failing to clean up must not make it look as if it failed.
    try { & $Body } catch { "Note: tidying up did not work. $($_.Exception.Message)" }
}

function Remove-OldBackups([string]$Folder, [string]$Suffix, [int]$Keep) {
    # Only folders these scripts made themselves, recognised by their name.
    Get-ChildItem -LiteralPath $Folder -Directory | Where-Object { $_.Name -match "^\d{8}-\d{6}-$Suffix$" } | Sort-Object Name -Descending | Select-Object -Skip $Keep | ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force }
}
