@echo off
rem ============================================================
rem  Pi Web Tray - build script
rem
rem  Build the SDK-style projects with .NET SDK 8.0 or later and the
rem  .NET Framework 4.8 Targeting Pack. An IDE is not required.
rem  Visual Studio MSBuild without a .NET SDK is not supported.
rem  The project targets .NET Framework 4.8, so the resulting exe
rem  runs on Windows 7 SP1 and newer (with the
rem  .NET Framework 4.8 runtime installed).
rem
rem  Usage:
rem    build.cmd              Release build, pauses at the end
rem    build.cmd --debug      Debug build
rem    build.cmd --no-pause   for CI / scripts
rem
rem  NOTE: keep this file ASCII-only. cmd.exe parses batch files in
rem  the console code page; UTF-8 Chinese text breaks the parser.
rem ============================================================
setlocal
cd /d "%~dp0"

set "CONFIG=Release"
set "NO_PAUSE="
set "EXITCODE=0"
for %%a in (%*) do (
    if /i "%%~a"=="--debug" set "CONFIG=Debug"
    if /i "%%~a"=="--no-pause" set "NO_PAUSE=1"
)

rem If the build fails because pi-web-tray.exe is running from this folder, exit the
rem tray application and run the script again. The build does not terminate processes.

set "APPBIN=src\bin\%CONFIG%\net48"
if exist "%APPBIN%" (
    for /d %%d in ("%APPBIN%\*") do (
        if exist "%%~fd\pi-web-tray.resources.dll" rmdir /s /q "%%~fd"
    )
)

rem A machine can have the .NET runtime without an SDK. Locate the host first,
rem then require both a successful query and a numeric SDK version. Do not use a
rem missing-command pipeline: its exit code can hide a failed or absent dotnet.
where dotnet >nul 2>nul
if errorlevel 1 goto no_toolchain
dotnet --list-sdks >nul 2>nul
if errorlevel 1 goto no_toolchain
for /f "usebackq tokens=1" %%v in (`dotnet --list-sdks 2^>nul`) do (
    call :validate_sdk_version "%%v"
    if not errorlevel 1 goto build_dotnet
)
goto no_toolchain

:build_dotnet
dotnet build "PiWebTray.sln" -c %CONFIG% --nologo -v:minimal --no-incremental
if errorlevel 1 goto failed
goto package

:package
if not exist "%APPBIN%\pi-web-tray.exe" goto failed
if not exist artifacts mkdir artifacts
copy /y "%APPBIN%\pi-web-tray.exe" "artifacts\pi-web-tray.exe" >nul
if errorlevel 1 goto failed
if exist "%APPBIN%\pi-web-tray.exe.config" (
    copy /y "%APPBIN%\pi-web-tray.exe.config" "artifacts\pi-web-tray.exe.config" >nul
    if errorlevel 1 goto failed
)

rem Remove stale culture directories from previous builds.
if exist "artifacts" (
    for /d %%d in ("artifacts\*") do (
        if exist "%%~fd\pi-web-tray.resources.dll" rmdir /s /q "%%~fd"
    )
)

rem Localized resources live in satellite assemblies (for example zh-Hans and zh-Hant).
rem Copy every culture directory that contains resources for this executable.
for /d %%d in ("%APPBIN%\*") do (
    if exist "%%~fd\pi-web-tray.resources.dll" (
        if not exist "artifacts\%%~nxd" mkdir "artifacts\%%~nxd"
        copy /y "%%~fd\pi-web-tray.resources.dll" "artifacts\%%~nxd\" >nul
        if errorlevel 1 goto failed
    )
)

echo.
echo [ok] built: %CD%\artifacts\pi-web-tray.exe
echo checks: artifacts\pi-web-tray.exe --check
echo tests : dotnet test tests\PiWebTray.Tests\PiWebTray.Tests.csproj -c %CONFIG%
goto done

:no_toolchain
echo [x] A compatible .NET SDK is required to build these SDK-style projects.
echo     Install .NET SDK 8.0 or later with the .NET Framework 4.8 Targeting Pack.
echo     Visual Studio MSBuild without a .NET SDK is not supported.
set "EXITCODE=1"
goto done

:failed
echo.
echo [x] build failed
set "EXITCODE=1"

:done
if defined NO_PAUSE exit /b %EXITCODE%
pause
exit /b %EXITCODE%

:validate_sdk_version
rem A numeric major.minor.patch is required; optional SDK suffixes are allowed.
rem This pipeline never contains a potentially missing executable.
echo(%~1| findstr /r "^[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*[0-9A-Za-z.+_-]*$" >nul
exit /b %errorlevel%
