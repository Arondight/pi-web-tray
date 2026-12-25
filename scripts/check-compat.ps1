# Verify that the build still targets .NET Framework 4.8 and produces an x64
# IL-only executable for Windows 7 to 11.
# Usage: pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\check-compat.ps1
# PowerShell 7+ is required for the PE/CLR header check.
#requires -Version 7.0
param(
    [string]$ArtifactDir = "artifacts",
    [string]$ProjectPath = "src/PiWebTray.csproj",
    [string]$ManifestPath = "src/app.manifest"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

function Assert-Compatibility {
    param(
        [bool]$Condition,
        [string]$Message
    )

    if (-not $Condition) { throw $Message }
}

$project = [xml]([IO.File]::ReadAllText((Resolve-Path $ProjectPath).Path))
function Get-ProjectProperty {
    param([string]$Name)

    $definitions = @()
    foreach ($group in @($project.Project.PropertyGroup)) {
        foreach ($node in @($group.$Name)) {
            if ($null -ne $node -and "$node" -ne "") {
                $definitions += [pscustomobject]@{
                    Value = "$node"
                    GroupCondition = "$($group.Condition)"
                    PropertyCondition = "$($node.Condition)"
                }
            }
        }
    }
    if ($definitions.Count -ne 1) {
        throw "PiWebTray.csproj must define $Name exactly once (found $($definitions.Count))."
    }
    $condition = "$($definitions[0].GroupCondition) $($definitions[0].PropertyCondition)".Trim()
    if (-not [string]::IsNullOrWhiteSpace($condition)) {
        throw "PiWebTray.csproj property $Name must be unconditional."
    }
    return $definitions[0].Value
}

$targetFramework = Get-ProjectProperty "TargetFramework"
$platformTarget = Get-ProjectProperty "PlatformTarget"
$prefer32Bit = Get-ProjectProperty "Prefer32Bit"

Assert-Compatibility ($targetFramework -eq "net48") `
    "PiWebTray.csproj must target net48 (found '$targetFramework')"
Assert-Compatibility ($platformTarget -eq "x64") `
    "PiWebTray.csproj must use PlatformTarget x64 (found '$platformTarget')"
Assert-Compatibility ($prefer32Bit -eq "false") `
    "PiWebTray.csproj must set Prefer32Bit=false (found '$prefer32Bit')"

$manifest = [xml]([IO.File]::ReadAllText((Resolve-Path $ManifestPath).Path))
$manifestNs = [Xml.XmlNamespaceManager]::new($manifest.NameTable)
$manifestNs.AddNamespace("asm", "urn:schemas-microsoft-com:asm.v1")
$manifestNs.AddNamespace("asmv2", "urn:schemas-microsoft-com:asm.v2")
$manifestNs.AddNamespace("asmv3", "urn:schemas-microsoft-com:asm.v3")
$manifestNs.AddNamespace("compatibility", "urn:schemas-microsoft-com:compatibility.v1")
$manifestNs.AddNamespace("smi2005", "http://schemas.microsoft.com/SMI/2005/WindowsSettings")
$supportedOs = @{
    "Windows 7"     = "35138b9a-5d96-4fbd-8e2d-a2440225f93a"
    "Windows 8.1"   = "1f676c76-80e1-4239-95bb-83d0f6d0da78"
    "Windows 10/11" = "8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a"
}
foreach ($entry in $supportedOs.GetEnumerator()) {
    $id = "{" + $entry.Value + "}"
    $node = $manifest.SelectSingleNode(
        "/asm:assembly/compatibility:compatibility/compatibility:application/" +
        "compatibility:supportedOS[@Id='$id']", $manifestNs)
    Assert-Compatibility ($null -ne $node) `
        "app.manifest is missing the $($entry.Key) supportedOS entry"
}
$executionLevel = $manifest.SelectSingleNode(
    "/asm:assembly/asmv2:trustInfo/asmv2:security/asmv3:requestedPrivileges/" +
    "asmv3:requestedExecutionLevel[@level='asInvoker']", $manifestNs)
