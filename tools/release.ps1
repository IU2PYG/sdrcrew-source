#Requires -Version 5.1
<#
.SYNOPSIS
  Builds, packages and publishes one SDRCrew Desktop release to the public sdrcrew-releases repo on
  Codeberg, from which the app's own "controlla aggiornamenti" then finds it (see README
  "Aggiornamento automatico" and Infrastructure/UpdateService.cs).

.DESCRIPTION
  1. Bumps <Version> in SDRCrew.Desktop.csproj to -Version (skip with -NoBumpVersion to release the
     version already in the csproj, e.g. to retry a failed upload).
  2. dotnet publish, framework-dependent win-x64 (the installer fetches the .NET 8 Desktop Runtime
     itself if the user doesn't have it - see the vpk --framework line below).
  3. vpk pack -> Setup.exe + delta/full packages in tools\Releases\.
  4. vpk upload gitea -> creates the release on sdrcrew-releases with those files attached.
     Needs a Codeberg access token (Settings -> Applications -> Generate New Token, scope
     "write:repository"): pass -Token, or set $env:CODEBERG_RELEASE_TOKEN once in your profile.
     Never commit that token - tools\*.token is already gitignored if you'd rather keep it in a file.

.EXAMPLE
  .\tools\release.ps1 -Version 1.0.1 -Token glpat-xxxxxxxxxxxx
.EXAMPLE
  $env:CODEBERG_RELEASE_TOKEN = 'glpat-xxxxxxxxxxxx'   # once per shell session
  .\tools\release.ps1 -Version 1.0.1
#>
param(
    [Parameter(Mandatory = $true)] [string]$Version,
    [string]$Token = $env:CODEBERG_RELEASE_TOKEN,
    [string]$ReleaseNotes,   # path of a bilingual .md file: English first, then "---" and "**Italiano**" (notes are shown in the update dialog)
    [switch]$NoBumpVersion,
    [switch]$PackOnly,   # build the packages in tools\Releases and stop: nothing is uploaded or deleted
    [switch]$DraftOnly,  # pack + upload as a draft release, without -publish: review on Codeberg, publish by hand
    [switch]$KeepOld     # do not delete the older releases from Codeberg before uploading (by default only the latest one is kept: the space there is limited)
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$desktopCsproj = Join-Path $root 'src\SDRCrew.Desktop\SDRCrew.Desktop.csproj'
$publishDir = Join-Path $root 'tools\obj\publish'
$releasesDir = Join-Path $root 'tools\Releases'
$isAlphaVersion = $Version -like '*-alpha.*'
# normal releases are public; alpha builds go to a PRIVATE repository (the testers' key reads it, see Infrastructure/UpdateService.cs and tools/GUIDA_ALFA_TESTER.md)
$repoName = if ($isAlphaVersion) { 'sdrcrew-alpha' } else { 'sdrcrew-releases' }
$repoUrl = "https://codeberg.org/IU2PYG/$repoName"

if (-not $Token -and -not $PackOnly) { throw "Serve un token Codeberg: passa -Token oppure imposta `$env:CODEBERG_RELEASE_TOKEN (vedi l'intestazione di questo script)." }
if ($Version -notmatch '^\d+\.\d+\.\d+(-alpha\.\d+)?$') { throw "Versione '$Version' non valida: usa Major.Minor.Patch (es. 1.0.1) oppure una versione alfa Major.Minor.Patch-alpha.N (es. 3.4.0-alpha.1)." }
$isAlpha = $isAlphaVersion

Write-Host "== 1/4  Versione ==" -ForegroundColor Cyan
if (-not $NoBumpVersion) {
    (Get-Content $desktopCsproj -Raw) -replace '<Version>[\w.\-]+</Version>', "<Version>$Version</Version>" |
        Set-Content $desktopCsproj -Encoding utf8 -NoNewline
    Write-Host "  SDRCrew.Desktop.csproj -> <Version>$Version</Version>"
} else {
    Write-Host "  -NoBumpVersion: uso la versione gia' nel csproj (deve combaciare con -Version $Version)."
}

# An alpha installer carries the testers' key (read-only token of the private alpha repository), so the testers type nothing: it is written into AlphaBuildKey.cs for the build and put back afterwards.
$keyFile = Join-Path $root 'src\SDRCrew.Desktop\Infrastructure\AlphaBuildKey.cs'
$keyBackup = Get-Content $keyFile -Raw
if ($isAlpha) {
    $alphaKey = if ($env:SDRCREW_ALPHA_KEY) { $env:SDRCREW_ALPHA_KEY } else { [Environment]::GetEnvironmentVariable('SDRCREW_ALPHA_KEY', 'User') }
    if (-not $alphaKey) { throw "Serve la chiave dei collaudatori nella variabile d'ambiente SDRCREW_ALPHA_KEY (il token di sola lettura dell'account sdrcrew-testers): finisce dentro l'installatore alfa, cosi' i collaudatori non devono inserire nulla." }
    $mask = [Text.Encoding]::UTF8.GetBytes('SDRCrew-alpha-key'); $kb = [Text.Encoding]::UTF8.GetBytes($alphaKey.Trim())
    for ($i = 0; $i -lt $kb.Length; $i++) { $kb[$i] = $kb[$i] -bxor $mask[$i % $mask.Length] }
    $encoded = [Convert]::ToBase64String($kb)
    $keyBackup -replace 'Encoded = "[^"]*";', "Encoded = `"$encoded`";" | Set-Content $keyFile -Encoding utf8 -NoNewline
    Write-Host "  chiave dei collaudatori inserita nell'installatore alfa"
}
Write-Host "== 2/4  dotnet publish (Release, win-x64) ==" -ForegroundColor Cyan
Remove-Item $publishDir -Recurse -Force -ErrorAction SilentlyContinue
try {
& dotnet publish "$root\src\SDRCrew.Desktop\SDRCrew.Desktop.csproj" -c Release -r win-x64 --self-contained false -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish fallito (exit $LASTEXITCODE)." }
} finally { Set-Content $keyFile $keyBackup -Encoding utf8 -NoNewline }     # the key never stays in the source

Write-Host "== 3/4  vpk pack ==" -ForegroundColor Cyan
Remove-Item $releasesDir -Recurse -Force -ErrorAction SilentlyContinue
$packArgs = @(
    'pack', '-u', 'SDRCrew', '-v', $Version, '-p', $publishDir, '-e', 'SDRCrew.exe', '-r', 'win-x64',
    '--packTitle', 'SDRCrew', '--packAuthors', 'Juri Botta', '-o', $releasesDir, '--framework', 'net8-x64-desktop',
    '-i', "$root\src\SDRCrew.Desktop\Assets\app.ico"
)
if ($ReleaseNotes) { $packArgs += @('--releaseNotes', $ReleaseNotes) }
$packArgs += '--noPortable'     # nobody uses the portable zip (everybody installs with Setup.exe): it would only use up space on Codeberg (143 MB per release)
& vpk @packArgs
if ($LASTEXITCODE -ne 0) { throw "vpk pack fallito (exit $LASTEXITCODE)." }

if ($PackOnly) { Write-Host "`nPronto in $releasesDir (-PackOnly: niente caricato)." -ForegroundColor Green; return }

if (-not $KeepOld) {
    # Codeberg's storage is limited and nobody needs an old release (the app updates to the latest): clear the older ones, and any
    # half-finished draft of this very version, before uploading - so the new release is the only one there.
    Write-Host "== Cancello le release precedenti da Codeberg ==" -ForegroundColor Cyan
    $apiBase = "https://codeberg.org/api/v1/repos/IU2PYG/$repoName"
    $hdr = @{ Authorization = "token $Token" }
    $existing = @(); foreach ($x in (Invoke-RestMethod -Uri "$apiBase/releases?limit=50" -Headers $hdr)) { $existing += $x }
    foreach ($r in $existing) {
        if ($r.tag_name -eq "v$Version" -and -not $r.draft) { continue }     # the version being (re)published stays

        try { Invoke-RestMethod -Method Delete -Uri "$apiBase/releases/$($r.id)" -Headers $hdr | Out-Null; Write-Host "  release $($r.tag_name) cancellata" }
        catch { Write-Host "  release $($r.tag_name): $($_.Exception.Message)" -ForegroundColor Yellow }
        try { Invoke-RestMethod -Method Delete -Uri "$apiBase/tags/$($r.tag_name)" -Headers $hdr | Out-Null } catch { }
    }
}
Write-Host "== 4/4  vpk upload gitea ($repoUrl) ==" -ForegroundColor Cyan
$uploadArgs = @('upload', 'gitea', '-o', $releasesDir, '--repoUrl', $repoUrl, '--token', $Token, '--tag', "v$Version")
if (-not $DraftOnly) { $uploadArgs += '--publish' }
if ($isAlpha) { $uploadArgs += '--pre' }
& vpk @uploadArgs
if ($LASTEXITCODE -ne 0) { throw "vpk upload fallito (exit $LASTEXITCODE)." }

if (-not $DraftOnly) {
    # Codeberg has corrupted large uploads before (1.2.0: a 4 MB block of every file was wrong after a 504 on upload,
    # so the in-app update failed with "SHA256 doesn't match"): download every asset back and compare it to the local file.
    Write-Host "== Verifica dei file caricati ==" -ForegroundColor Cyan
    $bad = @()
    # assets.win.json is a local Velopack file that vpk upload never sends: it would always "fail" with a 404.
    foreach ($f in Get-ChildItem $releasesDir -File | Where-Object { $_.Name -ne 'assets.win.json' }) {
        $tmp = Join-Path $env:TEMP ("sdrcrew-verify-" + $f.Name)
        try {
            Invoke-WebRequest -Uri "$repoUrl/releases/download/v$Version/$($f.Name)" -OutFile $tmp -UseBasicParsing -Headers @{ Authorization = "token $Token" }
            if ((Get-FileHash $tmp -Algorithm SHA256).Hash -ne (Get-FileHash $f.FullName -Algorithm SHA256).Hash) { $bad += $f.Name }
        } catch { $bad += "$($f.Name) (scaricamento fallito: $($_.Exception.Message))" }
        finally { Remove-Item $tmp -Force -ErrorAction SilentlyContinue }
    }
    if ($bad.Count -gt 0) { throw "File caricati in modo errato su Codeberg: $($bad -join ', '). Cancellali dalla release e ricaricali (API: DELETE/POST /repos/.../releases/<id>/assets)." }
    Write-Host "  tutti i file combaciano con quelli locali." -ForegroundColor Green
}

if (-not $DraftOnly -and -not $isAlpha) {
    # GPLv3: the source of every public release goes out with it (clean snapshot -> github.com/IU2PYG/sdrcrew-source).
    # Only a warning on failure: the release is already published. Commit the version bump first, the snapshot is made from HEAD.
    Write-Host "== Sorgente pubblico (GitHub) ==" -ForegroundColor Cyan
    try { & "$PSScriptRoot\publish-source.ps1" -Version $Version }
    catch { Write-Host "  ATTENZIONE: sorgente pubblico NON aggiornato: $($_.Exception.Message) - rilancia: .\tools\publish-source.ps1 -Version $Version" -ForegroundColor Yellow }
}

Write-Host "`nFatto: SDRCrew $Version pubblicato su $repoUrl" -ForegroundColor Green
if ($DraftOnly) { Write-Host "E' una bozza (-DraftOnly): pubblicala a mano dalla pagina Releases su Codeberg quando sei pronto." -ForegroundColor Yellow }
