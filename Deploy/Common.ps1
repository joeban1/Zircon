# Shared by the scripts that run on this PC.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
. (Join-Path $PSScriptRoot 'Files.ps1')

$settingsFile = if ($env:ZIRCON_DEPLOY_SETTINGS) { $env:ZIRCON_DEPLOY_SETTINGS } else { Join-Path $PSScriptRoot 'deploy.settings.json' }
if (-not (Test-Path -LiteralPath $settingsFile)) { "PROBLEM: Copy deploy.settings.example.json to deploy.settings.json and fill it in."; exit 1 }
$settings = Get-Content -LiteralPath $settingsFile -Raw | ConvertFrom-Json
# The time to sort by, and a part that no other job can have.
$stamp = "$(Get-Date -Format 'yyyyMMdd-HHmmss')-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
$repo = Split-Path -Parent $PSScriptRoot
$ssh = if ($settings.Ssh) { $settings.Ssh } else { 'ssh' }
$scp = if ($settings.Scp) { $settings.Scp } else { 'scp' }

$sshOptions = @('-q', '-i', $settings.SshKey, '-o', 'BatchMode=yes', '-o', 'ConnectTimeout=15')
if ($settings.JumpHost) { $sshOptions += @('-o', "ProxyCommand=ssh -q -i $($settings.SshKey) -o BatchMode=yes -W %h:%p $($settings.JumpHost)") }

function Receive-File([string]$From, [string]$To) {
    & $scp @sshOptions "$($settings.Vm):/$($From -replace '\\', '/')" $To
    if ($LASTEXITCODE -ne 0) { throw 'Copying from the server failed.' }
}

# Sends the server script, with an upload if there is one, and runs it. Logging in to a busy server can take 15 seconds,
# so everything goes in one copy and one command.
function Invoke-Server([string]$Action, [string]$Upload, [string]$Expected, [string]$Ask, [switch]$StopFirst) {
    $script:answer = @()
    foreach ($path in $settings.VmServer, $settings.VmWork, $settings.VmOldServer, $settings.VmClient) { if ($path -match '\s') { throw "Folders on the server can't have spaces in their name, because they go through several shells on the way: $path" } }

    $bundle = Join-Path ([IO.Path]::GetTempPath()) "zircon-$stamp-$PID"
    $folder = Join-Path $bundle (Split-Path -Leaf $settings.VmWork)
    $hash = ''

    try {
        New-Item -ItemType Directory -Force -Path (Join-Path $folder 'incoming') | Out-Null
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Files.ps1'), (Join-Path $PSScriptRoot 'Server.ps1') -Destination $folder
        if ($Upload) {
            $name = Join-Path (Join-Path $folder 'incoming') "$stamp$([IO.Path]::GetExtension($Upload))"
            Copy-Item -LiteralPath $Upload -Destination $name
            $hash = Get-Sha $name
        }

        & $scp @sshOptions -r $folder "$($settings.Vm):/$((Split-Path -Parent $settings.VmWork).TrimEnd('\') -replace '\\', '/')/"
        if ($LASTEXITCODE -ne 0) { throw 'The server can not be reached, or it refused the files.' }
    }
    finally { Remove-Item -LiteralPath $bundle -Recurse -Force -ErrorAction SilentlyContinue }

    $command = "powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $($settings.VmWork)\Server.ps1 -Action $Action -Server $($settings.VmServer) -Work $($settings.VmWork) -Stamp $stamp"
    if ($settings.VmOldServer) { $command += " -Old $($settings.VmOldServer)" }
    if ($settings.VmClient) { $command += " -Client $($settings.VmClient)" }
    if ($hash) { $command += " -Hash $hash" }
    if ($Expected) { $command += " -Expected $Expected" }
    if ($Ask) { $command += " -Ask $Ask" }
    if ($StopFirst) { $command += ' -StopFirst' }
    if ($env:ZIRCON_FAIL_ON_SERVER) { $command += " -Fail $env:ZIRCON_FAIL_ON_SERVER" }

    & $ssh -n @sshOptions $settings.Vm $command | ForEach-Object { $script:answer += $_; $_ }
    if ($LASTEXITCODE -ne 0) { throw "The server refused '$Action', or the connection was lost. The lines above say why. Status.ps1 shows how things stand." }
}

# After a job on both machines was cut short, this makes them agree. The server knows whether its half was finished, and if
# not it promises never to do it any more.
function Resolve-Journal([string]$Path) {
    $script:journal = $Path
    $note = Read-Journal
    if (-not $note) { return }

    if (-not (Test-Path -LiteralPath (Join-Path $note.Backup 'done.txt'))) {
        "Asking the server how the job from $($note.Started) ended..."
        $null = Invoke-Server 'result' -Ask $note.Stamp
        if ($script:answer -contains 'RESULT done') { Complete-Change $note.Backup; 'It was finished on the server, so it stays in place here too.'; return }
        if ($script:answer -notcontains 'RESULT cancelled') { throw 'The server gave no clear answer. Try again later. Nothing was changed.' }
    }
    Repair-Change
}

# Changes files here and on the server, or in neither place.
function Invoke-Both([object[]]$Items, [string]$Backup, [string]$Action, [string]$Upload, [string]$Expected) {
    Invoke-Change $Items $Backup $stamp -KeepOpen

    try {
        Invoke-Server $Action $Upload $Expected
        Complete-Change $Backup
    }
    catch {
        $problem = $_.Exception.Message

        # If the server said no, it changed nothing. Silence can mean anything.
        if ($script:answer -match '^PROBLEM:') { Undo-Change $Backup; throw "$problem The files on this PC were put back." }

        try { Resolve-Journal $script:journal }
        catch { throw "The connection was lost and the server can't be asked how it ended. Run this again when it can be reached, before playing. It will sort it out first. ($($_.Exception.Message))" }
        if (-not (Test-Path -LiteralPath (Join-Path $Backup 'done.txt'))) { throw "$problem The files on this PC were put back." }
    }
}

function New-Zip([string]$Folder) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = Join-Path ([IO.Path]::GetTempPath()) "zircon-release-$stamp-$PID.zip"
    [IO.Compression.ZipFile]::CreateFromDirectory($Folder, $zip)
    $zip
}

function Invoke-Script([scriptblock]$Body) {
    try { & $Body; exit 0 } catch { "PROBLEM: $($_.Exception.Message)"; exit 1 }
}
