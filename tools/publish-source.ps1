#Requires -Version 5.1
<#
.SYNOPSIS
  Publishes a clean snapshot of the committed source (HEAD) of this repository to the public GitHub
  repository IU2PYG/sdrcrew-source, one commit + tag per released version (GPLv3: the source must be
  available with every release).

.DESCRIPTION
  Takes `git archive HEAD` (only committed files), removes what must not be public (roadmaps, research and test
  notes, announcement drafts, the website, test recordings of undocumented origin), adds a README note and the logo,
  then commits and pushes in a separate working clone (default: ..\sdrcrew-source-copia, cloned from GitHub if missing).
  Pushing uses the Git Credential Manager login already on this PC. Release.ps1 calls this after a stable release;
  failures there are only a warning (the release itself is already out).

.EXAMPLE
  .\tools\publish-source.ps1 -Version 3.4.11
#>
param(
    [Parameter(Mandatory = $true)] [string]$Version,
    [string]$CloneDir,
    [string]$RemoteUrl = 'https://github.com/IU2PYG/sdrcrew-source.git',
    [switch]$NoPush
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $CloneDir) { $CloneDir = Join-Path (Split-Path $root) 'sdrcrew-source-copia' }
$env:GIT_TERMINAL_PROMPT = '0'

function Invoke-Git { param([string]$Dir, [string[]]$GitArgs)
    $ErrorActionPreference = 'Continue'   # git writes progress to stderr: not an error in Windows PowerShell
    & git -C $Dir @GitArgs
    if ($LASTEXITCODE -ne 0) { throw "git $($GitArgs -join ' ') fallito (exit $LASTEXITCODE)." }
}

# 1. committed files only, into a fresh temp folder
$tmp = Join-Path $env:TEMP ("sdrcrew-source-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $tmp | Out-Null
try {
    $zip = Join-Path $tmp 'src.zip'
    Invoke-Git $root @('archive', '--format=zip', '-o', $zip, 'HEAD')
    $snap = Join-Path $tmp 'snap'
    Expand-Archive $zip $snap

    # 2. what stays private
    $drop = @('research_notes', 'site', 'tools\announce', 'tools\blog-en', 'tools\youtube', 'docs\YOUTUBE-CANALE.md',
              'HANDOFF_DRM.md', 'ESTERNI_INVENTARIO.md', 'ELENCO_SATELLITI_NATIVI.md',
              'tests\SDRCrew.Web.Tests\TestData\mt63', 'tests\SDRCrew.Web.Tests\TestData\ofdm')
    foreach ($d in $drop) { Remove-Item (Join-Path $snap $d) -Recurse -Force -ErrorAction SilentlyContinue }
    foreach ($pat in @('ROADMAP*.md', 'PROVE_*.md')) { Get-ChildItem $snap -File -Filter $pat | Remove-Item -Force }
    Get-ChildItem (Join-Path $snap 'tools') -File -Filter 'release-notes-*.md' -ErrorAction SilentlyContinue | Remove-Item -Force

    # 3. notes for readers
    Add-Content (Join-Path $snap 'README.md') @"

---

## About this source copy

This repository holds the source code of each released version of SDRCrew (GPLv3, see ``LICENSE`` and ``THIRD_PARTY_NOTICES.md``). It is a snapshot made for every release: working notes, roadmaps and announcement drafts are not included. Test recordings of unclear origin are omitted (see ``tests/SDRCrew.Web.Tests/TestData/NOTICE.txt``).
"@
    Add-Content (Join-Path $snap 'tests\SDRCrew.Web.Tests\TestData\NOTICE.txt') "`nmt63/ and ofdm/ recordings are left out of this public source copy (their origin is not documented); the tests that use them need those files and will fail without them."
    New-Item -ItemType Directory (Join-Path $snap 'docs') -Force | Out-Null
    Copy-Item (Join-Path $root 'site\img\logo.png') (Join-Path $snap 'docs\logo.png') -Force

    # 4. the working clone
    if (-not (Test-Path (Join-Path $CloneDir '.git'))) { $ErrorActionPreference = 'Continue'; & git clone $RemoteUrl $CloneDir; $ErrorActionPreference = 'Stop'; if ($LASTEXITCODE -ne 0) { throw 'git clone fallito.' } }
    else { Invoke-Git $CloneDir @('pull', '--ff-only', 'origin', 'main') }
    Get-ChildItem $CloneDir -Force | Where-Object { $_.Name -ne '.git' } | Remove-Item -Recurse -Force
    Copy-Item (Join-Path $snap '*') $CloneDir -Recurse -Force
    Copy-Item (Join-Path $snap '.gitignore') $CloneDir -Force -ErrorAction SilentlyContinue

    Invoke-Git $CloneDir @('add', '-A')
    $changed = & git -C $CloneDir status --porcelain
    if (-not $changed) { Write-Host "  sorgente pubblico gia' aggiornato: nessuna differenza." -ForegroundColor Green }
    else {
        Invoke-Git $CloneDir @('commit', '-q', '-m', "SDRCrew $Version - source code")
    }
    Invoke-Git $CloneDir @('tag', '-f', "v$Version")
    if (-not $NoPush) {
        Invoke-Git $CloneDir @('push', 'origin', 'main')
        Invoke-Git $CloneDir @('push', '-f', 'origin', "v$Version")
        Write-Host "  sorgente $Version pubblicato su $($RemoteUrl -replace '\.git$','')" -ForegroundColor Green
    }
} finally { Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue }
