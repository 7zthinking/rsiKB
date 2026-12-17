param(
    [switch]$Force
)

$ErrorActionPreference = 'Stop'

$Root = Split-Path -Parent $PSScriptRoot
$Payload = Join-Path $Root 'artifacts\installer\payload'
New-Item -ItemType Directory -Force -Path $Payload | Out-Null

# Stable aka.ms links always point to the latest 8.0 patch.
# Logical names are version-free so KBEA.iss never needs editing on patch updates.
$Items = @(
    @{ Name = 'KBEA-Runtime-WindowsDesktop.exe'; Url = 'https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe'; Min = 50000000 },
    @{ Name = 'KBEA-Runtime-AspNetCore.exe';     Url = 'https://aka.ms/dotnet/8.0/aspnetcore-runtime-win-x64.exe';     Min = 9000000  }
)

$curl = Get-Command curl.exe -ErrorAction SilentlyContinue
if (-not $curl) { Write-Host '[ERROR] curl.exe not found.' -ForegroundColor Red; exit 1 }

$versionLines = @('# .NET runtime installers embedded in KBEA Setup', '# fetched: ' + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))

foreach ($it in $Items) {
    $Out = Join-Path $Payload $it.Name
    $need = $Force

    if (Test-Path $Out) {
        $len = (Get-Item $Out).Length
        if ($len -ge $it.Min) {
            Write-Host ('  cached: {0} ({1:N1} MB)' -f $it.Name, ($len / 1MB)) -ForegroundColor Green
        } else {
            Write-Host ('  cached file too small ({0} bytes), re-downloading.' -f $len) -ForegroundColor Yellow
            $need = $true
        }
    } else {
        $need = $true
    }

    if ($need) {
        Write-Host ('  fetching: {0}' -f $it.Url) -ForegroundColor Cyan
        if (Test-Path $Out) { Remove-Item $Out -Force }
        & $curl.Source -L -sS -o $Out $it.Url
        if ($LASTEXITCODE -ne 0) { Write-Host '[ERROR] download failed.' -ForegroundColor Red; exit 1 }
        $len = (Get-Item $Out).Length
        if ($len -lt $it.Min) { Write-Host ('[ERROR] downloaded file too small: {0} bytes.' -f $len) -ForegroundColor Red; exit 1 }
        Write-Host ('  saved: {0} ({1:N1} MB)' -f $it.Name, ($len / 1MB)) -ForegroundColor Green
    }

    try {
        $sig = Get-AuthenticodeSignature $Out
        $signer = if ($sig.SignerCertificate) { $sig.SignerCertificate.Subject } else { '(none)' }
        Write-Host ('  signature: {0} / {1}' -f $sig.Status, $signer) -ForegroundColor DarkGray
        $versionLines += ('{0}: {1} | {2}' -f $it.Name, $sig.Status, $signer)
    } catch {
        $versionLines += ('{0}: signature check unavailable' -f $it.Name)
    }

    # Resolve the actual version from the redirect target, for the record.
    try {
        $hdr = & $curl.Source -sIL --max-time 30 $it.Url 2>$null
        $loc = $hdr | Where-Object { $_ -match '^Location:' } | Select-Object -Last 1
        if ($loc) { $versionLines += ('{0} source: {1}' -f $it.Name, $loc.Trim()) }
    } catch { }
}

$verFile = Join-Path $Payload 'runtime-versions.txt'
$versionLines | Set-Content -Path $verFile -Encoding UTF8
Write-Host ('  version record: {0}' -f $verFile) -ForegroundColor DarkGray
Write-Host '[OK] .NET runtime installers ready.' -ForegroundColor Green
