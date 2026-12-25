# Pi Web Tray - smoke tests used by CI and by contributors before a release.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\verify.ps1
#        powershell ... -File .\scripts\verify.ps1 -ExePath .\artifacts\pi-web-tray.exe
param(
    [string]$ExePath = "artifacts\pi-web-tray.exe",
    [switch]$RequireNodeFixture
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

if (-not (Test-Path $ExePath)) {
    throw "Executable not found: $ExePath. Run .\build.cmd first."
}
$exe = (Resolve-Path $ExePath).Path

# Refuse to smoke-test an old binary left in artifacts/ after a source bump.
$projectText = [IO.File]::ReadAllText((Join-Path $root "src\PiWebTray.csproj"))
$projectVersion = [regex]::Match($projectText, '<Version>([^<]+)</Version>').Groups[1].Value.Trim()
$exeVersion = (Get-Item $exe).VersionInfo.ProductVersion.Trim()
if ([string]::IsNullOrWhiteSpace($projectVersion) -or $exeVersion -ne $projectVersion) {
    throw "Executable version '$exeVersion' does not match source version '$projectVersion'. Rebuild with .\build.cmd."
}

# GitHub Actions runs Windows tests with an elevated token. The tray refuses an
# elevated start from a user-writable directory, so run the smoke tests from a
# protected copy instead of weakening that check. The copy keeps the artifact and
# the packaged zip path usable from any directory.
$verifyRoot = $null
$principal = New-Object Security.Principal.WindowsPrincipal(
    [Security.Principal.WindowsIdentity]::GetCurrent())
if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $programFiles = [Environment]::GetFolderPath('ProgramFiles')
    if ([string]::IsNullOrEmpty($programFiles)) {
        throw "Program Files is not available for an elevated smoke test."
    }
    $verifyRoot = Join-Path $programFiles ("PiWebTrayVerify-" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $verifyRoot -Force | Out-Null
    $sourceDir = Split-Path -Parent $exe
    Copy-Item $exe (Join-Path $verifyRoot "pi-web-tray.exe") -Force
    $config = Join-Path $sourceDir "pi-web-tray.exe.config"
    if (Test-Path $config) { Copy-Item $config (Join-Path $verifyRoot "pi-web-tray.exe.config") -Force }
    foreach ($culture in @("zh-Hans", "zh-Hant")) {
        $cultureDir = Join-Path $sourceDir $culture
        if (Test-Path $cultureDir) {
            Copy-Item $cultureDir (Join-Path $verifyRoot $culture) -Recurse -Force
        }
    }

    # Match the production ACL repair: elevated tests must be owner-protected too.
    $systemSid = "S-1-5-18"
    $administratorsSid = "S-1-5-32-544"
    $usersSid = "S-1-5-32-545"
    & icacls $verifyRoot /setowner "*$administratorsSid" /t /l | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not set the smoke-test directory owner." }
    & icacls $verifyRoot /reset | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not reset the smoke-test directory ACL." }
    & icacls $verifyRoot /inheritance:r /grant:r `
        "*${systemSid}:(OI)(CI)F" "*${administratorsSid}:(OI)(CI)F" "*${usersSid}:(OI)(CI)RX" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not protect the smoke-test directory ACL." }
    & icacls (Join-Path $verifyRoot "*") /reset /t /l | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not protect the smoke-test files." }
    $exe = Join-Path $verifyRoot "pi-web-tray.exe"
}

# The tray is a WinExe, so PowerShell does not wait for it and $LASTEXITCODE stays unset.
# Start-Process -Wait gives us a reliable exit code and captured output.
function Invoke-Exe {
    param([string[]]$Arguments)

    $stdout = [IO.Path]::GetTempFileName()
    $stderr = [IO.Path]::GetTempFileName()
    try {
        $process = Start-Process -FilePath $exe -ArgumentList $Arguments -NoNewWindow -Wait -PassThru `
            -RedirectStandardOutput $stdout -RedirectStandardError $stderr

        $out = ""
        if (Test-Path $stdout) { $out += (Get-Content $stdout -Raw -ErrorAction SilentlyContinue) }
        if (Test-Path $stderr) { $out += (Get-Content $stderr -Raw -ErrorAction SilentlyContinue) }

        return [pscustomobject]@{
            ExitCode = $process.ExitCode
            Output   = $out
        }
    }
    finally {
        Remove-Item $stdout, $stderr -Force -ErrorAction SilentlyContinue
    }
}

