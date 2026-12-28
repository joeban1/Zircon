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

# ---- Changes that either happen completely or not at all ----
#
# Everything that gets replaced is kept first, together with what each file was and will be (undo.json). While the change
# is under way a note lies next to the files (update.pending). 'done.txt' in the backup is the moment it counts as finished.
# If a note is still there later, the job was cut off: it is completed if it was done, and undone otherwise.
$script:journal = $null
$missing = 'missing'

function Get-State([string]$Path) { if (Test-Path -LiteralPath $Path) { Get-Sha $Path } else { $missing } }

# Each item has To, and From for a copy or nothing for a removal. With -KeepOpen the caller decides when it is finished.
function Invoke-Change([object[]]$Items, [string]$Backup, [string]$Stamp, [switch]$KeepOpen) {
    if (Test-Path -LiteralPath (Join-Path $Backup 'undo.json')) { throw "The backup $Backup is already in use. Nothing was changed." }
    if (Test-Path -LiteralPath $script:journal) { throw "An earlier job is still unfinished ($script:journal)." }
    New-Item -ItemType Directory -Force -Path $Backup | Out-Null

    $i = 0
    $entries = @(foreach ($item in $Items) {
        $i++
        $before = Get-State $item.To
        if ($before -ne $missing) { Copy-Checked $item.To (Join-Path $Backup "$i.keep") }
        [pscustomobject]@{ To = $item.To; Keep = "$i.keep"; Before = $before; After = $(if ($item.From) { Get-Sha $item.From } else { $missing }) }
    })
    ConvertTo-Json -InputObject $entries | Set-Content -LiteralPath (Join-Path $Backup 'undo.json') -Encoding UTF8
    Stop-IfAsked 'after-backup'

    [IO.File]::WriteAllText("$script:journal.new", ([pscustomobject]@{ Backup = $Backup; Stamp = $Stamp; Started = (Get-Date -Format s) } | ConvertTo-Json))
    [IO.File]::Move("$script:journal.new", $script:journal)

    try {
        $i = 0
        foreach ($item in $Items) {
            $i++
            Stop-IfAsked "copy-$i"
            if ($i -eq [Math]::Ceiling($Items.Count / 2) + 1) { Stop-IfAsked 'half-copied' }
            if ($item.From) { Copy-Checked $item.From $item.To } elseif (Test-Path -LiteralPath $item.To) { Remove-Item -LiteralPath $item.To -Force }
        }
        Stop-IfAsked 'after-copy'
        foreach ($entry in $entries) { if ((Get-State $entry.To) -ne $entry.After) { throw "$($entry.To) is not what it should be." } }
        if (-not $KeepOpen) { Complete-Change $Backup }
    }
    catch {
        $problem = $_.Exception.Message
        Undo-Change $Backup
        throw "Everything was put back. $problem"
    }
}

function Complete-Change([string]$Backup) {
    Set-Content -LiteralPath (Join-Path $Backup 'done.txt') -Value (Get-Date -Format s)
    Stop-IfAsked 'done'
    Remove-Item -LiteralPath $script:journal -Force
}

# Puts back what a change replaced. Refuses if a file is neither the old nor the new one, because then somebody has used it
# since, and that must not be lost. Can be cut off and started again as often as needed.
function Undo-Change([string]$Backup) {
    $entries = Get-Content -LiteralPath (Join-Path $Backup 'undo.json') -Raw | ConvertFrom-Json

    foreach ($entry in $entries) {
        $now = Get-State $entry.To
        if ($now -ne $entry.Before -and $now -ne $entry.After) { throw "$($entry.To) was changed by something else since then, so nothing was put back. The earlier files are in $Backup. Decide by hand which to keep, then remove the update.pending file." }
        if ($entry.Before -ne $missing -and (Get-State (Join-Path $Backup $entry.Keep)) -ne $entry.Before) { throw "The backup $Backup is damaged, so nothing was put back." }
    }

    $done = Join-Path $Backup 'done.txt'
    if (Test-Path -LiteralPath $done) { Remove-Item -LiteralPath $done -Force }

    $i = 0
    foreach ($entry in $entries) {
        $i++
        Stop-IfAsked "undo-$i"
        if ((Get-State $entry.To) -eq $entry.Before) { continue }
        if ($entry.Before -ne $missing) { Copy-Checked (Join-Path $Backup $entry.Keep) $entry.To } else { Remove-Item -LiteralPath $entry.To -Force }
    }

    if (Test-Path -LiteralPath $script:journal) { Remove-Item -LiteralPath $script:journal -Force }
}

function Read-Journal { if (Test-Path -LiteralPath $script:journal) { Get-Content -LiteralPath $script:journal -Raw | ConvertFrom-Json } }

function Repair-Change {
    $note = Read-Journal
    if (-not $note) { return }

    if (Test-Path -LiteralPath (Join-Path $note.Backup 'done.txt')) {
        Remove-Item -LiteralPath $script:journal -Force
        "An earlier job from $($note.Started) was finished. Only its note was left."
    }
    else {
        Undo-Change $note.Backup
        $script:repaired = $note.Action
        "An earlier job was cut off on $($note.Started). Its changes have been undone."
    }
}

# The list of copies that puts a release in place. $Protected is never touched.
function Get-ReleaseItems([string]$Stage, [string]$Target, [string[]]$Protected, [string]$Record) {
    $manifestPath = Join-Path $Stage 'manifest.json'
    $new = Read-Manifest $manifestPath
    if (-not $new -or @($new.Files).Count -eq 0) { throw "There is no release in $Stage." }

    $names = @(foreach ($file in $new.Files) {
        $name = Resolve-Inside $Target $file.Path
        if ($Protected -contains ($name -split '\\')[0]) { throw "The release contains $name, which belongs to the installation. Nothing was changed." }
        $staged = Join-Path $Stage $name
        if (-not (Test-Path -LiteralPath $staged) -or (Get-Sha $staged) -ne $file.Sha) { throw "$name did not arrive in one piece. Nothing was changed." }
        $name
    })

    foreach ($name in $names) { [pscustomobject]@{ From = (Join-Path $Stage $name); To = (Join-Path $Target $name) } }

    $old = Read-Manifest (Join-Path $Target $Record)
    if ($old) {
        foreach ($file in $old.Files) {
            $name = Resolve-Inside $Target $file.Path
            if ($names -notcontains $name -and $Protected -notcontains ($name -split '\\')[0]) { [pscustomobject]@{ From = $null; To = (Join-Path $Target $name) } }
        }
    }

    [pscustomobject]@{ From = $manifestPath; To = (Join-Path $Target $Record) }
}

function Invoke-Tidy([scriptblock]$Body) {
    # The job itself is finished. Failing to clean up must not make it look as if it failed.
    try { & $Body } catch { "Note: tidying up did not work. $($_.Exception.Message)" }
}

function Remove-OldBackups([string]$Folder, [string]$Suffix, [int]$Keep) {
    # Only folders these scripts made themselves, recognised by their name.
    Get-ChildItem -LiteralPath $Folder -Directory | Where-Object { $_.Name -match "^\d{8}-\d{6}(-[0-9a-f]{8})?-$Suffix$" } | Sort-Object Name -Descending | Select-Object -Skip $Keep | ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force }
}
