# ============================================================
#  KBEA batch code signer — INCREMENTAL
#  Three tiers to avoid re-signing unchanged files:
#    1. Already has a valid signature  -> skip (and backfill the cache if missing)
#    2. Content key matches cache     -> copy cached signed file back (no signtool)
#    3. New/changed content            -> signtool sign + store into cache
#  Cache key = SHA-256 of the PE with the Authenticode signature normalized away
#  (cert table truncated, CheckSum + security data directory zeroed), so a signed
#  file and its unsigned original share one key -> the cache survives publish.
#  Timestamped via DigiCert RFC3161 (fallback servers below).
#  Run any time the artifacts are rebuilt.
# ============================================================
$ErrorActionPreference = 'Continue'
$ProgressPreference    = 'SilentlyContinue'

# Locate signtool: KBEA_SIGNTOOL env override, then the newest Windows Kits install.
function Resolve-SignTool {
    if ($env:KBEA_SIGNTOOL -and (Test-Path $env:KBEA_SIGNTOOL)) { return $env:KBEA_SIGNTOOL }
    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    if (Test-Path $kits) {
        # 只取形如 10.0.26100.0 的版本目录：bin 下还混有 arm64 / x86 等架构目录，
        # 原实现用 -replace '[^0-9.]' 会把 arm64 变成 "64"，[version] 转换直接抛错。
        $candidates = Get-ChildItem $kits -Directory -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -match '^\d+(\.\d+)+$' } |
            Sort-Object { [version]$_.Name } -Descending
        foreach ($c in $candidates) {
            $p = Join-Path $c.FullName 'x64\signtool.exe'
            if (Test-Path $p) { return $p }
        }
    }
    $onPath = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($onPath) { return $onPath.Source }
    return $null
}

$SIGNTOOL = Resolve-SignTool
$THUMB    = if ($env:KBEA_SIGN_THUMBPRINT) { $env:KBEA_SIGN_THUMBPRINT }
            else { (Read-Host -Prompt 'Code-signing certificate thumbprint (or set KBEA_SIGN_THUMBPRINT)') }
if ([string]::IsNullOrWhiteSpace($THUMB)) {
    Write-Host "[ERROR] no signing certificate thumbprint provided." -ForegroundColor Red
    exit 1
}
$ARTIFACTS = Join-Path $PSScriptRoot 'artifacts'
$CACHE_DIR = Join-Path $ARTIFACTS '.sign-cache'
# 签名缓存清理：缓存按内容键存放已签名副本且永不过期，每次构建 Portable 单文件
# (~200MB) 或 Setup (~270MB) 都会新增一份，历史会累积到几十 GB。
# 每次签名结束只保留「当前 artifacts 产物引用的键」+「最近 N 天内生成的条目」。
$CACHE_KEEP_DAYS = 7

# Multiple RFC3161 timestamp servers — first reachable wins.
$TS_SERVERS = @(
    'http://timestamp.digicert.com'
    'http://timestamp.sectigo.com'
    'http://timestamp.globalsign.com/tsa/rfc3161'
    'http://tsa.starfieldtech.com'
)

# Retry policy for timestamp failures.
# 实测：DigiCert 时间戳服务器偶发 "could not be reached"，同一文件首次失败、
# 紧接着重试 4 次全部成功——单次尝试会把这种瞬时抖动当成硬失败。
$TS_ATTEMPTS_PER_SERVER = 3   # 每个服务器最多试几次
$TS_RETRY_DELAY_MS      = 1500 # 每次重试前的退避

# 不可重试的失败特征：重试或换时间戳服务器都无意义，直接失败并给出可操作的提示。
#   - 文件被占用：需要先停掉 KBEA / KBEA.Worker 进程
#   - 证书缺失/指纹不匹配：需要修证书环境
$NON_RETRYABLE_PATTERNS = @(
    'being used by another process'
    'Access is denied'
    'No certificates were found'
    'certificate.*not found'
    'Cannot find the certificate'
)

if (-not (Test-Path $SIGNTOOL)) {
    Write-Host "[ERROR] signtool not found: $SIGNTOOL" -ForegroundColor Red
    exit 1
}
if (-not (Test-Path $ARTIFACTS)) {
    Write-Host "[ERROR] artifacts folder not found: $ARTIFACTS" -ForegroundColor Red
    exit 1
}
if (-not (Test-Path $CACHE_DIR)) { New-Item $CACHE_DIR -ItemType Directory -Force | Out-Null }

Write-Host ""
Write-Host "=== KBEA Incremental Signer ===" -ForegroundColor Cyan
Write-Host "Root     : $ARTIFACTS"
Write-Host "Cache    : $CACHE_DIR"
Write-Host "Signer   : thumbprint $THUMB"
Write-Host "TS hosts : $($TS_SERVERS -join ', ')"
Write-Host ""