function Invoke-Checked {
    param(
        [string]$Name,
        [string[]]$Arguments,
        [int[]]$AllowedExitCodes = @(0)
    )

    $result = Invoke-Exe -Arguments $Arguments
    if ($AllowedExitCodes -notcontains $result.ExitCode) {
        throw "$Name failed with exit code $($result.ExitCode)`n$($result.Output)"
    }
    Write-Host "[ok] $Name"
    return $result.Output
}

function Get-RealNodeFixtureCandidate {
    $command = Get-Command node.exe -CommandType Application -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($null -eq $command) { return $null }

    $versionText = ""
    $exitCode = -1
    try {
        $versionText = (& $command.Path --version 2>$null | Select-Object -Last 1).ToString().Trim()
        $exitCode = $LASTEXITCODE
    }
    catch {
        $versionText = $_.Exception.Message
    }

    $parsedVersion = $null
    $versionOk = $exitCode -eq 0 -and $versionText.StartsWith("v") -and
        [Version]::TryParse($versionText.Substring(1), [ref]$parsedVersion) -and
        $parsedVersion -ge [Version]"22.19.0"
    return [pscustomobject]@{
        Path = $command.Path
        VersionText = $versionText
        Available = $versionOk
    }
}

function Register-FixtureProcessExit {
    param(
        [Diagnostics.Process]$Process,
        [string]$SourceIdentifier
    )

    $Process.EnableRaisingEvents = $true
    Register-ObjectEvent -InputObject $Process -EventName Exited -SourceIdentifier $SourceIdentifier | Out-Null
    $script:fixtureEventIds += $SourceIdentifier
}

function New-FixtureFileWatch {
    param([string]$Filter)

    $identifier = "PiWebTrayFixture_" + [Guid]::NewGuid().ToString("N")
    $createdId = $identifier + "_Created"
    $watcher = [IO.FileSystemWatcher]::new($testHome, $Filter)
    $watcher.NotifyFilter = [IO.NotifyFilters]::FileName
    Register-ObjectEvent -InputObject $watcher -EventName Created -SourceIdentifier $createdId | Out-Null
    $watcher.EnableRaisingEvents = $true
    $script:fixtureWatchers += $watcher
    $script:fixtureEventIds += $createdId
    return $createdId
}

function Wait-SourceEvent {
    param(
        [string]$SourceIdentifiers,
        [int]$TimeoutSeconds,
        [string]$Description
    )

    $raised = Wait-Event -SourceIdentifier $SourceIdentifiers -Timeout $TimeoutSeconds
    if ($null -eq $raised) {
        throw "Timed out waiting for $Description after $TimeoutSeconds seconds."
    }
    return $raised
}

