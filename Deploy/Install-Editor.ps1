# Puts the built Data Editor in its own folder on this PC. Its settings and the working copy are kept.
. (Join-Path $PSScriptRoot 'Common.ps1')

Invoke-Script {
    if (-not $settings.Editor) { throw 'Set the Editor folder in deploy.settings.json first.' }
    $release = Join-Path $repo 'artifacts\editor'
    if (-not (Test-Path -LiteralPath (Join-Path $release 'manifest.json'))) { throw 'Run Build.ps1 first.' }
    if (-not (Test-Free (Join-Path $settings.Editor 'DataEditor.exe'))) { throw 'The Data Editor is open. Close it first.' }

    $script:journal = Join-Path $settings.Editor 'update.pending'
    New-Item -ItemType Directory -Force -Path $settings.Editor | Out-Null
    Repair-Change
    Invoke-Change @(Get-ReleaseItems $release $settings.Editor @('DataEditor.json', 'EditorErrors.txt', 'update.pending', 'editor-installed.json') 'editor-installed.json') (Join-Path $repo "artifacts\editor-backups\$stamp-editor") $stamp
    Invoke-Tidy { Remove-OldBackups (Join-Path $repo 'artifacts\editor-backups') 'editor' 3 }

    $file = Join-Path $settings.Editor 'DataEditor.json'
    if (-not (Test-Path -LiteralPath $file)) {
        [pscustomobject]@{ WorkFolder = $settings.EditorWork; ClientFolder = $settings.Client; Maximized = $true } | ConvertTo-Json | Set-Content -LiteralPath $file -Encoding UTF8
    }
    "The Data Editor is in $($settings.Editor)."
}
