# ============================================================
#  KBEA installer build - one command from artifacts to signed Setup.exe.
#  Steps: publish slim -> fetch .NET runtime installers + MinGit
#         -> pack two payload ZIPs -> compile Inno Setup -> sign Setup.exe -> verify.
#
#  Usage:
#    powershell -NoProfile -ExecutionPolicy Bypass -File eng/build-installer.ps1
#    ... -SkipPublish        (reuse existing artifacts/KBEA-Slim)
#    ... -SkipSign           (compile only, no signature)
#    ... -SkipFetch          (reuse cached runtime installers + MinGit, no network)
#    ... -Thumbprint XXXX    (override code-signing cert)
#
#  All comments/output ASCII on purpose (no BOM -> PS 5.1 reads ANSI).
# ============================================================
param(
    [switch]$SkipPublish,
    [switch]$SkipCompile,
    [switch]$SkipSign,
    [switch]$SkipFetch,
    [string]$Thumbprint = ""
)

$ErrorActionPreference = 'Stop'
$ProgressPreference    = 'SilentlyContinue'

$Root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$Artifacts = Join-Path $Root 'artifacts'
$InstallerDir = Join-Path $Artifacts 'installer'
$PayloadDir   = Join-Path $InstallerDir 'payload'
$SlimDir      = Join-Path $Artifacts 'KBEA-Slim'
$PortDir      = Join-Path $Artifacts 'KBEA-Portable'
$IssFile      = Join-Path $Root 'installer/KBEA.iss'
$IsccCandidates = @(
    (Join-Path $env:LOCALAPPDATA 'Programs/Inno Setup 6/ISCC.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6/ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 6/ISCC.exe')
)

function Step([string]$Text) { Write-Host "`n==> $Text" -ForegroundColor Cyan }
function Resolve-Iscc {
    foreach ($p in $IsccCandidates) { if ($p -and (Test-Path $p)) { return $p } }
    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    return $null
}
function Resolve-SignTool {
    if ($env:KBEA_SIGNTOOL -and (Test-Path $env:KBEA_SIGNTOOL)) { return $env:KBEA_SIGNTOOL }
    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    if (Test-Path $kits) {
        $cands = Get-ChildItem $kits -Directory -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -match '^\d+(\.\d+)+$' } |
            Sort-Object { [version]$_.Name } -Descending
        foreach ($c in $cands) {
            $p = Join-Path $c.FullName 'x64\signtool.exe'
            if (Test-Path $p) { return $p }
        }
    }
    $cmd = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    return $null
}
function Resolve-Thumb {
    param([string]$Given)
    if ($Given) { return $Given }
    if ($env:KBEA_SIGN_THUMBPRINT) { return $env:KBEA_SIGN_THUMBPRINT }
    $cert = Get-ChildItem Cert:\CurrentUser\My -ErrorAction SilentlyContinue |
        Where-Object {
            $_.HasPrivateKey -and $_.Subject -like '*7zThinking*' -and
            ($_.EnhancedKeyUsageList | Where-Object { "$($_.ObjectId)$($_.Value)" -match '1\.3\.6\.1\.5\.5\.7\.3\.3' })
        } | Select-Object -First 1
    if ($cert) { return $cert.Thumbprint }
    return $null
}
function Zip-Dir {
    param([string]$Source, [string]$ZipPath)
    if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }
    Add-Type -AssemblyName System.IO.Compression -ErrorAction SilentlyContinue
    Add-Type -AssemblyName System.IO.Compression.FileSystem -ErrorAction SilentlyContinue
    # Use .NET ZipFile for speed on large single-file payloads; PS Compress-Archive is slow here.
    $zip = [System.IO.Compression.ZipFile]::Open($ZipPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        $files = Get-ChildItem $Source -Recurse -File
        foreach ($f in $files) {
            $rel = $f.FullName.Substring($Source.Length).TrimStart('\', '/')
            $entry = $zip.CreateEntry($rel, [System.IO.Compression.CompressionLevel]::Optimal)
            $es = $entry.Open()
            $fs = [System.IO.File]::OpenRead($f.FullName)
            try { $fs.CopyTo($es) } finally { $fs.Dispose(); $es.Dispose() }
        }
    } finally { $zip.Dispose() }
    return (Get-Item $ZipPath).Length
}

# ---- 0. preflight ----
Step 'Preflight'
$Iscc = Resolve-Iscc
if (-not $Iscc) { Write-Host '[ERROR] Inno Setup ISCC.exe not found.' -ForegroundColor Red; exit 1 }
Write-Host "    ISCC: $Iscc"
New-Item -ItemType Directory -Force -Path $InstallerDir | Out-Null
New-Item -ItemType Directory -Force -Path $PayloadDir | Out-Null

