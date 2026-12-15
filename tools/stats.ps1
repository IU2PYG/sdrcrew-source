# Mostra quanti utenti SDRCrew hanno acconsentito alle statistiche anonime (contatore Cloudflare).
# Il codice di accesso sta in tools\stats.token (non viene mai committato).
$ErrorActionPreference = 'Stop'
$tokenFile = Join-Path $PSScriptRoot 'stats.token'
if (-not (Test-Path $tokenFile)) { Write-Host "Manca tools\stats.token (codice STATS_TOKEN del Worker)." -ForegroundColor Red; Read-Host "Invio per chiudere"; exit 1 }
$token = (Get-Content $tokenFile -Raw).Trim()
try { $d = Invoke-RestMethod "https://sdrcrew-stats.juri-botta.workers.dev/stats?token=$token" }
catch { Write-Host "Non riesco a leggere il contatore: $($_.Exception.Message)" -ForegroundColor Red; Read-Host "Invio per chiudere"; exit 1 }

function Show($title, $obj) {
    Write-Host ""; Write-Host $title -ForegroundColor Cyan
    $obj.PSObject.Properties | Sort-Object Value -Descending | ForEach-Object { "  {0,3}  {1}" -f $_.Value, $_.Name }
}
Write-Host ("SDRCrew - utenti con statistiche attive: {0}" -f $d.users) -ForegroundColor Green
Write-Host ("Attivi negli ultimi 7 giorni: {0}   ultimi 30 giorni: {1}" -f $d.active7, $d.active30)
Show "Paesi" $d.country
Show "Lingua" $d.lang
Show "Versione" $d.version

# solo ricevitori veri (le voci 'non collegato' sono segnaposto)
$real = [pscustomobject]@{}
foreach ($p in $d.device.PSObject.Properties) {
    if ($p.Name -match 'not connected|non collegato') { continue }
    $name = ($p.Name -replace ',?\s*SN:.*$','' -replace '\s+[0-9A-Fa-f]{8,}$','').Trim()
    $cur = $real.PSObject.Properties[$name]
    if ($cur) { $cur.Value += $p.Value } else { $real | Add-Member -NotePropertyName $name -NotePropertyValue $p.Value }
}
Show "Ricevitori collegati (per modello)" $real
Write-Host ""
Read-Host "Invio per chiudere"
