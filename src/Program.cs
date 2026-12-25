// Pi Web Tray — entry point
//
// Double-click: start pi-web (installing what is missing) and open the browser; if it runs, just open it
// "Run as administrator" on the shortcut: take over and run the whole of pi-web elevated
//
// Single instance: named mutex + port probe; clicking any number of times never starts a second pi-web
//
// All user-visible text goes through L.T("key"); see src/Localization.cs

using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PiWebTray
{
    internal static class Program
    {
        internal const string AppName = "Pi Web Tray";
        internal const string ProjectUrl = "https://github.com/Arondight/pi-web-tray";

        [STAThread]
        private static int Main(string[] args)
        {
            // --version only reads assembly metadata. It must remain usable from a
            // user-writable installation even when that installation is elevated,
            // because no resource or code from the installation directory is loaded
            // beyond the already-running executable.
            if (args.Length == 1
                && string.Equals(args[0], "--version", StringComparison.OrdinalIgnoreCase))
            {
                string earlyVersion = AppName + " " + Version;
                if (ConsoleHost.TryAttach()) ConsoleHost.WriteLine(earlyVersion);
                else MessageBox.Show(earlyVersion, AppName,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }

            // This check must run before Config.Load/resource lookup. A user-writable
            // installation can be replaced by a same-user process, including its
            // satellite resource DLLs. Refuse an elevated start instead of loading
            // untrusted code into the administrator token.
            if (Elevation.IsElevated()
                && Autostart.IsUserWritableInstall(Application.ExecutablePath))
            {
                const string unsafeElevated =
                    "Pi Web Tray refuses to run as administrator from a directory that "
                    + "standard users can modify. Move the program to a protected location "
                    + "such as Program Files, make sure the folder and files are owned by "
                    + "Administrators (the tray's administrator-autostart warning offers a "
                    + "Fix action), or run it without administrator rights.";
                if (ConsoleHost.TryAttach()) ConsoleHost.WriteError(unsafeElevated);
                else MessageBox.Show(unsafeElevated, AppName,
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }

            // Reject two independent commands instead of silently executing only
            // the first one. A typo such as "--stop --install" otherwise looks like
            // a successful install when only the service was stopped.
            string conflicting = FindConflictingAction(args);
            if (conflicting != null)
            {
                Config.Load(false);
                ConsoleHost.TryAttach();
                ConsoleHost.WriteError(L.T("prog.conflictingArg", conflicting));
                return 2;
            }

            // --dry-run is an install modifier. Check it before dispatching any
            // other command so "--stop --dry-run" is rejected instead of silently
            // ignoring the modifier. This single check covers every dispatch path
            // below; none of them needs to repeat it.
            if (Has(args, "--dry-run") && !Has(args, "--install"))
            {
                Config.Load(false);
                ConsoleHost.TryAttach();
                ConsoleHost.WriteError(L.T("prog.dryRunOnly"));
                return 2;
            }

            // The language must be known before any text appears: read ini / env first
            Config config = null;

            // Read-only commands do not accept positional arguments. Keep the
            // documented "unknown argument returns 2" behaviour consistent here too.
            if (Has(args, "--help") || Has(args, "-h") || Has(args, "/?")
                || Has(args, "--version") || Has(args, "--lang-check"))
            {
                string earlyUnknown = FindUnknownArgument(args);
                if (earlyUnknown != null)
                {
                    // Resolve the configured language before printing the error, but
                    // keep the read-only command free of disk writes.
                    Config.Load(false);
                    ConsoleHost.TryAttach();
                    ConsoleHost.WriteError(L.T("prog.unknownArg", earlyUnknown));
                    return 2;
                }
            }

            if (Has(args, "--lang-check"))
            {
                ConsoleHost.TryAttach();
                Config.Load(false);     // also resolves the language from the config
                System.Collections.Generic.List<string> problems = L.Problems();
                if (problems.Count == 0)
                {
                    ConsoleHost.WriteLine(L.T("langcheck.ok", L.Count, L.LanguageCount));
                    return 0;
                }
                ConsoleHost.WriteLine(L.T("langcheck.fail", string.Join("; ", problems.ToArray())));
                return 1;
            }

            if (Has(args, "--help") || Has(args, "-h") || Has(args, "/?"))
            {
                Config.Load(false);     // --help must not create files
                ShowHelp();
                return 0;
            }

            if (Has(args, "--version"))
            {
                string version = AppName + " " + Version;
                if (ConsoleHost.TryAttach()) ConsoleHost.WriteLine(version);
                else MessageBox.Show(version, AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }

            // The update helper is the already-installed pi-web-tray.exe, started after
            // UAC when needed. It must be handled before argument validation because its
            // paths are positional.
            if (Has(args, "--apply-update"))
            {
                Config.Load(false);
                return Updater.Apply(args);
            }

            // Internal mode: the service pipes its output here so the log can be rotated
            // while node still runs. It has no config, tray, mutex, or UI. The check mode
            // lets the tray verify that this child can be created before relying on it.
            if (Has(args, "--log-host-check"))
            {
                // The tray passes the configured log path so a path that the log
                // host would reject (reparse point, wrong name) makes the probe fail
                // and the service uses the safe fallback instead.
                for (int i = 0; i < args.Length; i++)
                {
                    if (string.Equals(args[i], "--log-host-check",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length) return 2;
                        if (!LogHost.IsExpectedLogPath(args[i + 1])) return 2;
                        // A syntactically valid path can still be a directory, be
                        // read-only, or be locked by another process. The check must
                        // prove the log host can actually open its output, otherwise
                        // the service would run with silently discarded output.
                        if (!LogHost.CanOpenForAppend(args[i + 1])) return 2;
                        break;
                    }
                }
                return 0;
            }
            if (Has(args, "--log-host"))
            {
                return LogHost.Run(args);
            }

            // Read configuration for language/validation without creating files.
            // Unknown arguments and an invalid --dry-run must not leave a default ini
            // behind; only a valid interactive/CLI command materialises defaults.
            config = Config.Load(false);

            string unknown = FindUnknownArgument(args);
            if (unknown != null)
            {
                ConsoleHost.TryAttach();
                ConsoleHost.WriteError(L.T("prog.unknownArg", unknown));
                return 2;
            }

            config = Config.Load(true);

            if (Has(args, "--make-ico"))
            {
                return ExportIconFile(config.BaseDir) ? 0 : 1;
            }

            bool elevated = Elevation.IsElevated();

            if (Has(args, "--check"))
            {
                return RunCheck(config, elevated);
            }

            if (Has(args, "--install"))
            {
                return RunInstall(config, Has(args, "--dry-run"));
            }

            if (Has(args, "--diag"))
            {
                return RunDiag(config, elevated);
            }

            // The tray is a long-lived process: an unhandled exception must not kill it silently
            AppDomain.CurrentDomain.UnhandledException += delegate (object sender, UnhandledExceptionEventArgs e)
            {
                LogCrash(e.ExceptionObject as Exception);
            };
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate (object sender, System.Threading.ThreadExceptionEventArgs e)
            {
                LogCrash(e.Exception);
                MessageBox.Show(
                    L.T("prog.crashBody", e.Exception.Message),
                    AppName,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            };

            bool isStop = Has(args, "--stop");
            bool isQuit = Has(args, "--quit");
            bool isAutostart = Has(args, "--autostart");
            bool isTrayOnly = Has(args, "--tray-only");
            bool isStartNoOpen = Has(args, "--start-no-open");
            bool isRestart = Has(args, "--restart");
            // Autostart must never open a browser, including when another tray
            // already owns the mutex and this process only forwards a signal.
            bool noBrowser = SuppressBrowserOnStart(isAutostart, isStartNoOpen);

            // Save-and-restart starts this process before the old tray exits.
            // Wait for the single-instance mutex so the old service is fully
            // stopped before the new tray starts its own listener.
            if (isRestart)
            {
                Mutex restartMutex;
                bool restartDenied;
                // A manual --restart can wait here while the old tray is still
                // stopping. TryAttach never opens a new console window for the
                // tray's own replacement process; it only reuses a parent console.
                ConsoleHost.TryAttach();
                // Leave a margin over ExitApp's stop-worker and port-stop waits;
                // 60 seconds was too close to the old tray's worst-case exit path.
                if (TryAcquireMutex(90000, out restartMutex, out restartDenied,
                    delegate (int waitedSeconds)
                    {
                        ConsoleHost.WriteLine(L.T("prog.restartWaiting", waitedSeconds));
                    }))
                {
                    RunTray(config, elevated, !isTrayOnly, restartMutex,
                        !isTrayOnly && !isStartNoOpen);
                    return 0;
                }
                if (restartDenied)
                {
                    MessageBox.Show(L.T("prog.adminAlreadyBody"),
                        L.T("prog.adminAlreadyTitle"),
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else
                {
                    MessageBox.Show(
                        L.T("notify.restartFailedBody"),
                        L.T("notify.restartFailed"),
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
                return 1;
            }

            // Start at login: start the tray and pi-web without opening a browser.
            // --tray-only remains available for a tray without the service.
            if (isAutostart && !isStop && !isQuit)
            {
                Mutex autoMutex;
                bool autoDenied;
                if (TryAcquireMutex(0, out autoMutex, out autoDenied))
                {
                    RunTray(config, elevated, !isTrayOnly, autoMutex, false);
                    return 0;
                }
                // A tray can already be running (for example a user-started
                // --tray-only instance). Login autostart must still start the
                // service without opening a browser.
                if (isTrayOnly) return 0;

                // An elevated login task must not merely signal an existing
                // non-elevated tray; that would start the service with the wrong
                // token. Perform the same quit-and-takeover handoff as a normal
                // elevated launch, but keep the browser closed.
                if (elevated && !autoDenied && !TrayState.InstanceIsElevated())
                {
                    if (!SendSignal(Instance.QuitSignalName))
                    {
                        // The event may have disappeared because the old tray
                        // exited just before this signal. If the mutex is free,
                        // start the elevated tray instead of signaling nobody.
                        Mutex earlyMutex;
                        if (TryAcquireMutex(0, out earlyMutex, out _))
                        {
                            StopOldServiceForElevatedTakeover(config, false);
                            RunTray(config, elevated, true, earlyMutex, false);
                            return 0;
                        }
                        return SendSignal(Instance.StartSignalName) ? 0 : 1;
                    }
                    Mutex takeoverMutex;
                    if (TryAcquireMutex(60000, out takeoverMutex, out _))
                    {
                        // The old non-elevated listener must not keep the service
                        // running under the previous token. Use the same takeover
                        // cleanup as a normal elevated launch.
                        StopOldServiceForElevatedTakeover(config, false);
                        RunTray(config, elevated, true, takeoverMutex, false);
                        return 0;
                    }
                    // The old tray may have exited just after the wait timeout. If
                    // the mutex is free now, start the elevated replacement instead
                    // of racing its disappearing events.
                    Mutex lateMutex;
                    if (TryAcquireMutex(0, out lateMutex, out _))
                    {
                        StopOldServiceForElevatedTakeover(config, false);
                        RunTray(config, elevated, true, lateMutex, false);
                        return 0;
                    }
                    // The old tray did not exit. If it is still alive, asking it to
                    // start is preferable to leaving the service stopped; report a
                    // failure when even that signal cannot be delivered.
                    return SendSignal(Instance.StartSignalName) ? 0 : 1;
                }

                return SendSignal(Instance.StartSignalName) ? 0 : 1;
            }

            Mutex mutex;
            bool accessDenied;
            bool acquired = TryAcquireMutex(0, out mutex, out accessDenied);

            // The tray may have been started with PI_WEB_TRAY_PORT in a different
            // shell, or the ini port may have changed after it started. The state file
            // records the port the service actually uses. Use that value for stop/quit,
            // including the no-tray case; install computes its own effective port.
            int servicePort = (isStop || isQuit) ? EffectivePort(config) : config.Port;

            if (acquired)
            {
                // No other tray is running: I become the tray
                if (isStop || isQuit)
                {
                    // There is not even a tray, so stop the service directly
                    bool stopped = StopServiceWithoutTray(config, servicePort);
                    ReleaseMutex(mutex);
                    return stopped ? 0 : 1;
                }
                RunTray(config, elevated, !isTrayOnly, mutex, !isTrayOnly && !noBrowser);
                return 0;
            }

            if (isStop)
            {
                // The signal only asks the tray to stop the service. A privileged tray can
                // fail to kill it from this shell; verify the port actually closed so the
                // exit code reflects reality instead of the signal delivery.
                if (!SendSignal(Instance.StopSignalName)) return 1;
                // Worst case: owner probe (~5 s) + the tray's 20 s stop deadline
                // + a fresh escalation probe and taskkill. 45 s keeps margin over
                // that path now that the wait counts wall-clock time.
                if (!Net.WaitPortClosed(servicePort, 45000)) return 1;
                // A closed port does not mean the tray's `pi-web stop` child has
                // released the package directory. Wait so `--stop && --install` does
                // not start npm too early.
                return WaitForStopWorker(45000) ? 0 : 1;
            }

            if (isQuit)
            {
                if (!SendSignal(Instance.QuitSignalName)) return 1;
                // A closed port only proves that the service stopped, not that the
                // tray itself exited. Wait for the single-instance mutex so a
                // following command sees a genuinely free instance.
                // ExitApp may spend up to 8 seconds stopping the listener and
                // another 45 seconds waiting for a `pi-web stop` worker.
                if (!WaitForTrayExit(60000)) return 1;
                // The tray may have exited while a privileged or foreign listener
                // survived the stop. Do not report success in that case.
                return Net.WaitPortClosed(servicePort, 5000) ? 0 : 1;
            }

            bool portOpen = Net.IsPortOpen(servicePort, 300);

            // Cannot open the other instance's mutex: it runs at a higher integrity level (admin)
            if (accessDenied)
            {
                // The flags still have to win over the generic "open the running tray"
                // path. Otherwise --tray-only opens a browser and --start-no-open starts
                // nothing when the service is stopped.
                if (isTrayOnly) return 0;
                if (noBrowser)
                {
                    if (SendSignal(Instance.StartSignalName)) return 0;
                    Inform(L.T("prog.adminAlreadyTitle"), L.T("prog.adminAlreadyBody"));
                    return 1;
                }

                // Let the elevated tray start/open the service and show its own
                // conflict/update state. Directly opening the URL only works while
                // the service is already running; when it is stopped the old code
                // told the user "already running as admin" and did nothing.
                if (SendSignal(Instance.OpenSignalName)) return 0;
                if (portOpen)
                {
                    ProbeResult probe = null;
                    try { probe = EnvironmentProbe.Detect(config); }
                    catch (Exception) { }
                    string script = ExpectedPiWebScript(config, probe);
                    string node = ExpectedNodePath(config, probe);
                    PortOwnerInfo owner = ServiceProbe.Inspect(servicePort, script);
                    if (owner.IsPiWeb && ServiceProbe.MatchesExpectedScript(owner, script, node))
                        OpenBrowser(servicePort);
                    else Inform(L.T("notify.portConflictTitle"), L.T("notify.portConflictBody", servicePort));
                }
                else
                {
                    Inform(L.T("prog.adminAlreadyTitle"), L.T("prog.adminAlreadyBody"));
                }
                return 0;
            }

            bool existingElevated = TrayState.InstanceIsElevated();

            if (!elevated)
            {
                // A tray-only start must not start the service; a no-browser start
                // must not open a browser. Send the specific signal to the tray.
                if (isTrayOnly) return 0;
                if (noBrowser)
                    return SendSignal(Instance.StartSignalName) ? 0 : 1;

                // Normal double-click: let the running tray start/open it.
                // Do not report success if the named event could not be opened:
                // an elevated or differently-scoped tray may be unreachable.
                if (!SendSignal(Instance.OpenSignalName))
                {
                    Inform(L.T("prog.adminAlreadyTitle"), L.T("prog.adminAlreadyBody"));
                    return 1;
                }
                return 0;
            }

            // An already-elevated tray keeps handling the flags itself. Do not replace
            // it just because the service is currently stopped: a plain launch should
            // ask the existing tray to start/open, not tear it down. This also avoids
            // aborting an install/update that happens to have closed the port.
            if (existingElevated)
            {
                if (isTrayOnly) return 0;
                if (noBrowser)
                    return SendSignal(Instance.StartSignalName) ? 0 : 1;
                if (SendSignal(Instance.OpenSignalName)) return 0;
                // Fall back to opening the verified listener directly when the
                // notification event is unavailable; keep the old behavior for a
                // running service, but do not pretend to start a stopped one.
                if (portOpen)
                {
                    ProbeResult probe = null;
                    try { probe = EnvironmentProbe.Detect(config); }
                    catch (Exception) { }
                    string script = ExpectedPiWebScript(config, probe);
                    string node = ExpectedNodePath(config, probe);
                    PortOwnerInfo owner = ServiceProbe.Inspect(servicePort, script);
                    if (owner.IsPiWeb && ServiceProbe.MatchesExpectedScript(owner, script, node))
                        OpenBrowser(servicePort);
                    else Inform(L.T("notify.portConflictTitle"), L.T("notify.portConflictBody", servicePort));
                    return 0;
                }
                Inform(L.T("prog.adminAlreadyTitle"), L.T("prog.adminAlreadyBody"));
                return 1;
            }

            // Elevated takeover: this must also run for --tray-only and --start-no-open
            // when the running tray is not elevated. Otherwise those flags return early
            // and the old tray keeps the instance alive. A tray-only handoff must not
            // stop the service, so use the signal that quits without service cleanup.
            if (isTrayOnly)
                SendSignal(Instance.QuitKeepServiceSignalName);
            else
                SendSignal(Instance.QuitSignalName);
            Mutex taken;
            bool denied;
            // Leave enough time for the old tray to finish a `pi-web stop` worker
            // before starting the replacement (ExitWithout waits up to 45 seconds).
            if (TryAcquireMutex(60000, out taken, out denied))
            {
                StopOldServiceForElevatedTakeover(config, isTrayOnly);
                RunTray(config, elevated, !isTrayOnly, taken, !isTrayOnly && !noBrowser);
                return 0;
            }

            Inform(L.T("prog.takeoverTitle"), L.T("prog.takeoverBody"));
            return 0;
        }

        // Once an elevated tray has taken over the instance, a service started by
        // the old tray may still own the port. Stop only a listener proven to be this
        // installation's Pi Web; a foreign or unreadable listener is left in place and
        // the new tray reports the conflict.
        private static void StopOldServiceForElevatedTakeover(Config config, bool isTrayOnly)
        {
            // --tray-only explicitly says "do not start or manage the service".
            // Killing the listener here would contradict that flag, especially
            // after the old tray was asked to keep its service running.
            if (isTrayOnly || !Net.IsPortOpen(config.Port, 300)) return;

            ServiceProbe.Invalidate();
            ProbeResult probe;
            try { probe = EnvironmentProbe.Detect(config); }
            catch (Exception) { return; }
            string expectedScript = ExpectedPiWebScript(config, probe);
            string expectedNode = ExpectedNodePath(config, probe);
            PortOwnerInfo owner = ServiceProbe.Inspect(config.Port, expectedScript);
            if (!owner.IsPiWeb) return;

            if (!ServiceProbe.MatchesExpectedScript(owner, expectedScript, expectedNode))
            {
                // Another Pi Web installation owns the port. The old tray has already
                // exited, so returning here would leave the user without a tray. Start
                // the new tray in the normal conflict state instead; it will report the
                // conflict and offer Settings.
                Updater.AppendLog(config.UpdateLogFile,
                    "elevated takeover: port " + config.Port
                    + " is owned by another Pi Web installation; keeping it running");
                return;
            }

            if (owner.Pid > 4) Sys.KillTree(owner.Pid, owner.StartTime);
            Net.WaitPortClosed(config.Port, 8000);
        }

        internal static string Version
        {
            get
            {
                try
                {
                    Assembly assembly = Assembly.GetExecutingAssembly();
                    object[] attributes = assembly.GetCustomAttributes(typeof(AssemblyInformationalVersionAttribute), false);
                    if (attributes.Length > 0)
                    {
                        string text = ((AssemblyInformationalVersionAttribute)attributes[0]).InformationalVersion;
                        if (!string.IsNullOrEmpty(text)) return text;
                    }
                    Version version = assembly.GetName().Version;
                    if (version != null) return version.ToString(3);
                }
                catch (Exception)
                {
                }
                return "dev";
            }
        }

        internal static bool SuppressBrowserOnStart(bool autostart, bool startNoOpen)
        {
            return autostart || startNoOpen;
        }

        private static bool Has(string[] args, string name)
        {
            foreach (string arg in args)
            {
                if (string.Equals(arg, name, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        // Reject typos instead of silently starting the tray for an unknown switch
        private static string FindConflictingAction(string[] args)
        {
            string first = null;
            foreach (string raw in args)
            {
                string action = NormalizeAction(raw);
                if (action == null) continue;
                if (first != null) return action;
                first = action;
            }
            return null;
        }

        private static string NormalizeAction(string raw)
        {
            if (string.Equals(raw, "--help", StringComparison.OrdinalIgnoreCase)
                || string.Equals(raw, "-h", StringComparison.OrdinalIgnoreCase)
                || string.Equals(raw, "/?", StringComparison.OrdinalIgnoreCase))
                return "--help";
            if (string.Equals(raw, "--version", StringComparison.OrdinalIgnoreCase))
                return "--version";
            if (string.Equals(raw, "--lang-check", StringComparison.OrdinalIgnoreCase))
                return "--lang-check";
            if (string.Equals(raw, "--apply-update", StringComparison.OrdinalIgnoreCase))
                return "--apply-update";
            if (string.Equals(raw, "--log-host-check", StringComparison.OrdinalIgnoreCase))
                return "--log-host-check";
            if (string.Equals(raw, "--log-host", StringComparison.OrdinalIgnoreCase))
                return "--log-host";
            if (string.Equals(raw, "--make-ico", StringComparison.OrdinalIgnoreCase))
                return "--make-ico";
            if (string.Equals(raw, "--check", StringComparison.OrdinalIgnoreCase))
                return "--check";
            if (string.Equals(raw, "--install", StringComparison.OrdinalIgnoreCase))
                return "--install";
            if (string.Equals(raw, "--diag", StringComparison.OrdinalIgnoreCase))
                return "--diag";
            if (string.Equals(raw, "--stop", StringComparison.OrdinalIgnoreCase))
                return "--stop";
            if (string.Equals(raw, "--quit", StringComparison.OrdinalIgnoreCase))
                return "--quit";
            if (string.Equals(raw, "--restart", StringComparison.OrdinalIgnoreCase))
                return "--restart";
            return null;
        }

        private static string FindUnknownArgument(string[] args)
        {
            string[] known = new string[]
            {
                "--autostart", "--tray-only", "--start-no-open", "--stop", "--quit",
                "--check", "--install", "--dry-run", "--diag", "--make-ico",
                "--restart",
                "--lang-check", "--version", "--apply-update", "--help", "-h", "/?"
            };

            foreach (string arg in args)
            {
                if (string.IsNullOrEmpty(arg)) continue;
                bool match = false;
                foreach (string name in known)
                {
                    if (string.Equals(arg, name, StringComparison.OrdinalIgnoreCase))
                    {
                        match = true;
                        break;
                    }
                }
                if (!match) return arg;
            }
            return null;
        }

        private static void RunTray(Config config, bool elevated, bool startServer, Mutex mutex,
            bool openBrowserOnStart)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            using (TrayApp app = new TrayApp(config, elevated, mutex, startServer, openBrowserOnStart))
            {
                Application.Run(app);
            }
        }

        private static bool TryAcquireMutex(int waitMs, out Mutex mutex, out bool accessDenied)
        {
            return TryAcquireMutex(waitMs, out mutex, out accessDenied, null);
        }

        // onWaiting (optional) receives the elapsed wait in seconds while the owner
        // is still releasing the mutex. The total wait budget stays waitMs.
        private static bool TryAcquireMutex(int waitMs, out Mutex mutex, out bool accessDenied,
            Action<int> onWaiting)
        {
            mutex = null;
            accessDenied = false;
            Mutex candidate = null;
            try
            {
                candidate = new Mutex(false, Instance.MutexName, out _);
                // Even the process that created the named mutex must actually acquire
                // it. Another instance can open and acquire it between CreateMutex and
                // WaitOne; ignoring the WaitOne result would let both processes believe
                // they own the single instance.
                if (onWaiting == null || waitMs <= 0)
                {
                    try
                    {
                        if (candidate.WaitOne(waitMs))
                        {
                            mutex = candidate;
                            return true;
                        }
                    }
                    catch (AbandonedMutexException)
                    {
                        mutex = candidate;
                        return true;
                    }
                }
                else
                {
                    int waited = 0;
                    int reported = 0;
                    while (waited < waitMs)
                    {
                        int slice = Math.Min(5000, waitMs - waited);
                        try
                        {
                            if (candidate.WaitOne(slice))
                            {
                                mutex = candidate;
                                return true;
                            }
                        }
                        catch (AbandonedMutexException)
                        {
                            mutex = candidate;
                            return true;
                        }
                        waited += slice;
                        // First update after 5 s, then every 15 s.
                        if (waited >= 5000 && (reported == 0 || waited - reported >= 15000))
                        {
                            reported = waited;
                            try { onWaiting(waited / 1000); } catch (Exception) { }
                        }
                    }
                }
            }
            catch (UnauthorizedAccessException)
            {
                accessDenied = true;
                return false;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (mutex == null && candidate != null)
                {
                    try { candidate.Close(); } catch (Exception) { }
                }
            }
            return false;
        }

        private static void ReleaseMutex(Mutex mutex)
        {
            if (mutex == null) return;
            try { mutex.ReleaseMutex(); } catch (Exception) { }
            try { mutex.Close(); } catch (Exception) { }
        }

        internal static bool SendSignal(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;

            // Open an existing event instead of creating one. Creating a missing
            // event would make every caller report a successful hand-off even when
            // no tray owns the event. A tray creates this event very early in its
            // constructor; retry briefly so a launch racing that constructor still
            // reaches the new tray.
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(1000);
            while (true)
            {
                try
                {
                    using (EventWaitHandle signal = EventWaitHandle.OpenExisting(name))
                    {
                        signal.Set();
                        return true;
                    }
                }
                catch (WaitHandleCannotBeOpenedException)
                {
                    if (DateTime.UtcNow >= deadline) return false;
                    try { Thread.Sleep(25); } catch (Exception) { return false; }
                }
                catch (Exception)
                {
                    // Access denied means the existing instance is at another
                    // integrity level. Report the failure so callers can fall back
                    // instead of pretending the signal was delivered.
                    return false;
                }
            }
        }

        private static bool SignalExists(string name)
        {
            try
            {
                using (EventWaitHandle signal = EventWaitHandle.OpenExisting(name))
                {
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        // The CLI paths do not have the tray's cached probe result; detect the installed
        // script before treating a listener as ours. An unknown path must never match.
        private static string ExpectedPiWebScript(Config config)
        {
            ProbeResult probe = null;
            try { probe = EnvironmentProbe.Detect(config); }
            catch (Exception) { }
            return ExpectedPiWebScript(config, probe);
        }

        private static string ExpectedPiWebScript(Config config, ProbeResult probe)
        {
            if (probe != null && probe.PiWebFound && !string.IsNullOrEmpty(probe.PiWebScript))
                return probe.PiWebScript;
            return "";
        }

        internal static string ExpectedNodePath(Config config, ProbeResult probe)
        {
            // Never run another environment probe here. The caller already has a result
            // (or knows that the probe failed) and --stop/Open must stay fast; an absent
            // probe simply yields no Node evidence, which fails closed in the caller.
            return probe == null ? "" : (probe.NodePath ?? "");
        }

        // No tray is running, so stop the service through the CLI. A listener that
        // cannot be identified as pi-web is never killed.
        private static bool StopServiceWithoutTray(Config config, int port)
        {
            if (port <= 0 || port > 65535) port = config.Port;

            // Do not run node/npm probes while holding the single-instance mutex when
            // there is no listener to stop. A normal launch during that probe would
            // otherwise see the mutex as an existing tray and silently do nothing.
            if (!Net.IsPortOpen(port, 300)) return true;

            ServiceProbe.Invalidate();
            ProbeResult probe;
            try
            {
                probe = EnvironmentProbe.Detect(config);
            }
            catch (Exception ex)
            {
                ConsoleHost.TryAttach();
                ConsoleHost.WriteError(L.T("notify.selfCheckError", ex.Message));
                return false;
            }
            string script = ExpectedPiWebScript(config, probe);
            string node = ExpectedNodePath(config, probe);
            PortOwnerInfo owner = ServiceProbe.Inspect(port, script);
            if (owner.IsUnknown)
            {
                ConsoleHost.TryAttach();
                ConsoleHost.WriteError(L.T("prog.portConflictStop", port));
                return false;
            }
            if (owner.Owner == PortOwner.None) return true;

            // A different pi-web installation on the same port is not ours; never stop it.
            if (owner.IsPiWeb && !ServiceProbe.MatchesExpectedScript(owner, script, node))
            {
                ConsoleHost.TryAttach();
                ConsoleHost.WriteError(L.T("prog.portConflictStop", port));
                return false;
            }

            if (!string.IsNullOrEmpty(script) && File.Exists(script)
                && !string.IsNullOrEmpty(probe.NodePath) && File.Exists(probe.NodePath))
            {
                // A bare "node.exe" fallback would let CreateProcess resolve a binary
                // from the current directory or PATH. If Node.js is gone, use the
                // identified listener PID below instead of attempting the CLI stop.
                ProcessRunner.Run(probe.NodePath, Shell.Quote(script) + " stop --port " + port,
                    Shell.Home(), 20000, null, null);
            }

            if (Net.IsPortOpen(port, 300))
            {
                ServiceProbe.Invalidate();
                owner = ServiceProbe.Inspect(port, script);
                if (!owner.IsPiWeb || !ServiceProbe.MatchesExpectedScript(owner, script, node))
                {
                    ConsoleHost.TryAttach();
                    ConsoleHost.WriteError(L.T("prog.portConflictStop", port));
                    return false;
                }
                if (owner.Pid > 4) Sys.KillTree(owner.Pid, owner.StartTime);
                Net.WaitPortClosed(port, 5000);
            }

            // The exit code must tell the truth: a privileged listener can survive a
            // non-elevated taskkill, and a chained `--stop && ...` script must not be
            // told the service stopped when it did not.
            return !Net.IsPortOpen(port, 300);
        }

        private static void OpenBrowser(int port)
        {
            try
            {
                Sys.OpenExternal("http://127.0.0.1:" + port);
            }
            catch (Exception)
            {
            }
        }

        private static void Inform(string title, string body)
        {
            MessageBox.Show(body, title, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        // ---------------- CLI: check / install / diag ----------------

        private static int RunCheck(Config config, bool elevated)
        {
            bool console = ConsoleHost.TryAttach();
            if (!console)
            {
                // Without a console, show the report before probing. The previous
                // implementation ran the full (possibly tens of seconds) probe before
                // any window appeared, so a double-click looked like a no-op.
                try
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    // CheckForm reads config.Port; use the running tray's port when
                    // this process was started without PI_WEB_TRAY_PORT.
                    config.Port = EffectivePort(config);
                    ProbeResult latest = CheckForm.ShowReport(config, new ProbeResult(), elevated, true);
                    if (latest == null)
                    {
                        // The user closed the report before its background probe finished.
                        // Do not report the placeholder result as "not ready"; run one
                        // synchronous probe so the CLI exit code still reflects reality.
                        latest = EnvironmentProbe.Detect(config);
                    }
                    return latest.Ready ? 0 : 1;
                }
                catch (Exception ex)
                {
                    MessageBox.Show(L.T("notify.selfCheckError", ex.Message), L.T("sc.title"),
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return 1;
                }
            }

            try
            {
                int port = EffectivePort(config, out PortSource portSource);
                ProbeResult probe = EnvironmentProbe.Detect(config);
                ServiceProbe.Invalidate();
                PortOwnerInfo owner = ServiceProbe.Inspect(port, ExpectedPiWebScript(config, probe));

                StringBuilder sb = new StringBuilder();
                sb.AppendLine(AppName + " " + Version);
                sb.AppendLine(L.T("sc.config") + " : " + config.IniPath);
                sb.AppendLine(L.T("sc.dataDir") + " : " + config.OutputDir);
                sb.AppendLine(L.T("sc.port", port, Net.IsPortOpen(port, 300) ? L.T("bool.yes") : L.T("bool.no")));
                sb.AppendLine(PortSourceText(portSource));
                sb.AppendLine(L.T("sc.portOwner") + " : " + ServiceProbe.OwnerText(owner));
                sb.AppendLine(L.T("sc.admin") + " : " + (elevated ? L.T("bool.yes") : L.T("bool.no")));
                sb.AppendLine(L.T("sc.language") + " : " + L.Current);
                sb.AppendLine();
                sb.Append(probe.Summary());

                ConsoleHost.WriteLine(sb.ToString());
                return probe.Ready ? 0 : 1;
            }
            catch (Exception ex)
            {
                ConsoleHost.WriteError(L.T("notify.selfCheckError", ex.Message));
                return 1;
            }
        }

        private static int RunInstall(Config config, bool dryRun)
        {
            ConsoleHost.TryAttach();
            string configurationIssue = Installer.ConfigurationIssue(config);
            if (configurationIssue.Length > 0)
            {
                ConsoleHost.WriteError(configurationIssue);
                return 1;
            }

            // The startup guard already rejects an elevated start from a
            // user-writable installation before config/resources load, including the
            // dry run. Repeat the check for an ACL that changed after startup.
            if (!dryRun && Elevation.IsElevated()
                && Autostart.IsUserWritableInstall(Application.ExecutablePath))
            {
                ConsoleHost.WriteError(L.T("update.error.writableInstall"));
                return 1;
            }

            // npm cannot replace a globally installed package while its node process runs.
            // The tray's install path stops pi-web first (TrayApp.BeginInstall); the CLI
            // path must do the same. The stop is performed from RunInConsole after its
            // own probe proves that npm will run, so a failed or stale earlier probe cannot
            // let npm race a running service.
            bool stopped = false;
            bool legacyStop = false;
            Func<bool> beforeInstall = delegate
            {
                bool didStop;
                bool didLegacyStop;
                bool ready = StopServiceForConsoleInstall(config, false,
                    out didStop, out didLegacyStop);
                // Capture the partial result even when the stop worker could not be
                // awaited: the port may already be closed and the service must still
                // be restored if the install aborts.
                if (didStop) stopped = true;
                if (didLegacyStop) legacyStop = true;
                return ready;
            };
            // The CLI and an elevated update helper can otherwise touch the same
            // installation at the same time: an update could replace the executable
            // while npm is rewriting the global package tree. An update helper holds
            // this lock for the whole apply phase.
            OperationLock updateLock = null;
            try
            {
                if (!dryRun)
                {
                    updateLock = OperationLock.TryAcquire(
                        OperationLock.UpdateName(config.BaseDir));
                    if (updateLock == null)
                    {
                        ConsoleHost.WriteError(L.T("update.error.busy"));
                        return 1;
                    }
                }

                int code;
                try
                {
                    code = Installer.RunInConsole(config, dryRun,
                        dryRun ? null : beforeInstall);
                }
                catch (Exception ex)
                {
                    // A refused install may have thrown after the service was stopped.
                    // Do not skip the restore path just because the install itself failed.
                    ConsoleHost.WriteError(L.T("install.crashBody", ex.Message));
                    code = 1;
                }

                // Restore what was stopped: a tray path restarts the service it stopped for an
                // install; the CLI path asks a running tray to start it again. The tray's
                // StartServer deliberately refuses to run while UpdateName is held, so the
                // CLI must release it before sending the start signal. Otherwise the tray
                // consumes the signal, the restart times out, and a successfully installed
                // service is left stopped.
                bool restored = true;
                if (stopped && !dryRun)
                {
                    if (updateLock != null)
                    {
                        updateLock.Dispose();
                        updateLock = null;
                    }
                    restored = RestartServiceAfterConsoleInstall(config, legacyStop);
                }
                return code == 0 && !restored ? 1 : code;
            }
            finally
            {
                if (updateLock != null) updateLock.Dispose();
            }
        }

        // Mirror TrayApp.ShouldStopServiceForInstall: only stop a listener that is really
        // ours (the expected script on its command line). Another user's pi-web is left alone.
        private static bool StopServiceForConsoleInstall(Config config, bool dryRun, out bool stopped,
            out bool legacyStop)
        {
            stopped = false;
            legacyStop = false;
            int port = EffectivePort(config);
            bool trayRunning = TrayRunning();
            // Capture this before sending the stop signal: a service that was open
            // and is now closed was stopped for the install and must be restored.
            bool serviceWasRunning = Net.IsPortOpen(port, 300);

            // Always tell a running tray to stop, even when the port is currently
            // closed. The tray may be Starting, or may have an AutoRestart timer
            // armed; either could otherwise bring the service back while npm runs.
            // New trays expose an install-specific signal so this operation-owned
            // stop does not look like a user stop. An older tray only has Stop; use
            // it as a compatibility fallback and do not auto-restart that tray later.
            if (!dryRun && trayRunning)
            {
                bool sentInstall = SignalExists(Instance.InstallStopSignalName)
                    && SendSignal(Instance.InstallStopSignalName);
                if (!sentInstall)
                {
                    legacyStop = true;
                    if (!SendSignal(Instance.StopSignalName))
                    {
                        ConsoleHost.WriteError(L.T("notify.stopFailedBody", port));
                        return false;
                    }
                }
            }

            if (!Net.IsPortOpen(port, 300))
            {
                // If the port was open before the stop signal, this install stopped
                // a live service even though the port is now closed. Record that
                // before waiting for the worker so a failed wait can still restore it.
                if (!dryRun && trayRunning && serviceWasRunning) stopped = true;
                // A tray may have closed the port for a prior stop while its
                // `pi-web stop` child is still releasing the package directory.
                if (!dryRun && trayRunning && !WaitForStopWorker(45000))
                {
                    ConsoleHost.WriteError(L.T("notify.stopFailedBody", port));
                    return false;
                }
                // A service that was already stopped stays stopped.
                return true;
            }

            ServiceProbe.Invalidate();
            ProbeResult probe;
            try
            {
                probe = EnvironmentProbe.Detect(config);
            }
            catch (Exception ex)
            {
                ConsoleHost.WriteError(L.T("notify.selfCheckError", ex.Message));
                return false;
            }
            string script = ExpectedPiWebScript(config, probe);
            string node = ExpectedNodePath(config, probe);
            PortOwnerInfo owner = ServiceProbe.Inspect(port, script);

            // An unreadable listener or a different Pi Web installation must not
            // be left running while npm rewrites the shared package tree.
            if (!dryRun && (owner.CheckFailed || owner.ProbeIncomplete))
            {
                // We already sent the stop signal when a tray was running. The
                // listener could be ours but unreadable, so restore it if the
                // install aborts rather than leaving the service down.
                if (trayRunning && serviceWasRunning) stopped = true;
                ConsoleHost.WriteError(L.T("notify.ownerCheckFailedBody", port));
                return false;
            }
            // A listener in another Windows session or owned by another user may
            // still use the shared npm package tree. Do not rewrite that tree while
            // another account's service is running.
            if (!dryRun && (owner.ForeignSession || owner.ForeignUser))
            {
                ConsoleHost.WriteError(L.T("prog.portConflictStop", port));
                return false;
            }
            if (!owner.IsPiWeb) return true;
            if (!ServiceProbe.MatchesExpectedScript(owner, script, node))
            {
                if (dryRun) return true;
                ConsoleHost.WriteError(L.T("prog.portConflictStop", port));
                return false;
            }

            if (dryRun) return true;

            // The listener is confirmed to be this installation's Pi Web. Record
            // that a stop was requested before waiting, so a timeout or a stop-worker
            // failure still restores the service through the normal abort path.
            if (trayRunning && serviceWasRunning) stopped = true;

            ConsoleHost.WriteLine(L.T("install.stopFirst"));
            if (trayRunning)
            {
                // The stop signal was sent above. The tray owns the process tree and
                // keeps the service down (auto-restart only covers unexpected stops).
                // 45 s covers the tray's worst-case stop path (owner probe + 20 s
                // stop deadline + escalation probe and taskkill) with margin.
                if (!Net.WaitPortClosed(port, 45000))
                {
                    ConsoleHost.WriteError(L.T("notify.stopFailedBody", port));
                    return false;
                }
                // The service is down now. Record that before waiting for the stop
                // worker so a worker timeout does not leave it stopped after failure.
                stopped = true;
                // The port can close while the tray's `pi-web stop` child is still
                // finishing. Starting npm now can hit a locked package directory; wait
                // for the same lock the tray holds until that child exits.
                if (!WaitForStopWorker(45000))
                {
                    ConsoleHost.WriteError(L.T("notify.stopFailedBody", port));
                    return false;
                }
                return true;
            }

            // StopServiceWithoutTray prints its own conflict error
            stopped = StopServiceWithoutTray(config, port);
            return stopped;
        }

        private static bool RestartServiceAfterConsoleInstall(Config config, bool legacyStop)
        {
            int port = EffectivePort(config);
            if (!TrayRunning())
            {
                ConsoleHost.WriteLine(L.T("install.stoppedNoTray"));
                return true;
            }

            // The stop worker releases StopName just before the tray timer observes the
            // Stopped phase. A short settle window avoids sending the one-shot start
            // signal while StartServer still sees Stopping; if it is still stopping,
            // StartServer now queues the request instead of discarding it.
            Thread.Sleep(750);
            if (!TrayRunning())
            {
                ConsoleHost.WriteLine(L.T("install.stoppedNoTray"));
                return true;
            }

            if (legacyStop)
            {
                // An older tray wrote its persistent user-stop marker when it received
                // Stop. Starting it again would be ambiguous and could override a real
                // user stop; leave the service stopped and tell the user.
                ConsoleHost.WriteLine(L.T("install.stoppedLegacyTray"));
                return true;
            }

            // Start without opening a browser: --install must not turn into "open pi-web".
            if (TrayState.ServiceStopRequested())
            {
                ConsoleHost.WriteLine(L.T("install.stoppedByUser"));
                return true;
            }
            if (!SendSignal(Instance.StartSignalName))
            {
                ConsoleHost.WriteError(L.T("notify.stopFailedBody", port));
                return false;
            }
            // Match the tray's own start timeout: a cold Next.js start can take longer
            // than the old 30 second CLI window.
            if (!Net.WaitPortOpen(port, 180000))
            {
                ConsoleHost.WriteError(L.T("install.restartFailed", port));
                return false;
            }

            // An open port alone can be another program. Confirm that the listener is
            // the Pi Web script this installation manages and that it answers HTTP.
            // Next.js may need a few seconds after opening the port.
            ProbeResult probe;
            try { probe = EnvironmentProbe.Detect(config); }
            catch (Exception ex)
            {
                ConsoleHost.WriteError(L.T("notify.selfCheckError", ex.Message));
                return false;
            }
            string script = ExpectedPiWebScript(config, probe);
            string node = ExpectedNodePath(config, probe);
            DateTime deadline = DateTime.Now.AddSeconds(30);
            while (DateTime.Now < deadline)
            {
                ServiceProbe.Invalidate();
                PortOwnerInfo owner = ServiceProbe.Inspect(port, script);
                if (owner.IsPiWeb && ServiceProbe.MatchesExpectedScript(owner, script, node)
                    && Net.IsHttpOk("http://127.0.0.1:" + port + "/", 1500))
                {
                    return true;
                }
                Thread.Sleep(500);
            }

            ConsoleHost.WriteError(L.T("install.restartFailed", port));
            return false;
        }

        private static bool WaitForTrayExit(int timeoutMs)
        {
            // Monotonic deadline: a wall-clock step (NTP, manual change) must not
            // stretch or cut the bounded wait for the old tray's mutex.
            Stopwatch deadline = Stopwatch.StartNew();
            while (deadline.ElapsedMilliseconds < timeoutMs)
            {
                Mutex mutex;
                bool denied;
                if (TryAcquireMutex(0, out mutex, out denied))
                {
                    ReleaseMutex(mutex);
                    return true;
                }
                Thread.Sleep(150);
            }
            return false;
        }

        // The tray holds OperationLock.StopName while its `pi-web stop` child is
        // running. Acquiring the lock after the port closes means that child has
        // finished; if the lock is free already, there was no stop worker to wait for.
        private static bool WaitForStopWorker(int timeoutMs)
        {
            // Monotonic deadline like WaitForTrayExit: the wait budget must survive
            // a wall-clock adjustment in either direction.
            Stopwatch deadline = Stopwatch.StartNew();
            while (deadline.ElapsedMilliseconds < timeoutMs)
            {
                if (OperationLock.IsAvailable(OperationLock.StopName)) return true;
                // IsAvailable probes from a fresh thread; a coarser interval keeps a
                // long wait from creating hundreds of short-lived threads.
                Thread.Sleep(250);
            }
            return false;
        }

        // A live tray in this session records its actual port (including a
        // PI_WEB_TRAY_PORT override) in the per-session state file. CLI commands started from a
        // different shell must use that value, not their own config.
        internal enum PortSource
        {
            Config,
            TrayRunning,
            TrayRecorded
        }

        internal static int EffectivePort(Config config)
        {
            PortSource source;
            return EffectivePort(config, out source);
        }

        // source tells the caller which value won: the running tray's state file,
        // a port recorded by a crashed tray that is still listening, or the ini.
        internal static int EffectivePort(Config config, out PortSource source)
        {
            source = PortSource.Config;
            bool trayRunning = TrayRunning();
            int port;
            if (trayRunning)
            {
                // A live tray should have a fresh state file. If it does not, do
                // not fall back to an older recorded port from a crashed process:
                // that could make this CLI command talk to a different service.
                if (TrayState.TryGetRunningPort(out port))
                {
                    source = PortSource.TrayRunning;
                    return port;
                }
                return config.Port;
            }

            // A crashed tray can leave its state file behind while Pi Web is still
            // listening on the recorded port. Use that port when it is actually
            // open; every stop path still verifies the listener owner before kill.
            if (TrayState.TryGetRecordedPort(out port) && Net.IsPortOpen(port, 200))
            {
                source = PortSource.TrayRecorded;
                return port;
            }
            return config.Port;
        }

        private static string PortSourceText(PortSource source)
        {
            switch (source)
            {
                case PortSource.TrayRunning:
                    return L.T("sc.portSource.tray");
                case PortSource.TrayRecorded:
                    return L.T("sc.portSource.recorded");
                default:
                    return L.T("sc.portSource.config");
            }
        }

        // True when another tray instance owns the single-instance mutex. A denied
        // acquire also counts: an elevated tray is running.
        private static bool TrayRunning()
        {
            Mutex mutex;
            bool denied;
            if (TryAcquireMutex(0, out mutex, out denied))
            {
                ReleaseMutex(mutex);
                return false;
            }
            return true;
        }

        // --diag: write runtime state, real autostart state and the menu texts to diag.txt
        private static int RunDiag(Config config, bool elevated)
        {
            int port = EffectivePort(config, out PortSource portSource);
            StringBuilder sb = new StringBuilder();
            sb.AppendLine(AppName + " " + Version);
            sb.AppendLine(L.T("diag.time") + " : " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine(L.T("diag.exe") + " : " + Application.ExecutablePath);
            sb.AppendLine(L.T("sc.admin") + " : " + (elevated ? L.T("bool.yes") : L.T("bool.no")));
            ServiceProbe.Invalidate();
            PortOwnerInfo owner = ServiceProbe.Inspect(port, ExpectedPiWebScript(config));
            sb.AppendLine(L.T("sc.port", port, Net.IsPortOpen(port, 300) ? L.T("bool.yes") : L.T("bool.no")));
            sb.AppendLine(PortSourceText(portSource));
            sb.AppendLine(L.T("sc.portOwner") + " : " + ServiceProbe.OwnerText(owner));
            sb.AppendLine(L.T("sc.config") + " : " + config.IniPath);
            sb.AppendLine(L.T("sc.language") + " : " + L.Current);
            sb.AppendLine(L.T("sc.serverLog") + " : " + config.LogFile);
            sb.AppendLine(L.T("sc.installLog") + " : " + config.InstallLogFile);
            sb.AppendLine(L.T("sc.updateLog") + " : " + config.UpdateLogFile);
            sb.AppendLine(L.T("diag.instance") + " : " + (Instance.Suffix.Length > 0 ? Instance.Suffix : L.T("diag.none")));

            ProbeResult probe;
            try
            {
                probe = EnvironmentProbe.Detect(config);
            }
            catch (Exception ex)
            {
                probe = null;
                sb.AppendLine(L.T("diag.probeFailed", ex.Message));
            }
            if (probe != null)
            {
                sb.AppendLine();
                sb.AppendLine(L.T("diag.runtimeSection"));
                sb.Append(probe.Summary());
            }

            bool taskEnabled;
            bool taskMatches;
            bool legacyTaskEnabled;
            bool legacyTaskMatches;
            bool task = Autostart.QueryTaskState(out taskEnabled, out taskMatches);
            bool legacyTask = Autostart.QueryLegacyTaskState(
                out legacyTaskEnabled, out legacyTaskMatches);
            bool run = Autostart.RunValueExists()
                && Autostart.RunValueTargetsExecutable(Application.ExecutablePath)
                && Autostart.RunValueApproved();
            bool taskStartsAtLogin = (task && taskEnabled && taskMatches)
                || (legacyTask && legacyTaskEnabled && legacyTaskMatches);
            sb.AppendLine();
            sb.AppendLine(L.T("diag.autostartSection"));
            sb.AppendLine(L.T("diag.task") + " : " + (task ? L.T("diag.exists") : L.T("diag.absent")));
            sb.AppendLine(L.T("diag.legacyTask") + " : " + (legacyTask ? L.T("diag.exists") : L.T("diag.absent")));
            sb.AppendLine(L.T("diag.runKey") + " : " + (run ? L.T("diag.exists") : L.T("diag.absent")));
            sb.AppendLine(L.T("diag.menuAutostart") + " : " + L.T("menu.autostart")
                + " (" + Autostart.Describe(taskStartsAtLogin, run) + ")");
            sb.AppendLine(L.T("diag.menuAdmin") + " : " + L.T("menu.adminAutostart")
                + " (" + (config.AutostartAdmin ? L.T("bool.yes") : L.T("bool.no")) + ")");

            string state = L.T("diag.none");
            try
            {
                string statePath = TrayState.StatePath();
                if (File.Exists(statePath) && !PathSafety.ContainsReparsePoint(statePath))
                {
                    string stateText = ReadStateFileVerified(statePath);
                    if (stateText != null)
                        state = stateText.Replace("\r", "").Replace("\n", "  ");
                }
            }
            catch (Exception)
            {
                // The state file can disappear while a tray exits; the snapshot stays useful.
            }
            sb.AppendLine(L.T("diag.stateFile") + " : " + state);
            sb.AppendLine(L.T("diag.mutex") + " : " + DescribeMutex());

            try
            {
                Directory.CreateDirectory(config.OutputDir);
                if (!PathSafety.ContainsReparsePoint(config.DiagFile))
                    WriteDiagFile(config.DiagFile, sb.ToString());
            }
            catch (Exception)
            {
            }

            if (ConsoleHost.TryAttach())
            {
                ConsoleHost.WriteLine(sb.ToString());
            }
            else
            {
                MessageBox.Show(sb.ToString(), L.T("diag.title"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            return 0;
        }

        private static string DescribeMutex()
        {
            Mutex mutex;
            bool denied;
            if (TryAcquireMutex(0, out mutex, out denied))
            {
                ReleaseMutex(mutex);
                return L.T("diag.mutexFree");
            }
            return denied ? L.T("diag.mutexAdmin") : L.T("diag.mutexOther");
        }

        private static void ShowHelp()
        {
            ConsoleHost.TryAttach();
            const string pad = "                                ";
            StringBuilder sb = new StringBuilder();
            sb.AppendLine(AppName + " " + Version);
            sb.AppendLine();
            sb.AppendLine(L.T("help.title"));
            sb.AppendLine("  " + Line("pi-web-tray.exe", L.T("help.launch"), pad));
            sb.AppendLine("  " + Line("--autostart", L.T("help.autostart"), pad));
            sb.AppendLine("  " + Line("--tray-only", L.T("help.trayOnly"), pad));
            sb.AppendLine("  " + Line("--start-no-open", L.T("help.startNoOpen"), pad));
            sb.AppendLine("  " + Line("--stop", L.T("help.stop"), pad));
            sb.AppendLine("  " + Line("--quit", L.T("help.quit"), pad));
            sb.AppendLine("  " + Line("--check", L.T("help.check"), pad));
            sb.AppendLine("  " + Line("--install", L.T("help.install"), pad));
            sb.AppendLine("  " + Line("--dry-run", L.T("help.dryrun"), pad));
            sb.AppendLine("  " + Line("--diag", L.T("help.diag"), pad));
            sb.AppendLine("  " + Line("--lang-check", L.T("help.langcheck"), pad));
            sb.AppendLine("  " + Line("--make-ico", L.T("help.makeico"), pad));
            sb.AppendLine("  " + Line("--help", L.T("help.help"), pad));
            sb.AppendLine("  " + Line("--version", L.T("help.version"), pad));
            sb.AppendLine();
            sb.AppendLine(L.T("help.envTitle"));
            sb.AppendLine("  PI_WEB_TRAY_INSTANCE=dev   " + L.T("help.envInstance"));
            sb.AppendLine("  PI_WEB_TRAY_PORT=30198     " + L.T("help.envPort"));
            sb.AppendLine("  PI_WEB_TRAY_HOME=D:\\x      " + L.T("help.envHome"));
            sb.AppendLine("  PI_WEB_TRAY_LANG=zh|en     " + L.T("help.envLang"));
            sb.AppendLine("  PI_WEB_TRAY_PORTABLE=1     " + L.T("help.envPortable"));
            sb.AppendLine("  PI_WEB_TRAY_NO_NODE=1      " + L.T("help.envNoNode"));
            sb.AppendLine("  PI_WEB_TRAY_NO_PIWEB=1     " + L.T("help.envNoPiweb"));
            sb.AppendLine("  PI_WEB_TRAY_NO_PICLI=1     " + L.T("help.envNoPicli"));

            string text = sb.ToString();
            if (ConsoleHost.TryAttach()) ConsoleHost.WriteLine(text);
            else MessageBox.Show(text, AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        // CJK characters take two columns, so the help output stays aligned
        private static string Line(string flag, string description, string pad)
        {
            int width = Shell.VisualWidth(flag);
            int spaces = pad.Length - width;
            if (spaces < 2) spaces = 2;
            return flag + new string(' ', spaces) + description;
        }

        private static void LogCrash(Exception exception)
        {
            try
            {
                Directory.CreateDirectory(TrayState.Folder);
                string path = Path.Combine(TrayState.Folder, "crash.log");
                // LogWriter verifies the opened handle and applies the same
                // reparse-point/rotation rules as the other logs.
                LogWriter.AppendRaw(path,
                    "==== " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===="
                        + Environment.NewLine
                        + Shell.RedactSecrets(exception == null ? "(unknown)" : exception.ToString())
                        + Environment.NewLine + Environment.NewLine);
            }
            catch (Exception)
            {
            }
        }

        // Read a state file through a verified handle. The path is in a writable
        // per-user directory; a hard link to a protected file must not be followed
        // by an elevated --diag process.
        private static string ReadStateFileVerified(string path)
        {
            return SafeFile.ReadVerifiedText(path);
        }

        // Write the diagnostic with a new temporary file, verify the opened handle,
        // and only then replace the fixed diag.txt name. A plain WriteAllText would
        // truncate a path that was swapped for a link before the handle check.
        internal static void WriteDiagFile(string path, string content)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string backup = path + "." + Guid.NewGuid().ToString("N") + ".bak";
            bool keep = false;
            try
            {
                if (PathSafety.ContainsReparsePoint(temp)
                    || PathSafety.ContainsReparsePoint(backup)) return;
                if (!SafeFile.WriteVerifiedText(temp, content, true)) return;

                if (File.Exists(path))
                {
                    try { File.Replace(temp, path, backup, true); }
                    catch (Exception)
                    {
                        if (File.Exists(path)) File.Delete(path);
                        File.Move(temp, path);
                    }
                }
                else
                {
                    File.Move(temp, path);
                }
                keep = true;
            }
            finally
            {
                if (!keep)
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception) { }
                }
                // Only discard the previous diag once the new one is installed. On a
                // failed replacement the backup may be the only recoverable copy.
                if (keep)
                {
                    try { if (File.Exists(backup)) File.Delete(backup); } catch (Exception) { }
                }
            }
        }

        private static bool ExportIconFile(string baseDir)
        {
            string path = Path.Combine(baseDir, "pi-web-tray.ico");
            string temp = null;
            string backup = null;
            bool keepBackup = false;
            try
            {
                if (PathSafety.ContainsReparsePoint(path)) return false;
                temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                backup = path + "." + Guid.NewGuid().ToString("N") + ".bak";
                if (PathSafety.ContainsReparsePoint(temp)
                    || PathSafety.ContainsReparsePoint(backup)) return false;
                byte[] bytes = Icons.BuildIco(Icons.RunningColor,
                    new int[] { 16, 20, 24, 32, 40, 48, 64, 256 });
                if (!SafeFile.WriteVerifiedBytes(temp, bytes)) return false;
                if (File.Exists(path))
                {
                    try
                    {
                        File.Replace(temp, path, backup, true);
                    }
                    catch (Exception)
                    {
                        // ReplaceFile may have moved the old image aside before
                        // failing. Restore it rather than deleting the only copy.
                        if (!File.Exists(path) && File.Exists(backup))
                        {
                            try { File.Move(backup, path); }
                            catch (Exception) { keepBackup = true; }
                        }
                        return false;
                    }
                }
                else
                {
                    File.Move(temp, path);
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                try { if (temp != null && File.Exists(temp)) File.Delete(temp); } catch (Exception) { }
                try { if (!keepBackup && backup != null && File.Exists(backup)) File.Delete(backup); } catch (Exception) { }
            }
        }
    }
}
