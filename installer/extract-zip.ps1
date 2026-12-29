# ============================================================
#  Extract a KBEA payload ZIP into the install directory.
#  Called by KBEA.iss during ssInstall with two args: -Zip -Dest.
#  Optional -LogPath receives the failure detail (Inno Exec hides
#  console output, so the setup log reads it back on error).
#  Each entry is extracted with a few retries: antivirus scanners can
#  briefly lock a freshly written DLL/EXE and cause a sharing violation.
#  ASCII-only output (no BOM -> PS 5.1 reads as ANSI).
# ============================================================
param(
    [Parameter(Mandatory=$true)][string]$Zip,
    [Parameter(Mandatory=$true)][string]$Dest,
    [string]$LogPath = ''
)

$ErrorActionPreference = 'Stop'

function Write-Failure([string]$Message) {
    if (-not [string]::IsNullOrWhiteSpace($LogPath)) {
        try { Set-Content -LiteralPath $LogPath -Value $Message -Encoding UTF8 } catch { }
    }
    [Console]::Error.WriteLine("[KBEA] extract failed: $Message")
}

try {
    if (-not (Test-Path $Zip)) { throw "payload not found: $Zip" }
    # Normalize: strip trailing slashes so the prefix guard below is exact.
    $Dest = [System.IO.Path]::GetFullPath($Dest).TrimEnd([char]'\', [char]'/' )
    New-Item -ItemType Directory -Force -Path $Dest | Out-Null

    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($Zip)
    try {
        foreach ($entry in $archive.Entries) {
            # Skip directory entries; directories are created from file paths.
            if ([string]::IsNullOrEmpty($entry.Name)) { continue }
            $target = [System.IO.Path]::GetFullPath([System.IO.Path]::Combine($Dest, $entry.FullName))
            # Zip-slip guard: extracted path must stay under $Dest.
            if (-not $target.StartsWith($Dest + [System.IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
                throw "unsafe entry in payload: $($entry.FullName)"
            }
            $parent = [System.IO.Path]::GetDirectoryName($target)
            if (-not (Test-Path $parent)) { New-Item -ItemType Directory -Force -Path $parent | Out-Null }

            $lastError = $null
            for ($attempt = 1; $attempt -le 4; $attempt++) {
                try {
                    [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target, $true)
                    $lastError = $null
                    break
                } catch {
                    $lastError = $_
                    Start-Sleep -Milliseconds (200 * $attempt)
                }
            }
            if ($null -ne $lastError) {
                throw ("entry '{0}': {1}" -f $entry.FullName, $lastError.Exception.Message)
            }
        }
    } finally {
        $archive.Dispose()
    }
    exit 0
} catch {
    Write-Failure $_.Exception.Message
    exit 1
}
