# Verify a packaged release zip before it is published or smoke-tested.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\verify-release.ps1 -ZipPath artifacts\pi-web-tray-0.5.5-win.zip
param(
    [Parameter(Mandatory = $true)]
    [string]$ZipPath
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

if (-not (Test-Path -LiteralPath $ZipPath -PathType Leaf)) {
    throw "Release archive not found: $ZipPath"
}
$zip = (Resolve-Path -LiteralPath $ZipPath).Path
$zipName = Split-Path $zip -Leaf

$projectText = [IO.File]::ReadAllText((Join-Path $root "src\PiWebTray.csproj"))
$projectVersion = [regex]::Match($projectText, '<Version>([^<]+)</Version>').Groups[1].Value.Trim()
if ([string]::IsNullOrWhiteSpace($projectVersion)) {
    throw "Could not read <Version> from src\PiWebTray.csproj."
}
$expectedZipName = "pi-web-tray-$projectVersion-win.zip"
if ($zipName -ne $expectedZipName) {
    throw "Release archive name '$zipName' does not match product version '$projectVersion' (expected '$expectedZipName')."
}

$hashFile = "$zip.sha256"
if (-not (Test-Path -LiteralPath $hashFile -PathType Leaf)) {
    throw "Missing checksum file: $hashFile"
}
$shaLine = (Get-Content -LiteralPath $hashFile -Raw).Trim()
if ($shaLine -notmatch '^([0-9a-fA-F]{64})[ \t]+\*?(.+)$') {
    throw "Malformed checksum file: $hashFile"
}
$expectedHash = $Matches[1].ToLowerInvariant()
$hashEntryName = $Matches[2].Trim()
if ($hashEntryName -ne $zipName) {
    throw "Checksum file names '$hashEntryName' instead of '$zipName'."
}
$actualHash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actualHash -ne $expectedHash) {
    throw "Checksum mismatch for ${zipName}: expected $expectedHash, got $actualHash."
}

$requiredEntries = @(
    "pi-web-tray.exe",
    "pi-web-tray.exe.config",
    "pi-web-tray.files.txt",
    "README.md",
    "README.zh-CN.md",
    "CONTRIBUTING.md",
    "CODE_OF_CONDUCT.md",
    "SECURITY.md",
    "LICENSE",
    "config/pi-web-tray.ini",
    "zh-Hans/pi-web-tray.resources.dll",
    "zh-Hant/pi-web-tray.resources.dll"
)
$manifestName = "pi-web-tray.files.txt"

Add-Type -AssemblyName System.IO.Compression.FileSystem
$zipEntries = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
$manifestText = $null
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    foreach ($entry in $archive.Entries) {
        $name = $entry.FullName.Replace('\', '/')
        if ($name.EndsWith('/')) { continue }
        if ([string]::IsNullOrWhiteSpace($name) -or $name.StartsWith('/') -or
            $name -match '^[A-Za-z]:' -or ($name.Split('/') -contains '..')) {
            throw "Release archive contains an unsafe entry path: $name"
        }
        if (-not $zipEntries.Add($name)) {
            throw "Release archive contains a duplicate entry: $name"
        }
    }
    if (-not $zipEntries.Contains($manifestName)) {
        throw "Release archive is missing $manifestName."
    }
    $manifestEntry = $archive.GetEntry($manifestName)
    $reader = New-Object System.IO.StreamReader($manifestEntry.Open(), [Text.Encoding]::UTF8)
    try {
        $manifestText = $reader.ReadToEnd()
    }
    finally {
        $reader.Dispose()
    }
}
finally {
    $archive.Dispose()
}

$manifestEntries = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
$manifestList = New-Object System.Collections.Generic.List[string]
foreach ($rawLine in ($manifestText -split "\r?\n")) {
    $line = $rawLine.Trim()
    if ([string]::IsNullOrEmpty($line)) { continue }
    $normalized = $line.Replace('\', '/')
    if ($normalized.StartsWith('/') -or $normalized -match '^[A-Za-z]:' -or
        ($normalized.Split('/') -contains '..')) {
        throw "Manifest contains an unsafe entry path: $line"
    }
    if (-not $manifestEntries.Add($normalized)) {
        throw "Manifest contains a duplicate entry: $line"
    }
    $manifestList.Add($normalized)
}
if ($manifestList.Count -eq 0) {
    throw "Release manifest $manifestName is empty."
}

foreach ($required in $requiredEntries) {
    if (-not $zipEntries.Contains($required)) {
        throw "Release archive is missing required entry: $required"
    }
    # The manifest cannot list itself; its presence in the archive is checked
    # above and the archive-to-manifest comparison below covers it as well.
    if ($required -ne $manifestName -and -not $manifestEntries.Contains($required)) {
        throw "Release manifest is missing required entry: $required"
    }
}
foreach ($entry in $manifestList) {
    if (-not $zipEntries.Contains($entry)) {
        throw "Release manifest lists an entry that is not in the archive: $entry"
    }
}
foreach ($entry in $zipEntries) {
    if ($entry -ieq $manifestName) { continue }
    if (-not $manifestEntries.Contains($entry)) {
        throw "Release archive contains an entry that is not listed in the manifest: $entry"
    }
}

Write-Host "[ok] Release archive checksum matches"
Write-Host "[ok] Release archive entries match manifest"
