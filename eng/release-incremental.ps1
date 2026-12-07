# ============================================================
#  KBEA incremental release: publish (Light + Portable) -> incremental sign -> smoke
#  One command for the routine "I changed code, give me testable artifacts" loop.
#
#  Usage:
#    powershell -NoProfile -ExecutionPolicy Bypass -File eng/release-incremental.ps1
#    powershell -NoProfile -ExecutionPolicy Bypass -File eng/release-incremental.ps1 -SkipSmoke
#
#  Notes (all comments ASCII on purpose: this file has no BOM, PS 5.1 parses it as ANSI):
#    - publish.ps1 reuses obj/bin, so only changed projects are rebuilt.
#    - sign.ps1 is incremental (valid signature -> skip; content hash in
#      artifacts\.sign-cache -> copy back; only new/changed content hits signtool).
#      NEVER switch back to full re-signing.
#    - Stale KBEA / KBEA.Worker processes lock artifacts\KBEA-Light\*.dll and make
#      MSBuild fail with MSB3027/MSB3021 after 10 retries -> killed first.
# ============================================================
param(
    [string]$Thumbprint = "",
    [switch]$SkipSmoke,
    [switch]$SkipPublish
)

$ErrorActionPreference = 'Stop'
$ProgressPreference    = 'SilentlyContinue'

$Root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$Dotnet = Join-Path $Root '.dotnet/dotnet.exe'
if (-not (Test-Path $Dotnet)) { $Dotnet = 'dotnet' }
$PortDir  = Join-Path $Root 'artifacts/KBEA-Portable'
$LightDir = Join-Path $Root 'artifacts/KBEA-Light'

function Step([string]$Text) { Write-Host "`n==> $Text" -ForegroundColor Cyan }

# ---- 0. release file locks ----
Step 'Stopping stale KBEA processes'
$stale = Get-Process -Name KBEA, KBEA.Worker -ErrorAction SilentlyContinue
if ($stale) {
    foreach ($p in $stale) { Write-Host "    kill $($p.ProcessName) (PID $($p.Id))" -ForegroundColor Yellow }
    $stale | Stop-Process -Force -Confirm:$false
    Start-Sleep -Seconds 2
} else {
    Write-Host '    none running'
}

# ---- 1. certificate thumbprint ----
Step 'Resolving code-signing certificate'
if (-not $Thumbprint) { $Thumbprint = $env:KBEA_SIGN_THUMBPRINT }
if (-not $Thumbprint) {
    # Project self-signed cert: CN contains 7zThinking, has private key, code-signing EKU.
    # Match the EKU by OID (1.3.6.1.5.5.7.3.3): FriendlyName is localized on this machine
    # (zh-CN shows a Chinese name), so an English -like match silently finds nothing.
    # Note: the Oid object exposes the dotted value through ObjectId (string), not .Value.
    $cert = Get-ChildItem Cert:\CurrentUser\My -ErrorAction SilentlyContinue |
        Where-Object {
            $_.HasPrivateKey -and $_.Subject -like '*7zThinking*' -and
            ($_.EnhancedKeyUsageList | Where-Object { "$($_.ObjectId)$($_.Value)" -match '1\.3\.6\.1\.5\.5\.7\.3\.3' })
        } | Select-Object -First 1
    if ($cert) { $Thumbprint = $cert.Thumbprint; Write-Host "    auto-detected: $Thumbprint ($($cert.Subject))" }
}
if (-not $Thumbprint) { $Thumbprint = Read-Host -Prompt 'Code-signing certificate thumbprint' }
if ([string]::IsNullOrWhiteSpace($Thumbprint)) { Write-Host '[ERROR] no thumbprint' -ForegroundColor Red; exit 1 }
$env:KBEA_SIGN_THUMBPRINT = $Thumbprint

# ---- 2. publish ----
if ($SkipPublish) {
    Step 'Publish skipped (-SkipPublish)'
} else {
    Step 'Publishing Portable + Light (+ Worker + plugins)'
    & (Join-Path $Root 'publish.ps1')
    if ($LASTEXITCODE -ne 0) { Write-Host "[ERROR] publish failed ($LASTEXITCODE)" -ForegroundColor Red; exit $LASTEXITCODE }
}

# ---- 3. incremental sign ----
Step 'Incremental signing'
& (Join-Path $Root 'sign.ps1')
if ($LASTEXITCODE -ne 0) { Write-Host "[ERROR] sign failed ($LASTEXITCODE)" -ForegroundColor Red; exit $LASTEXITCODE }

# ---- 4. smoke both artifacts ----
$smokeResult = 'skipped'
if (-not $SkipSmoke) {
    Step 'Smoke testing both artifacts'
    $smokeDll = Join-Path $Root 'src/KBEA.Smoke/bin/Release/net8.0-windows/KBEA.Smoke.dll'
    if (-not (Test-Path $smokeDll)) {
        & $Dotnet build (Join-Path $Root 'src/KBEA.Smoke/KBEA.Smoke.csproj') -c Release -v q --nologo
        if ($LASTEXITCODE -ne 0) { Write-Host '[ERROR] smoke build failed' -ForegroundColor Red; exit $LASTEXITCODE }
    }
    $env:DOTNET_ROOT = Split-Path -Parent $Dotnet
    $env:PATH = "$($env:DOTNET_ROOT);$env:PATH"
    $env:DOTNET_CLI_HOME = Join-Path $Root '.dotnet-home'
    $env:NUGET_PACKAGES = Join-Path $Root '.nuget/packages'

    $failed = @()
    foreach ($exe in @((Join-Path $PortDir 'KBEA.exe'), (Join-Path $LightDir 'KBEA.exe'))) {
        if (-not (Test-Path $exe)) { $failed += "$exe (missing)"; continue }
        $out = & $Dotnet $smokeDll $exe 2>&1 | Out-String
        $code = $LASTEXITCODE
        $pass = ([regex]::Matches($out, '(?m)^PASS')).Count
        $fail = ([regex]::Matches($out, '(?m)^FAIL')).Count
        Write-Host ("    {0}: exit={1} PASS={2} FAIL={3}" -f (Split-Path -Leaf (Split-Path -Parent $exe)), $code, $pass, $fail)
        if ($code -ne 0 -or $fail -gt 0) { $failed += "$exe (exit=$code, FAIL=$fail)" }
    }
    $smokeResult = if ($failed.Count -eq 0) { 'all green' } else { 'FAILED: ' + ($failed -join '; ') }
}

# ---- 5. summary ----
Step 'Summary'
foreach ($dir in @($PortDir, $LightDir)) {
    if (-not (Test-Path $dir)) { continue }
    $files = Get-ChildItem $dir -Recurse -File
    $mb = [math]::Round(($files | Measure-Object Length -Sum).Sum / 1MB, 1)
    $unsigned = $files | Where-Object { $_.Extension -in '.exe', '.dll' } | ForEach-Object {
        $sig = Get-AuthenticodeSignature $_.FullName
        if ($sig.Status -ne 'Valid') { $_.Name }
    }
    Write-Host ("    {0}: {1} files, {2} MB, unsigned/Invalid: {3}" -f (Split-Path -Leaf $dir), $files.Count, $mb, ($(if ($unsigned) { $unsigned.Count } else { 0 })))
}
Write-Host "    smoke: $smokeResult"
Write-Host "    ready for manual testing: $PortDir\KBEA.exe | $LightDir\KBEA.exe"
if ($smokeResult -like 'FAILED*') { exit 1 }
exit 0
