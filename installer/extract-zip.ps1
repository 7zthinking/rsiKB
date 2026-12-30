# ============================================================
#  Extract a KBEA payload ZIP into the install directory.
#  Called by KBEA.iss during ssInstall with -Zip -Dest.
#  Optional -LogPath receives the failure detail (Inno Exec hides
#  console output, so the setup log reads it back on error).
#  Optional -ProgressPath receives live progress lines for the
#  installer's async polling loop:
#      STATUS=RUNNING|DONE|ERROR
#      PERCENT=0..100
#      MESSAGE=<error detail when STATUS=ERROR>
#  Streams each entry in 1 MB chunks so a single large file (e.g.
#  the 190 MB portable exe) still advances the progress bar.
#  Each entry is extracted with a few retries: antivirus scanners can
#  briefly lock a freshly written DLL/EXE and cause a sharing violation.
#  ASCII-only output (no BOM -> PS 5.1 reads as ANSI).
# ============================================================
param(
    [Parameter(Mandatory=$true)][string]$Zip,
    [Parameter(Mandatory=$true)][string]$Dest,
    [string]$LogPath = '',
    [string]$ProgressPath = ''
)

$ErrorActionPreference = 'Stop'

function Write-Failure([string]$Message) {
    if (-not [string]::IsNullOrWhiteSpace($LogPath)) {
        try { Set-Content -LiteralPath $LogPath -Value $Message -Encoding UTF8 } catch { }
    }
    [Console]::Error.WriteLine("[KBEA] extract failed: $Message")
}

function Write-ProgressFile([string]$Status, [int]$Percent, [string]$Message = '') {
    if ([string]::IsNullOrWhiteSpace($ProgressPath)) { return }
    try {
        $clamped = [Math]::Max(0, [Math]::Min(100, $Percent))
        $clean = ($Message -replace "[\r\n]+", ' ').Trim()
        if ($clean.Length -gt 500) { $clean = $clean.Substring(0, 500) }
        $text = "STATUS=$Status`r`nPERCENT=$clamped`r`nMESSAGE=$clean`r`n"
        [System.IO.File]::WriteAllText($ProgressPath, $text, [System.Text.Encoding]::ASCII)
    } catch { }
}

$script:LastPercent = -1
$script:LastWriteMs = -1000
$script:ProgressClock = [System.Diagnostics.Stopwatch]::StartNew()

function Update-Progress([double]$DoneBytes, [double]$TotalBytes, [int]$DoneCount, [int]$TotalCount) {
    $pct = 0
    if ($TotalBytes -gt 0) {
        $pct = [int][Math]::Floor(($DoneBytes * 100.0) / $TotalBytes)
    } elseif ($TotalCount -gt 0) {
        $pct = [int][Math]::Floor(($DoneCount * 100.0) / $TotalCount)
    }
    # Keep running at <= 99% so 100% is only reported with STATUS=DONE.
    if ($pct -gt 99) { $pct = 99 }
    if ($pct -lt 0) { $pct = 0 }
    $now = $script:ProgressClock.ElapsedMilliseconds
    if ($pct -ne $script:LastPercent -or ($now - $script:LastWriteMs) -ge 150) {
        $script:LastPercent = $pct
        $script:LastWriteMs = $now
        Write-ProgressFile 'RUNNING' $pct ''
    }
}

try {
    Write-ProgressFile 'RUNNING' 0 ''
    if (-not (Test-Path $Zip)) { throw "payload not found: $Zip" }
    # Normalize: strip trailing slashes so the prefix guard below is exact.
    $Dest = [System.IO.Path]::GetFullPath($Dest).TrimEnd([char]'\', [char]'/' )
    New-Item -ItemType Directory -Force -Path $Dest | Out-Null

    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($Zip)
    try {
        $entries = @($archive.Entries | Where-Object { -not [string]::IsNullOrEmpty($_.Name) })
        $totalBytes = 0.0
        foreach ($e in $entries) { $totalBytes += [double]$e.Length }
        $totalCount = $entries.Count
        $doneBytes = 0.0
        $doneCount = 0
        $buffer = New-Object byte[] (1024 * 1024)

        foreach ($entry in $entries) {
            $target = [System.IO.Path]::GetFullPath([System.IO.Path]::Combine($Dest, $entry.FullName))
            # Zip-slip guard: extracted path must stay under $Dest.
            if (-not $target.StartsWith($Dest + [System.IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
                throw "unsafe entry in payload: $($entry.FullName)"
            }
            $parent = [System.IO.Path]::GetDirectoryName($target)
            if (-not (Test-Path $parent)) { New-Item -ItemType Directory -Force -Path $parent | Out-Null }

            $lastError = $null
            for ($attempt = 1; $attempt -le 4; $attempt++) {
                $attemptBytes = 0.0
                try {
                    $inStream = $entry.Open()
                    try {
                        $outStream = [System.IO.File]::Open($target, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
                        try {
                            while (($read = $inStream.Read($buffer, 0, $buffer.Length)) -gt 0) {
                                $outStream.Write($buffer, 0, $read)
                                $attemptBytes += $read
                                $doneBytes += $read
                                Update-Progress $doneBytes $totalBytes $doneCount $totalCount
                            }
                        } finally { $outStream.Dispose() }
                    } finally { $inStream.Dispose() }
                    $lastError = $null
                    break
                } catch {
                    if ($attemptBytes -gt 0) { $doneBytes -= $attemptBytes }
                    $lastError = $_
                    Start-Sleep -Milliseconds (200 * $attempt)
                }
            }
            if ($null -ne $lastError) {
                throw ("entry '{0}': {1}" -f $entry.FullName, $lastError.Exception.Message)
            }
            $doneCount++
            Update-Progress $doneBytes $totalBytes $doneCount $totalCount
        }
    } finally {
        $archive.Dispose()
    }
    Write-ProgressFile 'DONE' 100 ''
    exit 0
} catch {
    $msg = $_.Exception.Message
    Write-Failure $msg
    Write-ProgressFile 'ERROR' 100 $msg
    exit 1
}
