# Archives the technical logs (and IQ snippets) that the program sends to the Cloudflare worker, so they outlive the
# 30 days the server keeps them. Run it by hand or once a day (-Install creates the Windows scheduled task).
#
#   .\archive-diag.ps1                       # download everything new into the Mega folder
#   .\archive-diag.ps1 -OutDir D:\logs       # another folder
#   .\archive-diag.ps1 -Install              # run every day at 09:00
#
# The folder is meant to be one synced by the MEGA desktop app (default: the first of Documents\MEGA, ~\MEGA, ~\MEGAsync that exists,
# inside a SDRCrew-diag subfolder), so the files go to the cloud by themselves. The read token is never written anywhere by this script:
# put it in the user environment variable SDRCREW_DIAG_TOKEN, or in a file given with -TokenFile.
# Files already downloaded are skipped, so it is safe to run as often as you like.
param(
    [string]$OutDir = "",
    [string]$TokenFile = "",
    [string]$Server = "https://sdrcrew-stats.juri-botta.workers.dev",
    [switch]$Install
)
$ErrorActionPreference = "Stop"

if ($Install) {
    $action = New-ScheduledTaskAction -Execute "powershell.exe" -Argument ("-NoProfile -ExecutionPolicy Bypass -File `"" + $PSCommandPath + "`"" + $(if ($OutDir) { " -OutDir `"$OutDir`"" } else { "" }) + $(if ($TokenFile) { " -TokenFile `"$TokenFile`"" } else { "" }))
    $trigger = New-ScheduledTaskTrigger -Daily -At 9am
    Register-ScheduledTask -TaskName "SDRCrew archivio log" -Action $action -Trigger $trigger -Force | Out-Null
    Write-Host "Attivita' pianificata creata: ogni giorno alle 09:00."
    return
}

$token = $env:SDRCREW_DIAG_TOKEN
if ($TokenFile) { $token = (Get-Content -Raw -Path $TokenFile).Trim() }
if (-not $token) {
    # a User-scope variable set after this process started is not in $env: read it from the registry
    $token = [Environment]::GetEnvironmentVariable("SDRCREW_DIAG_TOKEN", "User")
}
if (-not $token) { throw "Manca il token: imposta la variabile utente SDRCREW_DIAG_TOKEN oppure usa -TokenFile." }

if (-not $OutDir) {
    $home1 = [Environment]::GetFolderPath("UserProfile"); $docs = [Environment]::GetFolderPath("MyDocuments")
    $mega = @("$docs\MEGA", "$home1\MEGA", "$home1\MEGAsync") | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $mega) { $mega = $docs; Write-Warning "Nessuna cartella MEGA trovata: uso $docs (sposta o sincronizza la cartella SDRCrew-diag con Mega)." }
    $OutDir = Join-Path $mega "SDRCrew-diag"
}
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$list = Invoke-RestMethod -Uri "$Server/diag?token=$([uri]::EscapeDataString($token))" -TimeoutSec 60
$new = 0; $skipped = 0
foreach ($item in $list) {
    $ext = if ($item.kind -eq "log") { ".txt" } else { ".bin" }
    $name = ($item.key -replace "[:\\/]", "_") + $ext
    $path = Join-Path $OutDir $name
    if (Test-Path $path) { $skipped++; continue }
    $url = "$Server/diag/$([uri]::EscapeDataString($item.key))?token=$([uri]::EscapeDataString($token))"
    Invoke-WebRequest -Uri $url -OutFile $path -TimeoutSec 120 | Out-Null
    $new++
}
Write-Host "Archivio log: $new nuovi, $skipped gia' presenti, cartella $OutDir"
