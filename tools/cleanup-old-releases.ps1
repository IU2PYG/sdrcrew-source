#Requires -Version 5.1
<#
.SYNOPSIS
  Cancella da Codeberg (repo pubblico sdrcrew-releases) le release vecchie, tenendo le ultime N.

.DESCRIPTION
  Per ogni release da cancellare toglie anche il tag git omonimo, cosi' il repository resta pulito.
  Prima elenca cosa cancellerebbe e chiede di scrivere SI per procedere.
  Usa il token in $env:CODEBERG_RELEASE_TOKEN (lo stesso di release.ps1).

.EXAMPLE
  .\tools\cleanup-old-releases.ps1            # tiene le 2 piu' recenti
  .\tools\cleanup-old-releases.ps1 -Keep 1    # tiene solo l'ultima
#>
param(
    [int]$Keep = 2,
    [string]$Token = $env:CODEBERG_RELEASE_TOKEN
)

$ErrorActionPreference = 'Stop'
if (-not $Token) { throw "Manca il token Codeberg (`$env:CODEBERG_RELEASE_TOKEN)." }
$h = @{ Authorization = "token $Token" }
$base = 'https://codeberg.org/api/v1/repos/IU2PYG/sdrcrew-releases'

$raw = Invoke-RestMethod -Uri "$base/releases?limit=50" -Headers $h
$list = @(); foreach ($x in $raw) { $list += $x }     # Windows PowerShell 5.1 gives the JSON array as ONE object: unroll it
$all = $list | Sort-Object id -Descending               # ids grow with time
$toKeep = $all | Select-Object -First $Keep
$toDrop = $all | Select-Object -Skip $Keep

Write-Host "`nResteranno:" -ForegroundColor Green
foreach ($r in $toKeep) { '  {0}  ({1:N0} MB)' -f $r.tag_name, (($r.assets | Measure-Object size -Sum).Sum / 1MB) }
if (-not $toDrop) { Write-Host "`nNiente da cancellare." ; return }

Write-Host "`nVerranno CANCELLATE (release + tag):" -ForegroundColor Yellow
foreach ($r in $toDrop) { '  {0}  ({1:N0} MB)' -f $r.tag_name, (($r.assets | Measure-Object size -Sum).Sum / 1MB) }

if ((Read-Host "`nScrivi SI per cancellare") -ne 'SI') { Write-Host 'Annullato, non ho cancellato nulla.'; return }

foreach ($r in $toDrop) {
    try { Invoke-RestMethod -Method Delete -Uri "$base/releases/$($r.id)" -Headers $h | Out-Null; Write-Host "release $($r.tag_name) cancellata" }
    catch { Write-Host "release $($r.tag_name): $($_.Exception.Message)" -ForegroundColor Red }
    try { Invoke-RestMethod -Method Delete -Uri "$base/tags/$($r.tag_name)" -Headers $h | Out-Null; Write-Host "tag $($r.tag_name) cancellato" }
    catch { Write-Host "tag $($r.tag_name): $($_.Exception.Message)" -ForegroundColor Red }
}
Write-Host "`nFatto." -ForegroundColor Green
