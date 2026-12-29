# ============================================================
#  Fetch Git for Windows MinGit (portable git CLI) for KBEA Setup.
#  MinGit is the official minimal Git for Windows distribution intended
#  for embedding in applications (includes cmd\git.exe + Git Credential
#  Manager). Version and SHA-256 are pinned from the upstream release
#  notes, so mirror downloads are integrity-checked before use.
#
#  Output: artifacts/installer/payload/KBEA-MinGit.zip
#          artifacts/installer/payload/git-version.txt
#  Usage:
#    powershell -NoProfile -ExecutionPolicy Bypass -File eng/fetch-git.ps1
#    ... -Force    (ignore cached copy and re-download)
#
#  All comments/output ASCII on purpose (no BOM -> PS 5.1 reads ANSI).
# ============================================================
param(
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$ProgressPreference    = 'SilentlyContinue'

$Root = Split-Path -Parent $PSScriptRoot
$Payload = Join-Path $Root 'artifacts\installer\payload'
New-Item -ItemType Directory -Force -Path $Payload | Out-Null

# Pinned upstream release (must match #define BundledGitVersion in installer/KBEA.iss)
$GitVersion = '2.56.1.2'
$GitTag     = 'v2.56.1.windows.2'
$FileName   = 'MinGit-' + $GitVersion + '-64-bit.zip'
$Sha256     = 'e9a9cad9be796c049d2bf709aadb728d85615011675b8e0c67548bda66f30d28'
$MinBytes   = 40000000
$Out        = Join-Path $Payload 'KBEA-MinGit.zip'
$Urls = @(
    ('https://github.com/git-for-windows/git/releases/download/{0}/{1}' -f $GitTag, $FileName),
    ('https://registry.npmmirror.com/-/binary/git-for-windows/{0}/{1}' -f $GitTag, $FileName)
)

$curl = Get-Command curl.exe -ErrorAction SilentlyContinue
if (-not $curl) { Write-Host '[ERROR] curl.exe not found.' -ForegroundColor Red; exit 1 }

function Get-Sha256([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

$need = $Force
if (Test-Path $Out) {
    $len  = (Get-Item $Out).Length
    $hash = Get-Sha256 $Out
    if (($len -ge $MinBytes) -and ($hash -eq $Sha256)) {
        Write-Host ('  cached: KBEA-MinGit.zip ({0:N1} MB, sha256 ok)' -f ($len / 1MB)) -ForegroundColor Green
    } else {
        Write-Host ('  cached file invalid (size={0}, sha256={1}), re-downloading.' -f $len, $hash) -ForegroundColor Yellow
        $need = $true
    }
} else {
    $need = $true
}

if ($need) {
    $ok = $false
    foreach ($url in $Urls) {
        Write-Host ('  fetching: {0}' -f $url) -ForegroundColor Cyan
        $tmp = $Out + '.part'
        if (Test-Path $tmp) { Remove-Item $tmp -Force }
        & $curl.Source -L -sS --retry 2 --connect-timeout 20 -o $tmp $url
        if (($LASTEXITCODE -ne 0) -or (-not (Test-Path $tmp))) {
            Write-Host '    download failed, trying next source.' -ForegroundColor Yellow
            continue
        }
        $len = (Get-Item $tmp).Length
        if ($len -lt $MinBytes) {
            Write-Host ('    file too small ({0} bytes), trying next source.' -f $len) -ForegroundColor Yellow
            continue
        }
        $hash = Get-Sha256 $tmp
        if ($hash -ne $Sha256) {
            Write-Host ('    sha256 mismatch ({0}), trying next source.' -f $hash) -ForegroundColor Yellow
            continue
        }
        Move-Item $tmp $Out -Force
        $ok = $true
        Write-Host ('  saved: KBEA-MinGit.zip ({0:N1} MB, sha256 ok)' -f ($len / 1MB)) -ForegroundColor Green
        break
    }
    if (-not $ok) { Write-Host '[ERROR] could not download a verified MinGit package.' -ForegroundColor Red; exit 1 }
}

$verFile = Join-Path $Payload 'git-version.txt'
@(
    '# Git CLI (MinGit) embedded in KBEA Setup',
    ('version: ' + $GitVersion + ' (' + $GitTag + ')'),
    ('source: ' + $Urls[0]),
    ('sha256: ' + $Sha256),
    ('fetched: ' + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))
) | Set-Content -Path $verFile -Encoding UTF8
Write-Host ('  version record: {0}' -f $verFile) -ForegroundColor DarkGray
Write-Host '[OK] MinGit payload ready.' -ForegroundColor Green
exit 0
