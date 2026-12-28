# Builds everything from a commit into artifacts\ and runs the checks. No Visual Studio needed.
param([switch]$SkipChecks, [switch]$AllowChanges)
. (Join-Path $PSScriptRoot 'Common.ps1')

Invoke-Script {
    Push-Location $repo
    try {
        $changes = & git status --porcelain
        if ($changes -and -not $AllowChanges) { throw "There are changes that aren't committed. A release has to match a commit.`n$($changes -join "`n")" }
        $commit = (& git rev-parse --short HEAD) + $(if ($changes) { '+changes' })

        $artifacts = Join-Path $repo 'artifacts'
        foreach ($name in 'server', 'editor', 'client', 'checks', 'hostchecks') {
            $folder = Join-Path $artifacts $name
            if (Test-Path -LiteralPath $folder) { Remove-Item -LiteralPath $folder -Recurse -Force }
        }

        function Publish([string]$Project, [string]$Folder, [string[]]$More) {
            "Building $Project..."
            $output = & dotnet publish $Project -c Release -o (Join-Path $artifacts $Folder) -v quiet -nologo @More 2>&1
            if ($LASTEXITCODE -ne 0) { throw "Building $Project failed.`n$(($output | Select-String 'error' | Select-Object -First 10) -join "`n")" }
        }

        # One after the other, because they share project output folders.
        Publish 'ServerHost\ServerHost.csproj' 'server'
        Publish 'DatabaseTool\DatabaseTool.csproj' 'server'
        Publish 'DataEditor\DataEditor.csproj' 'editor'
        # The client's project file names a fixed folder on C: for its output, so it gets its own here.
        Publish 'Client\Client.csproj' 'client' "-p:OutputPath=$artifacts\obj\client\"

        if (Get-ChildItem -LiteralPath $artifacts -Recurse -Filter 'DevExpress*') { throw 'DevExpress got into the build.' }

        if (-not $SkipChecks) {
            Publish 'Tools\DataEditorChecks\DataEditorChecks.csproj' 'checks'
            Publish 'Tools\ServerHostChecks\ServerHostChecks.csproj' 'hostchecks'

            'Running the checks...'
            $database = Join-Path $settings.Client 'Data\System.db'
            $runs = @(
                @{ Exe = 'checks\DataEditorChecks.exe'; Arguments = "`"$database`"" },
                @{ Exe = 'hostchecks\ServerHostChecks.exe'; Arguments = "`"$database`" `"$(Join-Path $settings.Client 'Map')`" `"$(Join-Path $artifacts 'server')`"" }
            ) | ForEach-Object {
                $exe = Join-Path $artifacts $_.Exe
                $process = Start-Process -FilePath $exe -ArgumentList $_.Arguments -NoNewWindow -PassThru -RedirectStandardOutput "$exe.log"
                $null = $process.Handle   # Without this Windows PowerShell forgets the exit code.
                @{ Log = "$exe.log"; Process = $process }
            }
            foreach ($run in $runs) { $run.Process.WaitForExit() }
            foreach ($run in $runs) { Get-Content -LiteralPath $run.Log | Where-Object { $_ -notmatch '^PASS' } }
            if ($runs | Where-Object { $_.Process.ExitCode -ne 0 }) { throw 'A check failed.' }
        }

        foreach ($name in 'server', 'client', 'editor') { New-Manifest (Join-Path $artifacts $name) $commit }
        "Built $commit."
    }
    finally { Pop-Location }
}
