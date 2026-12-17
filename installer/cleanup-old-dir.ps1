param(
    [Parameter(Mandatory=$true)][string]$OldDir,
    [Parameter(Mandatory=$true)][string]$Manifest
)

$ErrorActionPreference = 'Stop'

# Safety: never touch these user-data names even if they appear in a manifest.
# Everything else is removed ONLY if listed in the program manifest.
$DataWhitelist = @(
    'workspaces.json', 'profile.json', 'metadata-jobs.db',
    'service-status.json', 'about-stars.json'
)
$DataDirWhitelist = @(
    'teams', 'remote-spaces', 'plugins', 'models',
    'TeamIndex', 'TeamSpaces'
)

if (-not (Test-Path -LiteralPath $OldDir)) {
    Write-Output "old dir missing: $OldDir"
    exit 0
}
if (-not (Test-Path -LiteralPath $Manifest)) {
    Write-Output "manifest missing: $Manifest"
    exit 2
}

$base = [IO.Path]::GetFullPath($OldDir).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
if ($base.Length -lt 4) { Write-Output "refusing short path: $base"; exit 3 }

$relLines = Get-Content -LiteralPath $Manifest -Encoding UTF8 | Where-Object { $_.Trim() -ne '' }
$removed = 0
$skipped = 0

function Test-DataPath([string]$Rel) {
    $norm = $Rel -replace '/', '\'
    $first = ($norm -split '\\')[0]
    $leaf = [IO.Path]::GetFileName($norm)
    if ($DataDirWhitelist -contains $first) { return $true }
    if ($DataWhitelist -contains $leaf) { return $true }
    return $false
}

foreach ($rel in $relLines) {
    $rel = $rel.Trim()
    if (Test-DataPath $rel) { $skipped++; continue }
    $target = [IO.Path]::GetFullPath((Join-Path $base $rel))
    # zip-slip guard: target must stay under base
    if (-not $target.StartsWith($base + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        Write-Output "skip unsafe entry: $rel"
        $skipped++
        continue
    }
    if (Test-Path -LiteralPath $target -PathType Leaf) {
        try { Remove-Item -LiteralPath $target -Force; $removed++ } catch { Write-Output "skip locked file: $rel" }
    }
}

# Remove empty directories left behind (deepest first), but never the base dir
# itself, since user data may still live in it.
Get-ChildItem -LiteralPath $base -Recurse -Directory -Force |
    Sort-Object { $_.FullName.Length } -Descending |
    ForEach-Object {
        $d = $_.FullName
        if ($d -eq $base) { return }
        if (@(Get-ChildItem -LiteralPath $d -Force -ErrorAction SilentlyContinue).Count -eq 0) {
            try { Remove-Item -LiteralPath $d -Force } catch { }
        }
    }

Write-Output "cleanup done: removed=$removed skipped=$skipped base=$base"
exit 0