# ---- 1. publish slim ----
if ($SkipPublish) {
    Step 'Slim publish skipped (-SkipPublish)'
} else {
    Step 'Publishing framework-dependent slim build'
    & (Join-Path $Root 'eng/publish-slim.ps1')
    if ($LASTEXITCODE -ne 0) { Write-Host "[ERROR] slim publish failed ($LASTEXITCODE)" -ForegroundColor Red; exit $LASTEXITCODE }
}
foreach ($d in @($SlimDir, $PortDir)) {
    if (-not (Test-Path (Join-Path $d 'KBEA.exe'))) {
        Write-Host "[ERROR] missing KBEA.exe in $d" -ForegroundColor Red; exit 1
    }
}

# ---- 2. fetch .NET runtime installers + MinGit ----
if ($SkipFetch) {
    Step 'Runtime/MinGit fetch skipped (-SkipFetch)'
    foreach ($n in @('KBEA-Runtime-WindowsDesktop.exe', 'KBEA-Runtime-AspNetCore.exe', 'KBEA-MinGit.zip')) {
        $p = Join-Path $PayloadDir $n
        if (-not (Test-Path $p)) { Write-Host "[ERROR] missing cached payload: $p" -ForegroundColor Red; exit 1 }
    }
} else {
    Step 'Fetching .NET 8 runtime installers'
    & (Join-Path $Root 'eng/fetch-dotnet-runtime.ps1')
    if ($LASTEXITCODE -ne 0) { Write-Host "[ERROR] runtime fetch failed ($LASTEXITCODE)" -ForegroundColor Red; exit $LASTEXITCODE }
    Step 'Fetching Git for Windows MinGit (bundled git CLI)'
    & (Join-Path $Root 'eng/fetch-git.ps1')
    if ($LASTEXITCODE -ne 0) { Write-Host "[ERROR] MinGit fetch failed ($LASTEXITCODE)" -ForegroundColor Red; exit $LASTEXITCODE }
}

