# Shared by the scripts that run on this PC.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
. (Join-Path $PSScriptRoot 'Files.ps1')

$settingsFile = if ($env:ZIRCON_DEPLOY_SETTINGS) { $env:ZIRCON_DEPLOY_SETTINGS } else { Join-Path $PSScriptRoot 'deploy.settings.json' }
if (-not (Test-Path -LiteralPath $settingsFile)) { "PROBLEM: Copy deploy.settings.example.json to deploy.settings.json and fill it in."; exit 1 }
$settings = Get-Content -LiteralPath $settingsFile -Raw | ConvertFrom-Json
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$repo = Split-Path -Parent $PSScriptRoot

$sshOptions = @('-q', '-i', $settings.SshKey, '-o', 'BatchMode=yes', '-o', 'ConnectTimeout=15')
if ($settings.JumpHost) { $sshOptions += @('-o', "ProxyCommand=ssh -q -i $($settings.SshKey) -o BatchMode=yes -W %h:%p $($settings.JumpHost)") }

function Send-File([string]$From, [string]$To) {
    & scp @sshOptions $From "$($settings.Vm):/$($To -replace '\\', '/')"
    if ($LASTEXITCODE -ne 0) { throw "Copying $(Split-Path -Leaf $From) to the server failed." }
}

function Receive-File([string]$From, [string]$To) {
    & scp @sshOptions "$($settings.Vm):/$($From -replace '\\', '/')" $To
    if ($LASTEXITCODE -ne 0) { throw 'Copying from the server failed.' }
}

function Invoke-Server([string]$Action, [string]$Hash, [string]$Expected) {
    # Paths on the server can't contain spaces, because they go through several shells on the way.
    $command = "powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $($settings.VmWork)\Server.ps1 -Action $Action -Server $($settings.VmServer) -Work $($settings.VmWork) -Stamp $stamp"
    if ($settings.VmOldServer) { $command += " -Old $($settings.VmOldServer)" }
    if ($settings.VmClient) { $command += " -Client $($settings.VmClient)" }
    if ($Hash) { $command += " -Hash $Hash" }
    if ($Expected) { $command += " -Expected $Expected" }
    if ($env:ZIRCON_FAIL_ON_SERVER) { $command += " -Fail $env:ZIRCON_FAIL_ON_SERVER" }

    & ssh @sshOptions $settings.Vm $command
    if ($LASTEXITCODE -ne 0) { throw "The server refused '$Action'. The line above says why." }
}

function Connect-Server {
    foreach ($path in $settings.VmServer, $settings.VmWork, $settings.VmOldServer, $settings.VmClient) { if ($path -match '\s') { throw "Folders on the server can't have spaces in their name: $path" } }

    & ssh @sshOptions $settings.Vm "cmd /c if not exist $($settings.VmWork) mkdir $($settings.VmWork)"
    if ($LASTEXITCODE -ne 0) { throw 'The server can not be reached.' }
    foreach ($name in 'Files.ps1', 'Server.ps1') { Send-File (Join-Path $PSScriptRoot $name) "$($settings.VmWork)\$name" }
    Invoke-Server 'prepare'
}

function Send-Release([string]$Folder) {
    $zip = Join-Path ([IO.Path]::GetTempPath()) "zircon-$stamp.zip"
    try {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::CreateFromDirectory($Folder, $zip)
        Send-File $zip "$($settings.VmWork)\incoming\$stamp.zip"
        Get-Sha $zip
    }
    finally { Remove-Item -LiteralPath $zip -Force -ErrorAction SilentlyContinue }
}

function Invoke-Script([scriptblock]$Body) {
    try { & $Body; exit 0 } catch { "PROBLEM: $($_.Exception.Message)"; exit 1 }
}