function Get-ContentKey {
    <#
      签名无关的内容键：对 PE 做归一化后取 SHA-256。
      签名只是往 PE 尾部追加证书表并改写 CheckSum / 安全数据目录项，
      把这三处归一化（截断到 certOff、CheckSum 置零、安全目录项置零）后，
      「未签名文件」与「它的已签名版本」得到同一个键 —— 缓存才能跨 publish 命中，
      已签名文件也才能回填进缓存（否则永远算不出签名前的哈希）。
      无法安全归一化（非 PE / 证书表不在文件末尾）时返回 $null，调用方按不可缓存处理。
    #>
    param([string]$Path)
    try {
        $b = [System.IO.File]::ReadAllBytes($Path)
        if ($b.Length -lt 0x40) { return $null }
        $pe = [BitConverter]::ToInt32($b, 0x3C)
        if ($pe -le 0 -or $pe + 24 -ge $b.Length) { return $null }
        $opt = $pe + 24
        $magic = [BitConverter]::ToUInt16($b, $opt)
        if ($magic -ne 0x10b -and $magic -ne 0x20b) { return $null }
        $ddStart   = if ($magic -eq 0x20b) { $opt + 112 } else { $opt + 96 }
        $cksumOff  = $opt + 64
        $secDirOff = $ddStart + 32
        if ($secDirOff + 8 -gt $b.Length) { return $null }

        $certOff  = [BitConverter]::ToInt32($b, $secDirOff)
        $certSize = [BitConverter]::ToInt32($b, $secDirOff + 4)
        if ($certSize -gt 0) {
            # 证书表必须正好在文件末尾，否则截断会丢数据（单文件 bundle 在证书表之前，安全）
            if ($certOff -le 0 -or $certOff + $certSize -ne $b.Length) { return $null }
            $end = $certOff
        } else {
            $end = $b.Length
        }

        $buf = New-Object byte[] $end
        [Array]::Copy($b, $buf, $end)
        for ($i = 0; $i -lt 4; $i++) { $buf[$cksumOff + $i] = 0 }
        for ($i = 0; $i -lt 8; $i++) { $buf[$secDirOff + $i] = 0 }

        $sha = [System.Security.Cryptography.SHA256]::Create()
        try {
            return ([BitConverter]::ToString($sha.ComputeHash($buf)) -replace '-', '').ToLowerInvariant()
        } finally { $sha.Dispose() }
    } catch { return $null }
}

function Test-SignatureValid {
    param([string]$Path)
    try {
        return (Get-AuthenticodeSignature -FilePath $Path).Status -eq 'Valid'
    } catch { return $false }
}

function Test-NonRetryable {
    param([string]$Output)
    foreach ($p in $NON_RETRYABLE_PATTERNS) {
        if ($Output -match $p) { return $true }
    }
    return $false
}

function Sign-One {
    param([string]$Path)

    # 记录最后一次失败原因，供最终报告使用（区分时间戳抖动 / 文件占用 / 证书问题）
    $script:LastSignError = ''

    foreach ($ts in $TS_SERVERS) {
        for ($attempt = 1; $attempt -le $TS_ATTEMPTS_PER_SERVER; $attempt++) {
            $output = & $SIGNTOOL sign /fd SHA256 /tr $ts /td SHA256 /sha1 $THUMB $Path 2>&1
            if ($LASTEXITCODE -eq 0) {
                if ($attempt -gt 1) {
                    Write-Host ("  [retry] 第 $attempt 次尝试成功 ($ts)") -ForegroundColor DarkGray
                }
                return $true
            }

            $text = ($output | Out-String).Trim()
            $script:LastSignError = $text

            # 不可重试：换服务器也是白试，立刻返回让调用方报告
            if (Test-NonRetryable $text) { return $false }

            # 时间戳类失败：退避后重试同一服务器，仍失败再换下一个服务器
            if ($attempt -lt $TS_ATTEMPTS_PER_SERVER) {
                Write-Host ("  [retry] 时间戳失败，${TS_RETRY_DELAY_MS}ms 后重试 ($ts, 第 $attempt/$TS_ATTEMPTS_PER_SERVER 次)") -ForegroundColor DarkGray
                Start-Sleep -Milliseconds $TS_RETRY_DELAY_MS
            }
        }
        Write-Host ("  [retry] 服务器不可用，切换下一个: $ts") -ForegroundColor DarkGray
    }
    return $false
}

$files = Get-ChildItem $ARTIFACTS -Recurse -Include *.exe,*.dll |
    Where-Object { $_.DirectoryName -ne $CACHE_DIR }
# 清理时要保留的缓存键：当前 artifacts 产物引用的全部内容键
$keepKeys = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
$count = $files.Count
$skipSigned = 0
$cacheHit   = 0
$backfilled = 0
$ok         = 0
$fail       = 0
$failedFiles = @()

$sw = [System.Diagnostics.Stopwatch]::StartNew()

