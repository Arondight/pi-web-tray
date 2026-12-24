# Exercise build.cmd tool selection with controlled hosts and fake build tools.
# This script compiles only a tiny scratch helper; it never builds the solution.
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$sourceBuild = Join-Path $root "build.cmd"
$scratch = Join-Path ([IO.Path]::GetTempPath()) ("pi-web-tray-build-routing-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $scratch -Force | Out-Null

try {
    $csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
    if (-not (Test-Path -LiteralPath $csc -PathType Leaf)) {
        $csc = Join-Path $env:WINDIR "Microsoft.NET\Framework\v4.0.30319\csc.exe"
    }
    if (-not (Test-Path -LiteralPath $csc -PathType Leaf)) {
        throw "Build routing verification requires the .NET Framework C# compiler on Windows."
    }

    $helperSource = Join-Path $scratch "BuildHelper.cs"
    $helper = Join-Path $scratch "BuildHelper.exe"
    $source = @'
using System;
using System.IO;

internal static class BuildHelper
{
    private static int Main(string[] args)
    {
        string log = Environment.GetEnvironmentVariable("PI_WEB_TRAY_BUILD_TEST_LOG");
        string name = Path.GetFileName(Environment.GetCommandLineArgs()[0]);
        if (name.Equals("dotnet", StringComparison.OrdinalIgnoreCase)) name = "dotnet.exe";
        File.AppendAllText(log, name + " " + string.Join(" ", args) + Environment.NewLine);

        if (name.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) && args.Length > 0)
        {
            if (args[0] == "--list-sdks")
            {
                string outputFile = Environment.GetEnvironmentVariable("PI_WEB_TRAY_BUILD_TEST_OUTPUT");
                if (!string.IsNullOrEmpty(outputFile) && File.Exists(outputFile))
                    Console.Write(File.ReadAllText(outputFile));
                int hostExit;
                int.TryParse(Environment.GetEnvironmentVariable("PI_WEB_TRAY_BUILD_TEST_HOST_EXIT"), out hostExit);
                return hostExit;
            }
            if (args[0] != "build") return 2;
        }

        if (name.Equals("vswhere.exe", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine(Environment.GetEnvironmentVariable("PI_WEB_TRAY_BUILD_TEST_MSBUILD"));
            return 0;
        }

        string configuration = "Release";
        for (int i = 0; i < args.Length; i++)
        {
            const string msbuildConfiguration = "/p:Configuration=";
            if (args[i].StartsWith(msbuildConfiguration, StringComparison.OrdinalIgnoreCase))
                configuration = args[i].Substring(msbuildConfiguration.Length);
            if (args[i] == "-c" && i + 1 < args.Length) configuration = args[i + 1];
        }
        string output = Path.Combine(Directory.GetCurrentDirectory(),
            "src", "bin", configuration, "net48");
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output, "pi-web-tray.exe"), "fixture " + configuration);
        return 0;
    }
}
'@
    [IO.File]::WriteAllText($helperSource, $source, [Text.Encoding]::ASCII)
    $compilerOutput = & $csc /nologo /target:exe /platform:anycpu /out:$helper $helperSource 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Could not compile the scratch build helper:`n$compilerOutput" }

    $scenarios = @(
        @{ Name = "no host"; Host = $false; Output = ""; HostExit = 0; DotnetBuild = $false },
        @{ Name = "host failure"; Host = $true; Output = "8.0.100 [C:\fake\sdk]"; HostExit = 1; DotnetBuild = $false },
        @{ Name = "host without SDK"; Host = $true; Output = ""; HostExit = 0; DotnetBuild = $false; Debug = $true },
        @{ Name = "invalid and non-version output"; Host = $true; Output = "not-a-version`r`n8.0.universe [C:\fake\sdk]"; HostExit = 0; DotnetBuild = $false },
        @{ Name = "valid SDK"; Host = $true; Output = "8.0.100 [C:\fake\sdk]"; HostExit = 0; DotnetBuild = $true }
    )
    $environmentNames = @(
        "PATH", "ProgramFiles(x86)", "PI_WEB_TRAY_BUILD_TEST_LOG",
        "PI_WEB_TRAY_BUILD_TEST_MSBUILD",
        "PI_WEB_TRAY_BUILD_TEST_OUTPUT", "PI_WEB_TRAY_BUILD_TEST_HOST_EXIT")

    foreach ($scenario in $scenarios) {
        $caseRoot = Join-Path $scratch ($scenario.Name -replace "[^A-Za-z0-9]", "-")
        $tools = Join-Path $caseRoot "tools"
        $programFiles = Join-Path $caseRoot "Program Files (x86)"
        $installer = Join-Path $programFiles "Microsoft Visual Studio\Installer"
        New-Item -ItemType Directory -Path $tools, $installer -Force | Out-Null
        Copy-Item $sourceBuild (Join-Path $caseRoot "build.cmd") -Force
        $vswhere = Join-Path $installer "vswhere.exe"
        $msbuild = Join-Path $tools "MSBuild.exe"
        Copy-Item $helper $vswhere -Force
        Copy-Item $helper $msbuild -Force
        if ($scenario.Host) {
            Copy-Item $helper (Join-Path $tools "dotnet.exe") -Force
        }
        $outputFile = Join-Path $caseRoot "sdk-output.txt"
        $sdkOutput = [string]$scenario.Output
        if ($sdkOutput.Length -gt 0) { $sdkOutput += "`r`n" }
        [IO.File]::WriteAllText($outputFile, $sdkOutput, [Text.Encoding]::ASCII)
        $log = Join-Path $caseRoot "commands.log"
        [IO.File]::WriteAllText($log, "", [Text.Encoding]::ASCII)

        $original = @{}
        foreach ($name in $environmentNames) {
            $original[$name] = [Environment]::GetEnvironmentVariable($name, "Process")
        }
        try {
            [Environment]::SetEnvironmentVariable("PATH", "$tools;$env:SystemRoot\System32", "Process")
            [Environment]::SetEnvironmentVariable("ProgramFiles(x86)", $programFiles, "Process")
            [Environment]::SetEnvironmentVariable("PI_WEB_TRAY_BUILD_TEST_LOG", $log, "Process")
            [Environment]::SetEnvironmentVariable("PI_WEB_TRAY_BUILD_TEST_MSBUILD", $msbuild, "Process")
            [Environment]::SetEnvironmentVariable("PI_WEB_TRAY_BUILD_TEST_OUTPUT", $outputFile, "Process")
            [Environment]::SetEnvironmentVariable("PI_WEB_TRAY_BUILD_TEST_HOST_EXIT", [string]$scenario.HostExit, "Process")
            $switches = if ($scenario.Debug) { "--debug --no-pause" } else { "--no-pause" }
            $buildOutput = & $env:ComSpec /d /c "`"$caseRoot\build.cmd`" $switches" 2>&1 | Out-String
            $exitCode = $LASTEXITCODE
        }
        finally {
            foreach ($name in $environmentNames) {
                [Environment]::SetEnvironmentVariable($name, $original[$name], "Process")
            }
        }

        if ($scenario.DotnetBuild -and $exitCode -ne 0) {
            throw "$($scenario.Name) failed with exit code $exitCode`n$buildOutput"
        }
        if (-not $scenario.DotnetBuild -and $exitCode -eq 0) {
            throw "$($scenario.Name) unexpectedly built without a usable SDK.`n$buildOutput"
        }
        if ($buildOutput -match "is not recognized as an internal or external command") {
            throw "$($scenario.Name) leaked a missing-command failure:`n$buildOutput"
        }
        $commands = [IO.File]::ReadAllText($log)
        $usedDotnetBuild = $commands.Contains("dotnet.exe build")
        $usedFallback = $commands.Contains("vswhere.exe") -or $commands.Contains("MSBuild.exe")
        if ($scenario.DotnetBuild) {
            if (-not $usedDotnetBuild -or $usedFallback) {
                throw "$($scenario.Name) did not route exclusively to dotnet build:`n$commands"
            }
        }
        else {
            if ($usedDotnetBuild -or $usedFallback) {
                throw "$($scenario.Name) invoked a build tool without a usable SDK:`n$commands"
            }
            if (-not $buildOutput.Contains("A compatible .NET SDK is required")) {
                throw "$($scenario.Name) did not explain the .NET SDK requirement.`n$buildOutput"
            }
            Write-Host "[ok] $($scenario.Name)"
            continue
        }

        $configuration = if ($scenario.Debug) { "Debug" } else { "Release" }
        $artifact = Join-Path $caseRoot "artifacts\pi-web-tray.exe"
        if (-not (Test-Path -LiteralPath $artifact -PathType Leaf) -or
            [IO.File]::ReadAllText($artifact) -ne "fixture $configuration") {
            throw "$($scenario.Name) did not preserve $configuration packaging behavior."
        }
        Write-Host "[ok] $($scenario.Name)"
    }

    Write-Host "All build routing checks passed."
}
finally {
    Remove-Item $scratch -Recurse -Force -ErrorAction SilentlyContinue
}