Assert-Compatibility ($null -ne $executionLevel) `
    "app.manifest must request asInvoker"
$dpiAware = $manifest.SelectSingleNode(
    "/asm:assembly/asmv3:application/asmv3:windowsSettings/" +
    "smi2005:dpiAware[normalize-space(.)='true']", $manifestNs)
Assert-Compatibility ($null -ne $dpiAware) `
    "app.manifest must request system DPI awareness"
$commonControls = $manifest.SelectSingleNode(
    "/asm:assembly/asm:dependency/asm:dependentAssembly/" +
    "asm:assemblyIdentity[@name='Microsoft.Windows.Common-Controls' and @version='6.0.0.0']",
    $manifestNs)
Assert-Compatibility ($null -ne $commonControls) `
    "app.manifest must reference Common Controls 6.0"

$exe = Join-Path $ArtifactDir "pi-web-tray.exe"
Assert-Compatibility (Test-Path -LiteralPath $exe -PathType Leaf) `
    "Missing $exe. Run .\build.cmd first."

$configPath = Join-Path $ArtifactDir "pi-web-tray.exe.config"
Assert-Compatibility (Test-Path -LiteralPath $configPath -PathType Leaf) "Missing $configPath"
$config = [xml]([IO.File]::ReadAllText((Resolve-Path $configPath).Path))
$runtime = $config.SelectSingleNode(
    "/configuration/startup/supportedRuntime[@sku='.NETFramework,Version=v4.8']")
Assert-Compatibility ($null -ne $runtime) `
    "pi-web-tray.exe.config does not select .NET Framework 4.8"

foreach ($culture in @("zh-Hans", "zh-Hant")) {
    $resource = Join-Path $ArtifactDir "$culture\pi-web-tray.resources.dll"
    Assert-Compatibility (Test-Path -LiteralPath $resource -PathType Leaf) `
        "Missing satellite resource: $resource"
}

# Inspect the CLR header. An x64 IL-only image has ILONLY set and neither
# 32BITREQ nor 32BITPREF. The PE machine is AMD64 for x64 images.
if ($PSVersionTable.PSEdition -eq "Core") {
    Add-Type -AssemblyName System.Reflection.Metadata
    $stream = [IO.File]::OpenRead((Resolve-Path $exe).Path)
    try {
        $reader = [System.Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            $headers = $reader.PEHeaders
            Assert-Compatibility ($headers.CoffHeader.Machine -eq `
                [System.Reflection.PortableExecutable.Machine]::Amd64) `
                "pi-web-tray.exe is not a PE32+/x64 image"

            $corHeader = $headers.CorHeader
            Assert-Compatibility ($null -ne $corHeader) `
                "pi-web-tray.exe has no CLR header"

            $flags = [int]$corHeader.Flags
            Assert-Compatibility (($flags -band 0x1) -ne 0) `
                "pi-web-tray.exe is not IL-only"
            Assert-Compatibility (($flags -band 0x2) -eq 0) `
                "pi-web-tray.exe requests 32-bit execution (32BITREQ)"
            Assert-Compatibility (($flags -band 0x20000) -eq 0) `
                "pi-web-tray.exe prefers 32-bit execution (32BITPREF)"
        }
        finally {
            $reader.Dispose()
        }
    }
    finally {
        $stream.Dispose()
    }
}
else {
    throw "PowerShell 7 or later is required to verify the PE/CLR header. Run this script with pwsh."
}

Write-Host "[ok] target framework net48"
Write-Host "[ok] x64 IL-only executable"
Write-Host "[ok] Windows 7 to 11 manifest"
Write-Host "[ok] .NET Framework 4.8 runtime configuration"
Write-Host "[ok] zh-Hans and zh-Hant satellite resources"