for ($i = 0; $i -lt $count; $i++) {
    $f = $files[$i]
    $rel = $f.FullName.Replace("$ARTIFACTS\", '')

    $key = Get-ContentKey $f.FullName
    if ($key) { [void]$keepKeys.Add($key + $f.Extension) }
    $cachedPath = if ($key) { Join-Path $CACHE_DIR ($key + $f.Extension) } else { $null }
    $alreadySigned = Test-SignatureValid $f.FullName

    # Tier 1: 已签名 → 跳过；但缓存里没有对应条目时回填（否则下次 publish 覆盖成未签名后必然全量重签）
    if ($alreadySigned) {
        if ($cachedPath -and -not (Test-Path $cachedPath)) {
            try { Copy-Item $f.FullName $cachedPath -Force; $backfilled++ } catch { }
        }
        $skipSigned++
        continue
    }

    # Tier 2: 内容键命中缓存（缓存里存的永远是已签名副本）→ 直接回填，不碰 signtool
    if ($cachedPath -and (Test-Path $cachedPath) -and (Test-SignatureValid $cachedPath)) {
        try {
            Copy-Item $cachedPath $f.FullName -Force
            $cacheHit++
            continue
        } catch {
            # copy failed (locked?) -> fall through to real signing
        }
    }

    # Tier 3: 真正签名，签完按内容键入缓存
    if (Sign-One $f.FullName) {
        if ($cachedPath) {
            try { Copy-Item $f.FullName $cachedPath -Force } catch { }
        }
        $ok++
    } else {
        # 记录失败原因：原来一律提示「可能被进程占用」，实际多数是时间戳抖动，
        # 按真实原因分类才能给出可操作的处置建议。
        $reason = if (Test-NonRetryable $script:LastSignError) {
            if ($script:LastSignError -match 'being used by another process|Access is denied') {
                '文件被占用（先执行 Stop-Process -Name KBEA,KBEA.Worker -Force 再重跑）'
            } else {
                '证书问题（检查指纹与 CurrentUser\My 存储）'
            }
        } else {
            "所有时间戳服务器均失败（已重试 $($TS_SERVERS.Count * $TS_ATTEMPTS_PER_SERVER) 次）"
        }
        $failedFiles += [pscustomobject]@{ Path = $f.FullName; Reason = $reason }
        $fail++
    }
}

$sw.Stop()

Write-Host ""
Write-Host "=== Done ($([math]::Round($sw.Elapsed.TotalSeconds, 1)) s) ===" -ForegroundColor Cyan
Write-Host "Files        : $count"
Write-Host "Skipped(signed): $skipSigned"
Write-Host "Cache hit    : $cacheHit"
Write-Host "Cache backfill : $backfilled"
Write-Host "Newly signed : $ok"
Write-Host "Failed       : $fail"

# Verify round — Get-AuthenticodeSignature is in-process (fast) and
# checks the same trust chain as signtool verify.
Write-Host ""
Write-Host "Verifying all signatures..."
$vOK = 0
$vBad = 0
foreach ($f in $files) {
    if (Test-SignatureValid $f.FullName) { $vOK++ } else {
        Write-Host ("  [BAD] " + $f.FullName.Replace("$ARTIFACTS\", '')) -ForegroundColor Yellow
        $vBad++
    }
}
Write-Host "Verify valid : $vOK   invalid : $vBad" -ForegroundColor $(if ($vBad -eq 0) {'Green'} else {'Yellow'})

# ---- 清理旧签名缓存：只保留当前产物键 + 最近 $CACHE_KEEP_DAYS 天 ----
$cutoff = (Get-Date).AddDays(-$CACHE_KEEP_DAYS)
$prunedCount = 0
$prunedBytes = [long]0
foreach ($c in Get-ChildItem $CACHE_DIR -File -ErrorAction SilentlyContinue) {
    if ($keepKeys.Contains($c.Name)) { continue }
    if ($c.LastWriteTime -ge $cutoff) { continue }
    $len = $c.Length
    try {
        Remove-Item -LiteralPath $c.FullName -Force -ErrorAction Stop
        $prunedCount++
        $prunedBytes += $len
    } catch { }
}
$keptCount = @(Get-ChildItem $CACHE_DIR -File -ErrorAction SilentlyContinue).Count
Write-Host ("Cache pruned : {0} old file(s), {1:N1} MB removed; {2} kept" -f $prunedCount, ($prunedBytes / 1MB), $keptCount)

if ($fail -gt 0) {
    Write-Host ""
    Write-Host "[WARNING] 以下文件签名失败（已按原因分类）：" -ForegroundColor Yellow
    $failedFiles | ForEach-Object {
        Write-Host ("  " + $_.Path.Replace("$ARTIFACTS\", '')) -ForegroundColor Yellow
        Write-Host ("      原因: " + $_.Reason) -ForegroundColor DarkYellow
    }
    Write-Host ""
    Write-Host "  处置：时间戳类失败可直接重跑本脚本（内容未变，走缓存不会重签）；" -ForegroundColor DarkGray
    Write-Host "        文件占用类需先停进程。" -ForegroundColor DarkGray
}
if ($vBad -gt 0) { Write-Host "[WARNING] $vBad file(s) failed verification!" -ForegroundColor Red; exit 2 }
exit 0
