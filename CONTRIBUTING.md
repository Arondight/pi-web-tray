# Contributing to Pi Web Tray

Thanks for taking the time to contribute. This project is a Windows tray application with no bundled third-party runtime libraries; the goal is to keep it easy to build, easy to audit and compatible with **Windows 7 to 11** (with .NET Framework 4.8 installed).

## Before you start

- Read [README.md](README.md) and the source comments; the OS and runtime constraints are listed there.
- For a bug, open an issue with the output of `.\pi-web-tray.exe --diag` (redact user names, paths and tokens) and the relevant tail of `server.log` / `install.log`.
- For a security issue, **do not open a public issue**; follow [SECURITY.md](SECURITY.md).

## Development environment

| Tool                       | Requirement                                                                              |
| -------------------------- | ---------------------------------------------------------------------------------------- |
| Windows                    | 10 or 11 for development (the product targets Windows 7 to 11)                           |
| Build tool                 | .NET SDK 8.0 or later (required by the SDK-style projects; MSBuild alone is unsupported) |
| Build reference assemblies | .NET Framework 4.8 Targeting Pack (included in the Developer Pack)                       |
| Node.js                    | 22.19 or later for documentation formatting and the real-Node smoke fixture              |
| Runtime target             | .NET Framework 4.8; 4.8.1 is compatible where supported                                  |
| IDE (optional)             | Visual Studio 2022 or later with the .NET desktop development workload                   |

The application targets .NET Framework 4.8, not .NET 8. Visual Studio is optional. If you use it, open `PiWebTray.sln`; otherwise build from a terminal:

```bat
.\build.cmd
```

Close any running `pi-web-tray.exe` before building; the script does not terminate processes.

The output is copied to `artifacts\pi-web-tray.exe`, `artifacts\pi-web-tray.exe.config` and the generated culture folders (for example `artifacts\zh-Hans` and `artifacts\zh-Hant`). Build with `.\build.cmd --debug` for a Debug build.

## Tests

Tests in `tests/PiWebTray.Tests` cover the pure logic, native process inspection, update manifest cleanup, the update apply/restart lifecycle and the construction of the main dialogs; the CI smoke script exercises the built CLI.

The unit tests can run from any shell on a supported build host. `verify.ps1` handles an administrator-mode shell by copying the executable to a protected Program Files folder; for a local user-writable build, use a standard-user-mode shell.

```powershell
.\scripts\verify.ps1 -ExePath .\artifacts\pi-web-tray.exe
```

The smoke script runs the isolated real-Node fixture when Node 22.19 or later is available and skips it otherwise. Use `-RequireNodeFixture` to make a missing or old Node runtime a hard failure; CI requires the fixture for both the artifact and the extracted release package. The fixture uses only temporary copies and controlled offline npm/Pi Web scripts.

Useful individual checks:

```powershell
.\scripts\verify-build.ps1
dotnet test .\tests\PiWebTray.Tests\PiWebTray.Tests.csproj -c Release
pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\check-compat.ps1 -ArtifactDir .\artifacts
.\artifacts\pi-web-tray.exe --lang-check
.\artifacts\pi-web-tray.exe --check
.\artifacts\pi-web-tray.exe --install --dry-run
```

Before a release, manually check:

- tray icon states: checking / needs Node / needs dependencies / installing / starting / running / unverified / stopping / failed / port conflict;
- install start, finish and failure notifications;
- first start without Node.js (dialogue, download page, detects a later install while running);
- Node.js removed while running (warning, running service continues, next start is guarded);
- start-at-login in both normal and admin mode;
- administrator-mode takeover;
- high-DPI scaling and the Settings window on a small screen;
- log pause/resume and filtering;
- update cancellation while a download is in progress;
- tray self-update while the service is stopped (the tray restarts; the service stays stopped);
- dependency update while the service is running (it must stop before npm runs);
- dependency update while the service is stopped (it must stay stopped);
- Pi version changes after a forced dependency update;
- Node.js download link on Windows 7 SP1 (confirmation) and 8.1/10/11;
- desktop shortcut creation, including removal of the old "Pi Web.lnk";
- stale-file cleanup from a release manifest;
- Windows 7 SP1 + .NET Framework 4.8 when changing OS-facing code.

