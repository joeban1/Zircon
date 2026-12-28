# Gets a copy of the server's System.db.
param([Parameter(Mandatory)][string]$Output)
. (Join-Path $PSScriptRoot 'Common.ps1')

Invoke-Script {
    'Asking the server. This takes about a minute.'
    $answer = Invoke-Server 'master'
    $path = ($answer | Where-Object { $_ -like 'PATH *' }).Substring(5)
    $hash = ($answer | Where-Object { $_ -like 'HASH *' }).Substring(5)

    Receive-File $path "$Output.part"
    if ((Get-Sha "$Output.part") -ne $hash) { Remove-Item -LiteralPath "$Output.part" -Force; throw 'The database changed while it was being copied. Try again.' }
    Move-Item -LiteralPath "$Output.part" -Destination $Output -Force
    "Got $path."
}
