# Build a release zip from an already compiled artifact directory.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\package-release.ps1
param(
    [string]$ArtifactDir = "artifacts"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$exe = Join-Path $ArtifactDir "pi-web-tray.exe"
if (-not (Test-Path $exe)) { throw "Missing $exe. Run .\build.cmd first." }

$version = (Get-Item $exe).VersionInfo.ProductVersion
if ([string]::IsNullOrWhiteSpace($version)) { $version = "dev" }

# Refuse to package a stale artifact after a version-only source bump.
$projectText = [IO.File]::ReadAllText((Resolve-Path "src\PiWebTray.csproj").Path)
$projectVersion = [regex]::Match($projectText, '<Version>([^<]+)</Version>').Groups[1].Value.Trim()
if ([string]::IsNullOrWhiteSpace($projectVersion)) {
    throw "Could not read <Version> from src\PiWebTray.csproj."
}
if ($version -ne $projectVersion) {
    throw "Artifact version '$version' does not match source version '$projectVersion'. Run .\build.cmd first."
}

foreach ($culture in @("zh-Hans", "zh-Hant")) {
    $resource = Join-Path $ArtifactDir "$culture\pi-web-tray.resources.dll"
    if (-not (Test-Path $resource)) { throw "Missing culture resource: $resource" }
}

$zip = Join-Path $ArtifactDir "pi-web-tray-$version-win.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }

function Resolve-RequiredFile {
    param([string]$RelativePath)

    $artifactCandidate = Join-Path $ArtifactDir $RelativePath
    if (Test-Path -LiteralPath $artifactCandidate -PathType Leaf) {
        return (Resolve-Path -LiteralPath $artifactCandidate).Path
    }
    $rootCandidate = Join-Path $root $RelativePath
    if (Test-Path -LiteralPath $rootCandidate -PathType Leaf) {
        return (Resolve-Path -LiteralPath $rootCandidate).Path
    }
    throw "Missing required release file: $RelativePath"
}

$requiredRelativePaths = @(
    "pi-web-tray.exe",
    "pi-web-tray.exe.config",
    "README.md",
    "README.zh-CN.md",
    "CONTRIBUTING.md",
    "CODE_OF_CONDUCT.md",
    "SECURITY.md",
    "LICENSE",
    "config/pi-web-tray.ini"
)
$resolvedRequiredFiles = @{}
foreach ($relative in $requiredRelativePaths) {
    $resolvedRequiredFiles[$relative] = Resolve-RequiredFile $relative
}

$configDir = Split-Path -Parent $resolvedRequiredFiles["config/pi-web-tray.ini"]
if (-not (Test-Path -LiteralPath $configDir -PathType Container)) {
    throw "Missing required release directory: config"
}

# Include every generated culture folder (for example zh-Hans).
$resourceDirs = @(
    Get-ChildItem -Path $ArtifactDir -Directory -ErrorAction SilentlyContinue |
        Where-Object { Test-Path (Join-Path $_.FullName "pi-web-tray.resources.dll") }
)

# Record the files owned by the release. The updater uses this list to remove files
# that disappear in a later release; user settings and logs are never listed.
$manifestName = "pi-web-tray.files.txt"
$manifestPath = Join-Path $ArtifactDir $manifestName
$manifestEntries = New-Object System.Collections.Generic.List[string]
foreach ($relative in $requiredRelativePaths) {
    $manifestEntries.Add($relative)
}
foreach ($directory in $resourceDirs) {
    $manifestEntries.Add($directory.Name + "/pi-web-tray.resources.dll")
}
[IO.File]::WriteAllText($manifestPath, (($manifestEntries | Sort-Object) -join "`n") + "`n",
    (New-Object System.Text.UTF8Encoding($false)))

$files = @()
foreach ($relative in @(
    "pi-web-tray.exe",
    "pi-web-tray.exe.config",
    "README.md",
    "README.zh-CN.md",
    "CONTRIBUTING.md",
    "CODE_OF_CONDUCT.md",
    "SECURITY.md",
    "LICENSE"
)) {
    $files += $resolvedRequiredFiles[$relative]
}
$files += $configDir
$files += @($resourceDirs | Select-Object -ExpandProperty FullName)
$files += $manifestPath

Compress-Archive -Path $files -DestinationPath $zip -Force

$hashFile = "$zip.sha256"
$sha = [System.Security.Cryptography.SHA256]::Create()
try {
    $bytes = [System.IO.File]::ReadAllBytes($zip)
    $hash = ($sha.ComputeHash($bytes) | ForEach-Object { $_.ToString("x2") }) -join ""
}
finally {
    $sha.Dispose()
}
Set-Content -Path $hashFile -Value "$hash  $(Split-Path $zip -Leaf)" -Encoding ASCII
Write-Host "[ok] $zip"
Write-Host "[ok] $hashFile"