## Formatting

- C# and project files: `dotnet format .\PiWebTray.sln --no-restore`
- Documentation tools: restore the exact lockfile dependencies with `npm ci --ignore-scripts --no-audit --no-fund`.
- Documentation (Markdown, YAML, JSON): `npx --no-install prettier --write "**/*.{md,yml,yaml,json}"`.

Run both formatters before committing. `.prettierignore` excludes C# sources, build output, binary assets and configuration files; `dotnet format` uses `.editorconfig` and `Directory.Build.props`. Keep `package-lock.json` and `tests/PiWebTray.Tests/packages.lock.json` in sync when changing their respective dependencies; CI restores both in locked mode and never downloads a formatter through `npx`.

## Coding guidelines

- Keep the application dependency-free: **no NuGet packages in `src`** and no third-party runtime DLLs. Test-only packages under `tests/` are allowed.
- Target `.NET Framework 4.8` only. Do not use APIs that are unavailable on Windows 7 SP1 or .NET Framework 4.8 (for example `System.Text.Json`, `TaskDialog`, or WinRT APIs).
- Do not add a manifest DPI mode that Windows 7 cannot parse. The current `dpiAware=true` setting is deliberate.
- All user-visible UI text lives in `src/Resources/Strings.resx` (English neutral), `src/Resources/Strings.zh-Hans.resx` (Simplified Chinese) and `src/Resources/Strings.zh-Hant.resx` (Traditional Chinese). The pre-localization administrator-mode install refusal and low-level exception details are the only intended exceptions. Add all keys and run `--lang-check` afterwards.
- UI work belongs on the WinForms thread. Slow operations (probe, npm, `schtasks`, HTTP checks) stay on background threads and report through locked fields.
- Catch exceptions at the boundary (UI action, worker callback), not around every line. Never silently swallow an exception that leaves the UI in a lying state.
- Keep comments in English and write them for the next maintainer.
- `TrayApp` and `Updater` are partial classes split by responsibility (`TrayApp.Service.cs`, `TrayApp.Update.cs`, `Updater.Files.cs`, ...). Put new code in the matching file instead of growing the main file again.
- Prefer small, focused commits with Conventional Commit prefixes (`fix:`, `feat:`, `refactor:`, `test:`, `docs:`, `build:`, `chore:`).

## Pull requests

1. Fork the repository and create a topic branch.
2. Make the change and run `.\build.cmd --no-pause` plus `.\scripts\verify.ps1`.
3. If you touched the UI, test the affected tray states manually.
4. Describe user-visible changes in the pull request / GitHub release notes.
5. Open a pull request; fill in the template and mention the issue it closes.

## Versioning and releases

- Version lives in `src/PiWebTray.csproj` (`Version`, `AssemblyVersion`, `FileVersion`, `InformationalVersion`) and in the application identity in `src/app.manifest`.
- Before tagging, run `powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\set-version.ps1 <version>` to update those files. The script accepts `major.minor.patch` (optionally prefixed with `v`) and does not run any git commands.
- Tags use `v<major>.<minor>.<patch>`; the release workflow builds, tests and publishes a zip with the exe, its `.config`, satellite resource folders (for example `zh-Hans` / `zh-Hant`), README files, LICENSE, the sample ini and `pi-web-tray.files.txt` (the managed-file manifest used for stale-file cleanup).
- Review `SECURITY.md` supported versions and the release notes before tagging.
- Code signing is optional and is not configured in the repository.

## License

By contributing, you agree that your contribution is licensed under the MIT License in [LICENSE](LICENSE).