function Wait-ListenerReady {
    param([string]$WatchId)

    try {
        $raised = Wait-SourceEvent -SourceIdentifiers $WatchId `
            -TimeoutSeconds 60 -Description "the real Node listener"
    }
    catch {
        if ($script:fixtureTrayStarted -and $script:fixtureTray.HasExited) {
            throw "The fixture tray exited with code $($script:fixtureTray.ExitCode) before the listener was ready."
        }
        throw
    }
    $readyPath = $raised.SourceEventArgs.FullPath
    if (-not (Test-Path -LiteralPath $readyPath -PathType Leaf)) {
        throw "The listener ready event did not leave a readable file: $readyPath"
    }
    return [IO.File]::ReadAllText($readyPath) | ConvertFrom-Json
}

function Get-ListenerSnapshot {
    param($Identity)

    if ([int]$Identity.port -ne [int]$testPort) {
        throw "The fixture listener used port $($Identity.port) instead of $testPort."
    }
    if (-not [string]::Equals([IO.Path]::GetFullPath($Identity.scriptPath), $fakeScript,
            [StringComparison]::OrdinalIgnoreCase)) {
        throw "Unexpected fixture script identity: $($Identity.scriptPath)"
    }
    if (-not [string]::Equals([IO.Path]::GetFullPath($Identity.nodePath), $fixtureNode,
            [StringComparison]::OrdinalIgnoreCase)) {
        throw "Unexpected fixture Node identity: $($Identity.nodePath)"
    }

    $listenerPid = [int]$Identity.pid
    $cim = Get-CimInstance -ClassName Win32_Process -Filter "ProcessId = $listenerPid" -ErrorAction Stop
    if ($null -eq $cim) { throw "Fixture listener process $listenerPid is not running." }
    if (-not [string]::Equals([IO.Path]::GetFullPath($cim.ExecutablePath), $fixtureNode,
            [StringComparison]::OrdinalIgnoreCase)) {
        throw "The listener is not running the isolated Node copy: $($cim.ExecutablePath)"
    }
    $scriptPattern = '(^|\s)"?' + [regex]::Escape($fakeScript) + '"?(\s|$)'
    if ([string]$cim.CommandLine -notmatch $scriptPattern) {
        throw "The listener command line does not contain the expected script: $($cim.CommandLine)"
    }

    $response = Invoke-WebRequest -Uri "http://127.0.0.1:$testPort/" -UseBasicParsing -TimeoutSec 10
    if ($response.StatusCode -ne 200 -or $response.Content -notmatch "pi-web fixture $($Identity.instanceId)") {
        throw "The real Node listener did not return its Pi Web marker."
    }

    return [pscustomobject]@{
        InstanceId = [string]$Identity.instanceId
        ProcessId = $listenerPid
        CreatedUtc = $cim.CreationDate.ToUniversalTime().ToString("o")
    }
}

function Assert-PortClosed {
    $probe = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, [int]$testPort)
    try {
        $probe.Start()
        Write-Host "[ok] fixture port $testPort is closed"
    }
    catch {
        throw "Fixture port $testPort is still listening: $($_.Exception.Message)"
    }
    finally {
        $probe.Stop()
    }
}

function Assert-FixtureLogs {
    if (-not (Test-Path -LiteralPath $npmLog -PathType Leaf)) {
        throw "The controlled npm fixture did not record its probe commands."
    }
    $seenVersion = $false
    $seenPrefix = $false
    $allowed = @("--version", "prefix -g", "config get registry")
    foreach ($line in [IO.File]::ReadAllLines($npmLog)) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        $entry = $line | ConvertFrom-Json
        $arguments = (@($entry.args) -join " ")
        if ($allowed -notcontains $arguments) {
            throw "The tray attempted an npm install or mutation in the fixture: $arguments"
        }
        if ($arguments -eq "--version") { $seenVersion = $true }
        if ($arguments -eq "prefix -g") { $seenPrefix = $true }
    }
    if (-not $seenVersion -or -not $seenPrefix) {
        throw "The fixture did not exercise both npm version and global-prefix probes."
    }

    if (Test-Path -LiteralPath $piWebLog -PathType Leaf) {
        foreach ($line in [IO.File]::ReadAllLines($piWebLog)) {
            if ([string]::IsNullOrWhiteSpace($line)) { continue }
            $entry = $line | ConvertFrom-Json
            if ($entry.action -eq "error") {
                throw "The fake Pi Web process recorded an error: $($entry.message)"
            }
        }
    }
    Write-Host "[ok] no npm install or mutation was attempted"
}

function Invoke-RealNodeFixture {
    param($NodeInfo)

    $fixtureParent = if ($verifyRoot) { $programFiles } else { $env:TEMP }
    $script:fixtureRoot = Join-Path $fixtureParent ("PiWebTrayNodeFixture-" + [Guid]::NewGuid().ToString("N"))
    $nodeDir = Join-Path $script:fixtureRoot "node"
    $script:fixtureNode = Join-Path $nodeDir "node.exe"
    $npmBin = Join-Path $nodeDir "node_modules\npm\bin"
    $packageDir = Join-Path $script:fixtureRoot "prefix\node_modules\@agegr\pi-web"
    $script:fakeScript = Join-Path $packageDir "bin\pi-web.js"
    $script:npmLog = Join-Path $testHome "fixture-npm-commands.jsonl"
    $script:piWebLog = Join-Path $testHome "fixture-pi-web-commands.jsonl"
    $prefix = Join-Path $script:fixtureRoot "prefix"
    $testDataHome = Join-Path $testHome ("pi-web-tray." + $testInstance.ToLowerInvariant())
    New-Item -ItemType Directory -Path $npmBin, (Join-Path $packageDir "bin"), $testDataHome -Force | Out-Null
    Copy-Item $NodeInfo.Path $script:fixtureNode -Force
    Copy-Item (Join-Path $PSScriptRoot "fixtures\fake-npm-cli.js") (Join-Path $npmBin "npm-cli.js") -Force
    Copy-Item (Join-Path $PSScriptRoot "fixtures\fake-pi-web.js") $script:fakeScript -Force
    Copy-Item (Join-Path $PSScriptRoot "fixtures\fake-pi-web-package.json") `
        (Join-Path $packageDir "package.json") -Force

    $fixtureConfig = @{
        prefix = $prefix
        registry = "https://registry.npmjs.invalid/"
        npmLog = $script:npmLog
        piWebLog = $script:piWebLog
        stateDir = $testHome
        stagingDir = Join-Path $testHome "fixture-state-staging"
    }
    $utf8 = New-Object Text.UTF8Encoding($false)
    [IO.File]::WriteAllText((Join-Path $script:fixtureRoot "fixture.json"),
        ($fixtureConfig | ConvertTo-Json), $utf8)
    $ini = @"
Port=$testPort
NodePath="$script:fixtureNode"
AutoInstall=0
AutoRestart=0
AutoCheckUpdates=0
InstallPi=0
InstallTag=latest
NetworkAccess=0
Language=en
"@
    [IO.File]::WriteAllText((Join-Path $testDataHome "pi-web-tray.ini"), $ini, $utf8)

    if ($verifyRoot) {
        # An elevated tray may execute Node and Pi Web only from a protected install.
        # Keep mutable logs/events outside this tree and protect every copied file.
        & icacls $script:fixtureRoot /setowner "*$administratorsSid" /t /l | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Could not set the Node fixture directory owner." }
        & icacls $script:fixtureRoot /reset | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Could not reset the Node fixture ACL." }
        & icacls $script:fixtureRoot /inheritance:r /grant:r `
            "*${systemSid}:(OI)(CI)F" "*${administratorsSid}:(OI)(CI)F" "*${usersSid}:(OI)(CI)RX" | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Could not protect the Node fixture directory ACL." }
        & icacls (Join-Path $script:fixtureRoot "*") /reset /t /l | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Could not protect the Node fixture files." }
    }

    # Test hooks and Node injection options must not make the positive fixture vacuous.
    Remove-Item Env:\PI_WEB_TRAY_NO_NODE, Env:\PI_WEB_TRAY_NO_PIWEB, Env:\PI_WEB_TRAY_NO_PICLI, `
        Env:\NODE_OPTIONS -ErrorAction SilentlyContinue
    $probe = & $script:fixtureNode $script:fakeScript --version 2>&1
    if ($LASTEXITCODE -ne 0 -or "$probe".Trim() -ne "1.0.0") {
        throw "The copied real Node executable could not run the fake Pi Web probe: $probe"
    }

    $check = Invoke-Checked "real Node fixture environment check" @("--check") @(0)
    if ($check.IndexOf($script:fixtureNode, [StringComparison]::OrdinalIgnoreCase) -lt 0 -or
        $check.IndexOf($NodeInfo.VersionText, [StringComparison]::OrdinalIgnoreCase) -lt 0 -or
        $check.IndexOf($script:fakeScript, [StringComparison]::OrdinalIgnoreCase) -lt 0 -or
        $check -match "PI_WEB_TRAY_NO_NODE") {
        throw "The fixture check did not prove use of the isolated real Node and fake Pi Web:`n$check"
    }

    $startInfo = New-Object Diagnostics.ProcessStartInfo
    $startInfo.FileName = $exe
    $startInfo.Arguments = "--start-no-open"
    $startInfo.WorkingDirectory = $root
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $script:fixtureTray = New-Object Diagnostics.Process
    $script:fixtureTray.StartInfo = $startInfo
    $script:fixtureProcessObjects += $script:fixtureTray
    $trayExitId = "PiWebTrayFixtureTray_" + [Guid]::NewGuid().ToString("N")
    Register-FixtureProcessExit -Process $script:fixtureTray -SourceIdentifier $trayExitId
    $readyWatch = New-FixtureFileWatch "listener-*.ready"
    if (-not $script:fixtureTray.Start()) { throw "Could not start the fixture tray." }
    $script:fixtureTrayStarted = $true
    $firstIdentity = Wait-ListenerReady -WatchId $readyWatch
    $first = Get-ListenerSnapshot $firstIdentity

    $firstNode = [Diagnostics.Process]::GetProcessById($first.ProcessId)
    $script:fixtureProcessObjects += $firstNode
    $firstNodeExitId = "PiWebTrayFixtureNode_" + [Guid]::NewGuid().ToString("N")
    Register-FixtureProcessExit -Process $firstNode -SourceIdentifier $firstNodeExitId
    $runningCheck = Invoke-Checked "real Node fixture running check" @("--check") @(0)
    if ($runningCheck.IndexOf($script:fixtureNode, [StringComparison]::OrdinalIgnoreCase) -lt 0) {
        throw "The running fixture check did not use the isolated Node copy.`n$runningCheck"
    }
    $status = & $script:fixtureNode $script:fakeScript status --port $testPort 2>&1
    if ($LASTEXITCODE -ne 0 -or ($status | ConvertFrom-Json).instanceId -ne $first.InstanceId) {
        throw "The fake Pi Web status probe failed: $status"
    }

    # The listener can be ready while the tray is still in Starting. That documented
    # stop path kills the tracked child instead of invoking the script's clean-stop
    # command, so assert the observable process/port result rather than an internal phase.
    Invoke-Checked "real Node fixture stop" @("--stop") | Out-Null
    Wait-SourceEvent -SourceIdentifiers $firstNodeExitId -TimeoutSeconds 20 `
        -Description "the first Node process exit" | Out-Null
    Assert-PortClosed

    $restartWatch = New-FixtureFileWatch "listener-*.ready"
    Invoke-Checked "real Node fixture restart" @("--start-no-open") | Out-Null
    $secondIdentity = Wait-ListenerReady -WatchId $restartWatch
    $second = Get-ListenerSnapshot $secondIdentity
    if ($second.InstanceId -eq $first.InstanceId -or
        ($second.ProcessId -eq $first.ProcessId -and $second.CreatedUtc -eq $first.CreatedUtc)) {
        throw "Restart did not produce a new real Node listener identity."
    }
    Write-Host "[ok] restart produced a new listener identity"

    $secondNode = [Diagnostics.Process]::GetProcessById($second.ProcessId)
    $script:fixtureProcessObjects += $secondNode
    $secondNodeExitId = "PiWebTrayFixtureNode_" + [Guid]::NewGuid().ToString("N")
    Register-FixtureProcessExit -Process $secondNode -SourceIdentifier $secondNodeExitId
    Invoke-Checked "real Node fixture quit" @("--quit") | Out-Null
    Wait-SourceEvent -SourceIdentifiers $secondNodeExitId -TimeoutSeconds 20 `
        -Description "the second Node process exit" | Out-Null
    Wait-SourceEvent -SourceIdentifiers $trayExitId -TimeoutSeconds 20 `
        -Description "the fixture tray exit" | Out-Null
    if (-not $script:fixtureTray.HasExited -or -not $secondNode.HasExited) {
        throw "Quit returned before the fixture tray and Node listener exited."
    }
    Assert-PortClosed
    Assert-FixtureLogs
}

# Keep smoke tests away from the developer's real configuration, logs and port.
$originalHome = $env:PI_WEB_TRAY_HOME
$originalInstance = $env:PI_WEB_TRAY_INSTANCE
$originalPort = $env:PI_WEB_TRAY_PORT
$originalNoNode = $env:PI_WEB_TRAY_NO_NODE
$originalNoPiWeb = $env:PI_WEB_TRAY_NO_PIWEB
$originalNoPiCli = $env:PI_WEB_TRAY_NO_PICLI
$originalNodeOptions = $env:NODE_OPTIONS
$fixtureRoot = $null
$fixtureNode = $null
$fakeScript = $null
$npmLog = $null
$piWebLog = $null
$fixtureTray = $null
$fixtureTrayStarted = $false
$fixtureEventIds = @()
$fixtureWatchers = @()
$fixtureProcessObjects = @()
$testHome = Join-Path $env:TEMP ("pi-web-tray-verify-" + [Guid]::NewGuid().ToString("N"))
$testInstance = "Verify" + [Guid]::NewGuid().ToString("N").Substring(0, 8)
New-Item -ItemType Directory -Path $testHome -Force | Out-Null
$listener = New-Object Net.Sockets.TcpListener([Net.IPAddress]::Loopback, 0)
$listener.Start()
$testPort = ([Net.IPEndPoint]$listener.LocalEndpoint).Port
$listener.Stop()
$env:PI_WEB_TRAY_HOME = $testHome
$env:PI_WEB_TRAY_INSTANCE = $testInstance
$env:PI_WEB_TRAY_PORT = "$testPort"

try {

$version = Invoke-Checked "version" @("--version")
if ($version -notmatch "Pi Web Tray") { throw "Unexpected version output: $version" }

$help = Invoke-Checked "help" @("--help")
$helpOptions = @(
    "--autostart", "--tray-only", "--start-no-open", "--stop", "--quit", "--check",
    "--install", "--dry-run", "--diag", "--lang-check", "--make-ico", "--help", "--version"
)
foreach ($option in $helpOptions) {
    if ($help -notmatch [regex]::Escape($option)) {
        throw "Help output is missing expected option: $option"
    }
}

# --check: 0 = ready, 1 = Node/npm/pi-web missing (expected on a clean CI runner)
Invoke-Checked "environment check" @("--check") @(0, 1) | Out-Null
# 0 = command printed, 2 = Node/npm missing (the dry run still reports the environment)
Invoke-Checked "install command assembly" @("--install", "--dry-run") @(0, 2) | Out-Null
Invoke-Checked "UI string completeness" @("--lang-check") | Out-Null
Invoke-Checked "unknown argument rejection" @("--bogus") @(2) | Out-Null
Invoke-Checked "read-only unknown argument rejection" @("--help", "--bogus") @(2) | Out-Null
Invoke-Checked "dry-run validation" @("--dry-run") @(2) | Out-Null
Invoke-Checked "conflicting actions" @("--check", "--install") @(2) | Out-Null

$originalLang = $env:PI_WEB_TRAY_LANG
try {
    $env:PI_WEB_TRAY_LANG = "en"
    Invoke-Checked "environment check (en)" @("--check") @(0, 1) | Out-Null
    $env:PI_WEB_TRAY_LANG = "zh"
    Invoke-Checked "environment check (zh)" @("--check") @(0, 1) | Out-Null
    $env:PI_WEB_TRAY_LANG = "zh-Hant"
    Invoke-Checked "environment check (zh-Hant)" @("--check") @(0, 1) | Out-Null
}
finally {
    if ($null -eq $originalLang) { Remove-Item Env:\PI_WEB_TRAY_LANG -ErrorAction SilentlyContinue }
    else { $env:PI_WEB_TRAY_LANG = $originalLang }
}

$nodeCandidate = Get-RealNodeFixtureCandidate
if ($null -eq $nodeCandidate -or -not $nodeCandidate.Available) {
    $detail = if ($null -eq $nodeCandidate) { "Node.js was not found on PATH" }
        else { "found '$($nodeCandidate.VersionText)' at $($nodeCandidate.Path)" }
    if ($RequireNodeFixture) {
        throw "The required real Node fixture needs Node.js 22.19.0 or newer; $detail."
    }
    Write-Host "[skip] real Node fixture requires Node.js 22.19.0 or newer; $detail."
}
else {
    Invoke-RealNodeFixture -NodeInfo $nodeCandidate
    Write-Host "[ok] real Node start, check, stop, restart and quit fixture"
}

Write-Host ""
Write-Host "All smoke tests passed."
}
finally {
    if ($fixtureTrayStarted -and $null -ne $fixtureTray -and -not $fixtureTray.HasExited) {
        try {
            Invoke-Exe -Arguments @("--quit") | Out-Null
        }
        catch {
            Write-Warning "Fixture tray quit during cleanup failed: $($_.Exception.Message)"
        }
        if (-not $fixtureTray.HasExited) {
            try {
                Stop-Process -Id $fixtureTray.Id -Force -ErrorAction Stop
                $fixtureTray.WaitForExit(5000) | Out-Null
            }
            catch {
                Write-Warning "Fixture tray cleanup failed: $($_.Exception.Message)"
            }
        }
    }
    if ($fixtureNode) {
        try {
            $remainingNodes = Get-CimInstance -ClassName Win32_Process -Filter "Name = 'node.exe'" -ErrorAction Stop
            foreach ($node in $remainingNodes) {
                if ($node.ExecutablePath -and [string]::Equals([IO.Path]::GetFullPath($node.ExecutablePath),
                        $fixtureNode, [StringComparison]::OrdinalIgnoreCase)) {
                    $remaining = Get-Process -Id $node.ProcessId -ErrorAction SilentlyContinue
                    if ($remaining -and -not $remaining.HasExited) {
                        Stop-Process -Id $node.ProcessId -Force -ErrorAction Stop
                        $remaining.WaitForExit(5000) | Out-Null
                    }
                }
            }
        }
        catch {
            Write-Warning "Fixture Node cleanup failed: $($_.Exception.Message)"
        }
    }
    foreach ($identifier in $fixtureEventIds) {
        Unregister-Event -SourceIdentifier $identifier -ErrorAction SilentlyContinue
        Remove-Event -SourceIdentifier $identifier -ErrorAction SilentlyContinue
    }
    foreach ($watcher in $fixtureWatchers) { $watcher.Dispose() }
    foreach ($process in $fixtureProcessObjects) { $process.Dispose() }

    if ($null -eq $originalHome) { Remove-Item Env:\PI_WEB_TRAY_HOME -ErrorAction SilentlyContinue }
    else { $env:PI_WEB_TRAY_HOME = $originalHome }
    if ($null -eq $originalInstance) { Remove-Item Env:\PI_WEB_TRAY_INSTANCE -ErrorAction SilentlyContinue }
    else { $env:PI_WEB_TRAY_INSTANCE = $originalInstance }
    if ($null -eq $originalPort) { Remove-Item Env:\PI_WEB_TRAY_PORT -ErrorAction SilentlyContinue }
    else { $env:PI_WEB_TRAY_PORT = $originalPort }
    if ($null -eq $originalNoNode) { Remove-Item Env:\PI_WEB_TRAY_NO_NODE -ErrorAction SilentlyContinue }
    else { $env:PI_WEB_TRAY_NO_NODE = $originalNoNode }
    if ($null -eq $originalNoPiWeb) { Remove-Item Env:\PI_WEB_TRAY_NO_PIWEB -ErrorAction SilentlyContinue }
    else { $env:PI_WEB_TRAY_NO_PIWEB = $originalNoPiWeb }
    if ($null -eq $originalNoPiCli) { Remove-Item Env:\PI_WEB_TRAY_NO_PICLI -ErrorAction SilentlyContinue }
    else { $env:PI_WEB_TRAY_NO_PICLI = $originalNoPiCli }
    if ($null -eq $originalNodeOptions) { Remove-Item Env:\NODE_OPTIONS -ErrorAction SilentlyContinue }
    else { $env:NODE_OPTIONS = $originalNodeOptions }
    if ($fixtureRoot) { Remove-Item $fixtureRoot -Recurse -Force -ErrorAction SilentlyContinue }
    Remove-Item $testHome -Recurse -Force -ErrorAction SilentlyContinue
    if ($verifyRoot) {
        Remove-Item $verifyRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