# ---- 3. pack payloads ----
Step 'Packing payload ZIPs'
$slimZip = Join-Path $PayloadDir 'KBEA-Slim.zip'
$portZip = Join-Path $PayloadDir 'KBEA-Portable.zip'
$slimBytes = Zip-Dir -Source $SlimDir -ZipPath $slimZip
Write-Host ("    KBEA-Slim.zip     : {0} MB" -f [math]::Round($slimBytes/1MB,1)) -ForegroundColor Green
$portBytes = Zip-Dir -Source $PortDir -ZipPath $portZip
Write-Host ("    KBEA-Portable.zip : {0} MB" -f [math]::Round($portBytes/1MB,1)) -ForegroundColor Green
# Program-file manifest: union of both editions, used to clean stale program
# files from an old install dir during upgrade. User-data names are excluded
# by the cleanup script's whitelist, never by this manifest.
$manifest = Join-Path $PayloadDir 'program-manifest.txt'
$slimSet = Get-ChildItem $SlimDir -Recurse -File | ForEach-Object { $_.FullName.Substring($SlimDir.Length).TrimStart('\', '/') }
$portSet = Get-ChildItem $PortDir -Recurse -File | ForEach-Object { $_.FullName.Substring($PortDir.Length).TrimStart('\', '/') }
$allRel = $slimSet + $portSet | Sort-Object -Unique
$allRel | Set-Content -Path $manifest -Encoding UTF8
Write-Host ("    program-manifest.txt : {0} entries" -f $allRel.Count) -ForegroundColor DarkGray
# Root CA for the temporary cert step (public cert only).
# Also copy the public cert + one-click import script next to Setup.exe in
# artifacts/installer so the distribution folder can ship them together.
$certSrcDir = Join-Path $Artifacts 'KBEA-Light/certs'
$certSrc = Join-Path $certSrcDir '7zThinking-Root-CA.cer'
if (Test-Path $certSrc) {
    Copy-Item $certSrc (Join-Path $PayloadDir '7zThinking-Root-CA.cer') -Force
    Copy-Item $certSrc (Join-Path $InstallerDir '7zThinking-Root-CA.cer') -Force
    $importBat = Join-Path $certSrcDir 'import-signing-cert.bat'
    if (Test-Path $importBat) {
        Copy-Item $importBat (Join-Path $InstallerDir 'import-signing-cert.bat') -Force
        Write-Host '    7zThinking-Root-CA.cer + import-signing-cert.bat copied to installer dir' -ForegroundColor DarkGray
    } else {
        Write-Host '[WARN] import-signing-cert.bat not found; only root CA copied.' -ForegroundColor Yellow
    }
} else {
    Write-Host '[WARN] root CA not found; cert step will fail if enabled.' -ForegroundColor Yellow
}

# ---- 4. compile Setup.exe ----
if ($SkipCompile) {
    Step 'Compile skipped (-SkipCompile)'
    $exe = Get-ChildItem $InstallerDir -Filter 'KBEA-Setup-*.exe' | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $exe) { Write-Host '[ERROR] no existing Setup.exe for -SkipCompile.' -ForegroundColor Red; exit 1 }
} else {
    Step 'Compiling Setup.exe (Inno Setup)'
    $issAbs = $IssFile
    $out = & $Iscc "/Qp" $issAbs 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) {
        Write-Host $out
        Write-Host "[ERROR] Inno Setup compile failed ($LASTEXITCODE)" -ForegroundColor Red
        exit $LASTEXITCODE
    }
    $exe = Get-ChildItem $InstallerDir -Filter 'KBEA-Setup-*.exe' | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $exe) { Write-Host '[ERROR] Setup.exe not produced.' -ForegroundColor Red; exit 1 }
}
Write-Host ("    Setup: {0} ({1} MB)" -f $exe.Name, [math]::Round($exe.Length/1MB,1)) -ForegroundColor Green

# ---- 5. sign Setup.exe ----
if ($SkipSign) {
    Step 'Signing skipped (-SkipSign)'
} else {
    Step 'Signing Setup.exe'
    $signtool = Resolve-SignTool
    if (-not $signtool) { Write-Host '[ERROR] signtool not found.' -ForegroundColor Red; exit 1 }
    $thumb = Resolve-Thumb $Thumbprint
    if (-not $thumb) { Write-Host '[ERROR] no signing certificate thumbprint.' -ForegroundColor Red; exit 1 }
    $TS_SERVERS = @(
        'http://timestamp.digicert.com',
        'http://timestamp.sectigo.com',
        'http://timestamp.globalsign.com/tsa/rfc3161',
        'http://tsa.starfieldtech.com'
    )
    $TS_ATTEMPTS = 2
    $signed = $false
    $withTs   = $false
    # Native tools write warnings to stderr; Stop treats that as a terminating
    # error. Temporarily relax while calling signtool, then restore.
    $prevEAP = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    # Tier 1: sign WITH timestamp (retry each server, tolerate transient misses).
    foreach ($ts in $TS_SERVERS) {
        for ($a = 1; $a -le $TS_ATTEMPTS; $a++) {
            & $signtool sign /fd SHA256 /tr $ts /td SHA256 /sha1 $thumb $exe.FullName 2>&1 | Out-Null
            if ($LASTEXITCODE -eq 0) { $signed = $true; $withTs = $true; break }
        }
        if ($signed) { break }
    }
    # Tier 2: no timestamp server reachable -> sign without one. Still a valid
    # signature now; it expires with the cert instead of being time-stamped.
    if (-not $signed) {
        Write-Host '    [WARN] all timestamp servers failed; signing without timestamp.' -ForegroundColor Yellow
        & $signtool sign /fd SHA256 /sha1 $thumb $exe.FullName 2>&1 | Out-Null
        if ($LASTEXITCODE -eq 0) { $signed = $true } else {
            $ErrorActionPreference = $prevEAP
            Write-Host '[ERROR] signtool failed even without timestamp.' -ForegroundColor Red; exit 1
        }
    }
    $ErrorActionPreference = $prevEAP
    $sig = Get-AuthenticodeSignature $exe.FullName
    Write-Host ("    signature: {0} ({1})" -f $sig.Status, $sig.SignerCertificate.Subject) -ForegroundColor Green
    Write-Host ("    timestamp: {0}" -f $(if ($withTs) { 'yes' } else { 'no (expires with cert)' })) -ForegroundColor $(if ($withTs) {'Green'} else {'Yellow'})
}

# ---- 6. summary ----
Step 'Summary'
Write-Host "    Setup.exe : $($exe.FullName)"
Write-Host "    Slim ZIP  : $slimZip"
Write-Host "    Portable  : $portZip"
Write-Host "    Cert      : $(Join-Path $InstallerDir '7zThinking-Root-CA.cer') (+ import-signing-cert.bat)"
Write-Host '    Done. Test: KBEA-Setup-*.exe /VERYSILENT /DIR="C:\Temp\KBEA-Install-Test"'
exit 0
