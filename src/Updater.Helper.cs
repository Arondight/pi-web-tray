// Pi Web Tray — elevated apply helper
//
// Partial of Updater. Kept separate so the update workflow stays readable.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PiWebTray
{
    internal static partial class Updater
    {
        // The non-elevated helper normally reports ready within a few seconds.
        private const int HelperStartTimeoutMs = 30000;
        // The elevated helper may sit behind a UAC prompt or a slow antivirus scan.
        // Give it a much wider window before treating the handshake as failed; a
        // timeout must also tell the helper to stop waiting for this process so it
        // does not keep the update lock for the full parent-exit budget.
        private const int ElevatedHelperStartTimeoutMs = 120000;
        // The helper's own wait for the old tray to exit. Keep the start timeout
        // above in sync with this budget: a helper that starts waiting just before
        // the parent gives up must notice the cancel gate immediately.
        private const int HelperParentWaitTimeoutMs = 120000;

        internal static bool RequiresElevation(string directory)
        {
            if (string.IsNullOrEmpty(directory)) return true;

            string probe = Path.Combine(directory, ".pi-web-tray-write-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return false;
            }
            catch (Exception)
            {
                try { if (File.Exists(probe)) File.Delete(probe); } catch (Exception) { }
                return true;
            }
        }

        internal static bool StartHelper(Config config, string staging, ApplyStartMode mode, bool elevated,
            bool waitForService, out string error)
        {
            return StartHelper(config, staging, "", "", mode, elevated, waitForService, "", out error);
        }

        internal static bool StartHelper(Config config, string staging, string zipPath, string zipChecksum,
            ApplyStartMode mode, bool elevated, bool waitForService, out string error)
        {
            return StartHelper(config, staging, zipPath, zipChecksum, mode, elevated,
                waitForService, "", out error);
        }

        internal static bool StartHelper(Config config, string staging, string zipPath, string zipChecksum,
            ApplyStartMode mode, bool elevated, bool waitForService, string gateEventName,
            out string error)
        {
            bool helperMayBeWaiting;
            return StartHelper(config, staging, zipPath, zipChecksum, mode, elevated,
                waitForService, gateEventName, null, out helperMayBeWaiting, out error);
        }

        internal static bool StartHelper(Config config, string staging, string zipPath, string zipChecksum,
            ApplyStartMode mode, bool elevated, bool waitForService, string gateEventName,
            Func<bool> cancelWaitingGate, out bool helperMayBeWaiting, out string error)
        {
            helperMayBeWaiting = false;
            error = "";
            string logPath = SafeFullPath(config.UpdateLogFile);
            try
            {
                // The staged executable is payload, not a safe process to launch with
                // elevation: staging is user-writable and can be replaced after the hash
                // is computed. Run the already-installed helper instead. Production passes
                // the verified zip; the legacy staging path remains for old callers.
                bool useZip = !string.IsNullOrEmpty(zipPath) || !string.IsNullOrEmpty(zipChecksum);
                string stagedExe = Path.Combine(staging, "pi-web-tray.exe");
                if (!useZip && !File.Exists(stagedExe))
                {
                    error = L.T("update.error.noHelper");
                    return false;
                }
                string helper = Application.ExecutablePath;

                string target = SafeFullPath(config.BaseDir);
                string dataDir = SafeFullPath(config.DataDir);

                // Decide before launching anything whether this helper will run with an
                // elevated token. A user-writable installation must never be elevated,
                // even if the write probe below fails transiently (ACL, antivirus or
                // Controlled Folder Access). The same check is repeated in Apply().
                bool needsElevation = false;
                if (!elevated)
                {
                    try { needsElevation = RequiresElevation(config.BaseDir); }
                    catch (Exception) { needsElevation = true; }
                }
                // IsUserWritableInstall expects an executable path, not a directory.
                // Passing the installation directory would check its parent instead
                // and skip the directory's own ACL and every file inside it.
                string targetExecutable = Path.Combine(target, "pi-web-tray.exe");
                if ((elevated || needsElevation)
                    && Autostart.IsUserWritableInstall(targetExecutable))
                {
                    error = L.T("update.error.writableInstall");
                    AppendLog(logPath, "elevated update refused for a user-writable installation: " + target);
                    return false;
                }

                // Fail before ExitApp stops the tray if another installer/updater
                // already owns this installation. The helper re-checks the lock
                // before copying; this preflight only avoids a needless outage.
                using (OperationLock preflight = OperationLock.TryAcquire(
                    OperationLock.UpdateName(target)))
                {
                    if (preflight == null)
                    {
                        error = L.T("update.error.busy");
                        AppendLog(logPath, "another update/install owns the installation");
                        return false;
                    }
                }

                zipPath = SafeFullPath(zipPath);
                if (useZip)
                {
                    // The helper re-verifies this archive against the checksum from
                    // the GitHub release before extracting it. Never fall back to the
                    // user-writable staging tree when a zip was expected.
                    if (zipPath.Length == 0 || !File.Exists(zipPath)
                        || !IsHexHash(zipChecksum))
                    {
                        error = L.T("update.error.badHash");
                        AppendLog(logPath, "verified update archive is missing or invalid: " + zipPath);
                        return false;
                    }
                }

                // The staging hash is only used by the legacy staging path. For a
                // verified zip the helper ignores staging entirely, so a deleted or
                // tampered staging tree cannot block the update.
                string stagingHash = useZip
                    ? new string('0', 64)
                    : ComputeStagingHash(staging);
                // The elevated helper must restart the new tray with the same
                // instance/home/port overrides as the old tray. Pass them in the
                // helper command line instead of a user-writable file: another
                // process of the same user can modify a file after this process
                // exits, but cannot modify the already-created helper command line.
                string restartEnvironment = EncodeRestartEnvironment();
                string arguments = BuildApplyArguments(
                    staging, target, Sys.CurrentProcessId,
                    mode, elevated, logPath, L.Current, dataDir, stagingHash,
                    waitForService ? config.Port : 0, zipPath, zipChecksum,
                    gateEventName, restartEnvironment);

                AppendLog(logPath, "launch helper: " + helper);
                if (!useZip) AppendLog(logPath, "staging hash : " + stagingHash);
                if (useZip)
                {
                    AppendLog(logPath, "update archive: " + zipPath);
                    AppendLog(logPath, "archive hash : " + zipChecksum);
                }
                AppendLog(logPath, "helper args : " + arguments);

                // A named event is the helper-ready handshake. It is set after the
                // helper has acquired the update lock and validated the target, but
                // before it waits for this process to exit. A named object avoids
                // letting an elevated helper create a file through a planted link.
                string readyEventName = HelperReadyEventName(staging);
                string failedEventName = HelperFailedEventName(staging);
                if (string.IsNullOrEmpty(readyEventName) || string.IsNullOrEmpty(failedEventName))
                {
                    error = L.T("update.error.unsafePath");
                    AppendLog(logPath, "cannot derive helper event name");
                    return false;
                }
                bool eventCreated;
                bool failedEventCreated;
                using (EventWaitHandle readyEvent = new EventWaitHandle(false,
                    EventResetMode.AutoReset, readyEventName, out eventCreated))
                using (EventWaitHandle failedEvent = new EventWaitHandle(false,
                    EventResetMode.AutoReset, failedEventName, out failedEventCreated))
                {
                    if (!eventCreated || !failedEventCreated)
                    {
                        error = L.T("update.error.startHelper");
                        AppendLog(logPath, "helper ready/failure event already exists");
                        return false;
                    }

                    Process helperProcess;
                    int startTimeoutMs;
                    if (needsElevation)
                    {
                        AppendLog(logPath, "install directory needs administrator rights");
                        helperProcess = Sys.RunElevatedProcess(helper, arguments, false,
                            Sys.SystemDirectory);
                        if (helperProcess == null)
                        {
                            error = L.T("update.error.elevationCancelled");
                            AppendLog(logPath, "elevation cancelled");
                            return false;
                        }
                        startTimeoutMs = ElevatedHelperStartTimeoutMs;
                    }
                    else
                    {
                        helperProcess = Sys.StartHidden(helper, arguments, Sys.SystemDirectory);
                        if (helperProcess == null)
                        {
                            error = L.T("update.error.startHelper");
                            return false;
                        }
                        startTimeoutMs = HelperStartTimeoutMs;
                    }

                    try
                    {
                        int waitOutcome = WaitForHelperStart(helperProcess, readyEvent, failedEvent,
                            startTimeoutMs);
                        if (waitOutcome == 0) return true;
                        helperMayBeWaiting = waitOutcome == 3;
                        string reason = waitOutcome == 1
                            ? "helper reported an error before it was ready"
                            : (waitOutcome == 2
                                ? "helper exited before it reported ready"
                                : "helper did not report ready");
                        // A helper that timed out may already be waiting for this process
                        // to exit while holding the update lock. Write the cancel gate so
                        // it abandons the update immediately instead of keeping the lock
                        // for its full parent-exit budget, then terminate it when a handle
                        // is available (best effort: an elevated child may deny Kill).
                        // A helper that reported failure or already exited will not wait
                        // for a gate; writing one after it is gone would leave a stale
                        // "cancelled" file that the next update could mistake for its own.
                        StopStartedHelper(helperProcess, gateEventName, logPath, reason,
                            waitOutcome == 3, cancelWaitingGate);
                        if (waitOutcome == 1)
                        {
                            error = L.T("update.error.helperFailed");
                            return false;
                        }
                        error = L.T("update.error.startHelper");
                        return false;
                    }
                    finally
                    {
                        try { helperProcess.Dispose(); } catch (Exception) { }
                    }
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                AppendLog(logPath, "start helper failed: " + ex);
                return false;
            }
        }

        // Derive the ready-event name from the per-update staging path. The parent
        // creates the event before launching the helper; the helper opens it after
        // validating the target. This is a coordination signal, not a security
        // boundary, but it avoids an elevated helper creating a file through a
        // reparse point planted in the user-writable update directory.
        private static string HelperReadyEventName(string staging)
        {
            return HelperEventName(staging, "PiWebTrayHelperReady");
        }

        private static string HelperFailedEventName(string staging)
        {
            return HelperEventName(staging, "PiWebTrayHelperFailed");
        }

        private static string HelperEventName(string staging, string prefix)
        {
            try
            {
                string full = Path.GetFullPath(staging).ToLowerInvariant();
                using (SHA256 hash = SHA256.Create())
                {
                    byte[] bytes = hash.ComputeHash(Encoding.UTF8.GetBytes(full));
                    StringBuilder name = new StringBuilder(@"Local\" + prefix + "-");
                    for (int i = 0; i < 16; i++)
                        name.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
                    return name.ToString();
                }
            }
            catch (Exception)
            {
                return "";
            }
        }

        private static int WaitForHelperStart(Process helperProcess, EventWaitHandle readyEvent,
            EventWaitHandle failedEvent, int timeoutMs)
        {
            WaitHandle[] handles = new WaitHandle[] { readyEvent, failedEvent };
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (true)
            {
                long remaining = (long)(deadline - DateTime.UtcNow).TotalMilliseconds;
                if (remaining <= 0) return 3;
                int wait = (int)Math.Min(250L, Math.Max(1L, remaining));
                int index;
                try { index = WaitHandle.WaitAny(handles, wait); }
                catch (Exception) { return 3; }
                if (index == 0) return 0;
                if (index == 1) return 1;
                if (helperProcess != null)
                {
                    try
                    {
                        if (helperProcess.HasExited) return 2;
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        // Best-effort cancellation for a helper that did not complete the ready
        // handshake. The tray's normal cancel path uses the same gate format.
        internal static bool CancelWaitingHelperGate(string gatePath)
        {
            if (string.IsNullOrEmpty(gatePath)) return false;
            try
            {
                if (PathSafety.ContainsReparsePoint(gatePath)) return false;
                string directory = Path.GetDirectoryName(gatePath);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                if (File.Exists(gatePath)) File.Delete(gatePath);
                using (FileStream stream = new FileStream(gatePath, FileMode.CreateNew,
                    FileAccess.Write, FileShare.None))
                {
                    byte[] data = new UTF8Encoding(false).GetBytes("cancelled");
                    stream.Write(data, 0, data.Length);
                }
                return true;
            }
            catch (Exception)
            {
                try
                {
                    if (!PathSafety.ContainsReparsePoint(gatePath) && File.Exists(gatePath))
                        File.Delete(gatePath);
                }
                catch (Exception) { }
                return false;
            }
        }

        private static void StopStartedHelper(Process helperProcess, string gateEventName,
            string logPath, string reason, bool cancelGate, Func<bool> cancelWaitingGate)
        {
            AppendLog(logPath, reason);
            if (cancelGate)
            {
                bool cancelled = false;
                if (cancelWaitingGate != null)
                {
                    try { cancelled = cancelWaitingGate(); }
                    catch (Exception) { cancelled = false; }
                }
                if (!cancelled && !string.IsNullOrEmpty(gateEventName))
                    cancelled = CancelWaitingHelperGate(gateEventName);
                if (!cancelled)
                    AppendLog(logPath, "could not cancel waiting helper through gate");
                if (helperProcess != null)
                {
                    try
                    {
                        if (!helperProcess.HasExited)
                        {
                            helperProcess.Kill();
                            try { helperProcess.WaitForExit(2000); } catch (Exception) { }
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        // Consume a cancel gate that was written after the parent stopped waiting for
        // the ready handshake. The helper must exit without applying files or showing
        // a duplicate error, and must not leave the gate behind.
        private static bool GateCancelRequested(string gateEventName, string logPath)
        {
            if (string.IsNullOrEmpty(gateEventName) || !GateCancelled(gateEventName))
                return false;
            AppendLog(logPath, "update cancelled by the tray before ready");
            try { if (File.Exists(gateEventName)) File.Delete(gateEventName); }
            catch (Exception) { }
            return true;
        }

        private static bool SignalHelperFailed(string staging)
        {
            string eventName = HelperFailedEventName(staging);
            if (string.IsNullOrEmpty(eventName)) return false;
            try
            {
                using (EventWaitHandle failedEvent = EventWaitHandle.OpenExisting(eventName))
                {
                    failedEvent.Set();
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        // A failure before the ready handshake must wake the waiting tray instead of
        // blocking on a message box first (the tray would wait 30 s and show a second
        // error). Only a directly launched helper shows the dialog.
        private static int AbortBeforeReady(string staging, int parentPid, string logPath,
            string logLine, string title, string body)
        {
            if (!string.IsNullOrEmpty(logLine)) AppendLog(logPath, logLine);
            if (parentPid > 0 && SignalHelperFailed(staging)) return 1;
            MessageBox.Show(body, title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }

        private static bool SignalHelperReady(string staging, string logPath)
        {
            string eventName = HelperReadyEventName(staging);
            if (string.IsNullOrEmpty(eventName))
            {
                AppendLog(logPath, "cannot derive helper ready event name");
                return false;
            }
            try
            {
                using (EventWaitHandle readyEvent = EventWaitHandle.OpenExisting(eventName))
                {
                    readyEvent.Set();
                    return true;
                }
            }
            catch (Exception ex)
            {
                AppendLog(logPath, "cannot signal helper ready event: " + ex.Message);
                return false;
            }
        }

        internal static string BuildApplyArguments(string staging, string target, int parentPid,
            ApplyStartMode mode, bool elevated, string logPath, string language, string dataDir,
            string stagingHash, int port)
        {
            return BuildApplyArguments(staging, target, parentPid, mode, elevated, logPath,
                language, dataDir, stagingHash, port, "", "");
        }

        internal static string BuildApplyArguments(string staging, string target, int parentPid,
            ApplyStartMode mode, bool elevated, string logPath, string language, string dataDir,
            string stagingHash, int port, string zipPath, string zipChecksum,
            string gateEventName = null, string restartEnvironment = "")
        {
            string arguments = "--apply-update "
                + Shell.QuoteArg(staging) + " "
                + Shell.QuoteArg(target) + " "
                + parentPid.ToString(CultureInfo.InvariantCulture) + " "
                + ModeText(mode) + " "
                + (elevated ? "1" : "0") + " "
                + Shell.QuoteArg(logPath) + " "
                + Shell.QuoteArg(language ?? "") + " "
                + Shell.QuoteArg(dataDir) + " "
                + Shell.QuoteArg(stagingHash) + " "
                + port.ToString(CultureInfo.InvariantCulture);

            if (!string.IsNullOrEmpty(zipPath) && !string.IsNullOrEmpty(zipChecksum))
            {
                arguments += " " + Shell.QuoteArg(zipPath)
                    + " " + Shell.QuoteArg(zipChecksum);
            }
            if (!string.IsNullOrEmpty(gateEventName))
                arguments += " " + Shell.QuoteArg(gateEventName);
            if (!string.IsNullOrEmpty(restartEnvironment))
                arguments += " " + RestartEnvironmentOption + " "
                    + Shell.QuoteArg(restartEnvironment);
            return arguments;
        }

        internal static string ModeText(ApplyStartMode mode)
        {
            if (mode == ApplyStartMode.TrayOnly) return "tray-only";
            if (mode == ApplyStartMode.ServiceSilent) return "service-silent";
            return "tray";
        }

        internal static int Apply(string[] args)
        {
            string staging;
            string target;
            string logPath;
            string language;
            string dataDir;
            string stagingHash;
            string zipPath;
            string zipChecksum;
            string gateEventName;
            string restartEnvironmentText;
            int port;
            int parentPid;
            ApplyStartMode mode;
            bool originalElevated;

            if (!TryParseApplyArgsCore(args, out staging, out target, out parentPid,
                out mode, out originalElevated, out logPath, out language,
                out dataDir, out stagingHash, out port, out zipPath, out zipChecksum,
                out gateEventName, out restartEnvironmentText))
            {
                Application.EnableVisualStyles();
                MessageBox.Show(L.T("update.error.badArgs"), L.T("update.applyFailedTitle"),
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 2;
            }

            Dictionary<string, string> restartEnvironment =
                DecodeRestartEnvironment(restartEnvironmentText);
            L.Use(language);
            Application.EnableVisualStyles();

            // StartHelper always launches the installed helper, so its own directory
            // is the only installation it may replace. Check the target before any
            // file I/O, especially before writing the caller-supplied log path.
            string helperDirectory = SafeFullPath(Path.GetDirectoryName(Application.ExecutablePath))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string targetDirectory = target
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            // The helper may have been launched through an 8.3 name or a junction.
            // Compare the directory objects rather than an executable hard link in
            // some other directory.
            if (!PathSafety.SameDirectory(helperDirectory, targetDirectory))
            {
                // Do not write logPath before the target directory is verified.
                if (parentPid > 0 && SignalHelperFailed(staging)) return 1;
                MessageBox.Show(L.T("update.error.notInstallation"), L.T("update.applyFailedTitle"),
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }

            if (!Directory.Exists(target))
            {
                return AbortBeforeReady(staging, parentPid, logPath, "target directory missing",
                    L.T("update.applyFailedTitle"), L.T("update.error.targetMissing"));
            }

            // Defense in depth: Apply can also be invoked directly. Never let an
            // elevated helper replace files in a directory writable by standard users.
            // Pass the executable path: IsUserWritableInstall would otherwise inspect
            // the parent directory and skip the installation directory's own ACL.
            string targetExecutable = Path.Combine(target, "pi-web-tray.exe");
            if (Elevation.IsElevated() && Autostart.IsUserWritableInstall(targetExecutable))
            {
                return AbortBeforeReady(staging, parentPid, logPath,
                    "elevated apply refused for a user-writable installation: " + target,
                    L.T("update.applyFailedTitle"), L.T("update.error.writableInstall"));
            }

            // The log path is validated as a fixed update.log under dataDir or target
            // by TryParseApplyArgs. It is safe to write it only after the target has
            // been identified as the helper's own directory.
            AppendLog(logPath, "apply start (pid " + Sys.CurrentProcessId + ")");
            AppendLog(logPath, "staging: " + staging);
            if (zipPath.Length > 0) AppendLog(logPath, "archive: " + zipPath);
            AppendLog(logPath, "target : " + target);

            // Two helpers must never replace the same installation concurrently. The
            // lock is held through the backup/restart phase and is released when this
            // process exits or the apply attempt finishes.
            using (OperationLock updateLock = OperationLock.TryAcquire(
                OperationLock.UpdateName(targetDirectory)))
            {
                if (updateLock == null)
                {
                    AppendLog(logPath, "another update is already applying to this installation");
                    // The parent tray is still alive and waiting for ready/failed; let it
                    // report the failure instead of blocking on a helper dialog.
                    if (parentPid > 0 && SignalHelperFailed(staging)) return 1;
                    MessageBox.Show(L.T("update.error.busy"), L.T("update.applyFailedTitle"),
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                    // The tray that launched this helper has already exited. Do not
                    // leave the user without a tray just because another helper won
                    // the race; offer to start the existing installation.
                    OfferStartAfterFailure(target, mode, logPath, originalElevated, dataDir, restartEnvironment);
                    return 1;
                }

                try
                {
                    // The parent may have timed out behind a slow UAC prompt and written
                    // the cancel gate before this helper even acquired the lock. Check it
                    // before doing any more work, and again before signaling ready, so a
                    // late helper releases the lock and exits without a second dialog.
                    if (GateCancelRequested(gateEventName, logPath)) return 1;

                    // Validate the target before this process asks the parent to exit.
                    // The ready event below is the parent's signal that it is safe to
                    // stop the service and exit.
                    string readyReason;
                    if (!EnsureTargetInstallation(target, logPath, out readyReason))
                    {
                        return AbortBeforeReady(staging, parentPid, logPath,
                            "target validation failed: " + readyReason,
                            L.T("update.applyFailedTitle"),
                            Directory.Exists(target)
                                ? L.T("update.error.notInstallation")
                                : L.T("update.error.targetMissing"));
                    }
                    if (GateCancelRequested(gateEventName, logPath)) return 1;
                    if (parentPid > 0 && !SignalHelperReady(staging, logPath))
                    {
                        // The parent may have timed out and written the cancel gate
                        // after our second check but before it disposed the ready/failed
                        // events. Observe the gate again before reporting an error dialog.
                        if (GateCancelRequested(gateEventName, logPath)) return 1;
                        if (SignalHelperFailed(staging))
                        {
                            AppendLog(logPath, "could not signal helper ready event");
                            return 1;
                        }
                        MessageBox.Show(L.T("update.error.startHelper"),
                            L.T("update.applyFailedTitle"),
                            MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return 1;
                    }

                    // ExitApp can spend up to 45 seconds waiting for the stop
                    // worker, plus port/probe/kill grace before it exits. Keep this
                    // budget well above that path so a legitimate slow stop is not
                    // mistaken for a dead parent.
                    bool parentCancelled = false;
                    bool parentExited = WaitForParent(parentPid, HelperParentWaitTimeoutMs,
                        Application.ExecutablePath, gateEventName, out parentCancelled);
                    // The tray writes "cancelled" when its exit was blocked (for example
                    // by an open prompt). It already told the user why; leave silently
                    // instead of waiting for the timeout and showing a second error.
                    if (!string.IsNullOrEmpty(gateEventName)
                        && (parentCancelled || GateCancelled(gateEventName)))
                    {
                        AppendLog(logPath, "update cancelled by the tray");
                        try { if (File.Exists(gateEventName)) File.Delete(gateEventName); }
                        catch (Exception) { }
                        return 1;
                    }
                    if (!parentExited)
                    {
                        AppendLog(logPath, "parent did not exit");
                        MessageBox.Show(L.T("update.error.parentTimeout"), L.T("update.applyFailedTitle"),
                            MessageBoxButtons.OK, MessageBoxIcon.Error);
                        // The parent may have exited just after the timeout check.
                        // Do not leave the user without a tray in that case; if it
                        // is still alive, leave recovery to the running tray.
                        if (!Sys.ProcessAlive(parentPid))
                            OfferStartAfterFailure(target, mode, logPath, originalElevated, dataDir, restartEnvironment);
                        return 1;
                    }

                    if (!string.IsNullOrEmpty(gateEventName)
                        && !GateConfirmed(gateEventName))
                    {
                        AppendLog(logPath, "parent exited without confirming the update gate");
                        MessageBox.Show(L.T("update.error.notConfirmed"), L.T("update.applyFailedTitle"),
                            MessageBoxButtons.OK, MessageBoxIcon.Error);
                        // ExitApp has already stopped the service and exited. Without
                        // this recovery the user would be left with no tray at all.
                        OfferStartAfterFailure(target, mode, logPath, originalElevated, dataDir, restartEnvironment);
                        return 1;
                    }
                    // The gate has served its purpose. Remove it so a later update
                    // cannot mistake a stale file for a fresh confirmation.
                    try { if (File.Exists(gateEventName)) File.Delete(gateEventName); }
                    catch (Exception) { }

                    if (!Directory.Exists(target))
                    {
                        AppendLog(logPath, "target directory missing");
                        MessageBox.Show(L.T("update.error.targetMissing"), L.T("update.applyFailedTitle"),
                            MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return 1;
                    }

                    // Do not turn the elevated helper into a generic file copier: the target
                    // must already contain a real Pi Web Tray installation. This does not
                    // replace code signing, but it stops writes to unrelated protected
                    // directories when the helper is invoked with forged arguments.
                    string targetReason;
                    bool validInstallation = IsPiWebTrayInstallation(target, out targetReason);
                    if (!validInstallation && TryRecoverFromBackup(target, logPath))
                    {
                        AppendLog(logPath, "target recovered from a leftover backup");
                        validInstallation = IsPiWebTrayInstallation(target, out targetReason);
                    }
                    if (!validInstallation)
                    {
                        AppendLog(logPath, "target is not a Pi Web Tray installation: " + targetReason);
                        MessageBox.Show(L.T("update.error.notInstallation"), L.T("update.applyFailedTitle"),
                            MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return 1;
                    }

                    bool fromZip = zipPath.Length > 0;
                    if (!fromZip)
                    {
                        if (!Directory.Exists(staging))
                        {
                            AppendLog(logPath, "staging directory missing");
                            MessageBox.Show(L.T("update.error.noHelper"), L.T("update.applyFailedTitle"),
                                MessageBoxButtons.OK, MessageBoxIcon.Error);
                            OfferStartAfterFailure(target, mode, logPath, originalElevated, dataDir, restartEnvironment);
                            return 1;
                        }

                        if (!File.Exists(Path.Combine(staging, "pi-web-tray.exe")))
                        {
                            AppendLog(logPath, "staging executable missing");
                            MessageBox.Show(L.T("update.error.noHelper"), L.T("update.applyFailedTitle"),
                                MessageBoxButtons.OK, MessageBoxIcon.Error);
                            OfferStartAfterFailure(target, mode, logPath, originalElevated, dataDir, restartEnvironment);
                            return 1;
                        }
                    }

                    // A verified zip is extracted by the helper into a protected snapshot.
                    // The old staging path remains for compatibility with older helpers and
                    // tests; production starts the helper with the archive path/hash.
                    string snapshotError;
                    string snapshot = fromZip
                        ? SnapshotFromZip(zipPath, zipChecksum, target, logPath, out snapshotError)
                        : SnapshotStaging(staging, stagingHash, target, logPath, out snapshotError);
                    if (snapshot == null)
                    {
                        AppendLog(logPath, (fromZip ? "archive snapshot failed: " : "staging snapshot failed: ")
                            + (snapshotError ?? ""));
                        MessageBox.Show(fromZip
                                ? L.T("update.error.zipChanged")
                                : L.T("update.error.stagingChanged"),
                            L.T("update.applyFailedTitle"),
                            MessageBoxButtons.OK, MessageBoxIcon.Error);
                        OfferStartAfterFailure(target, mode, logPath, originalElevated, dataDir, restartEnvironment);
                        return 1;
                    }

                    try
                    {
                        // If ExitApp could not stop the old listener (slow taskkill, elevated
                        // process, or a failed CLI stop), starting a new tray now would only
                        // hit a port conflict. Do not copy anything until the port is free.
                        if (port > 0 && !Net.WaitPortClosed(port, 30000))
                        {
                            AppendLog(logPath, "service still owns port " + port + "; update aborted");
                            MessageBox.Show(L.T("update.error.serviceStillRunning", port),
                                L.T("update.applyFailedTitle"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                            OfferStartAfterFailure(target, mode, logPath, originalElevated, dataDir, restartEnvironment);
                            return 1;
                        }

                        UpdateCopyResult copy = CopyFiles(snapshot, target, logPath);
                        AppendLog(logPath, "copy complete");

                        // An elevated process creates files owned by its user, even
                        // in a protected installation directory. Restore the trusted
                        // owner before starting the replacement tray; otherwise the
                        // next administrator start/update refuses the installation.
                        if (Elevation.IsElevated())
                        {
                            string protectError;
                            bool protectedTarget = Autostart.ProtectInstallArtifacts(
                                target, out protectError);
                            if (protectedTarget)
                            {
                                protectedTarget = !Autostart.IsUserWritableInstall(
                                    Path.Combine(target, "pi-web-tray.exe"));
                                if (!protectedTarget) protectError = "installation remains writable";
                            }
                            if (!protectedTarget)
                            {
                                AppendLog(logPath, "post-copy ACL protection failed: " + protectError);
                                bool rolledBack = Rollback(copy.Backup, target, copy.Managed, logPath);
                                string message = L.T("update.applyFailedBody",
                                    protectError, logPath);
                                if (!rolledBack)
                                    message += Environment.NewLine + Environment.NewLine
                                        + L.T("update.rollbackBackup", copy.Backup);
                                MessageBox.Show(message, L.T("update.applyFailedTitle"),
                                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                                OfferStartAfterFailure(target, mode, logPath, originalElevated, dataDir, restartEnvironment);
                                return 1;
                            }
                            AppendLog(logPath, "installation ownership restored");
                        }

                        if (!Restart(target, mode, originalElevated, parentPid, logPath, dataDir, restartEnvironment))
                        {
                            bool rolledBack = Rollback(copy.Backup, target, copy.Managed, logPath);
                            string message = L.T("update.error.restart");
                            if (!rolledBack)
                                message += Environment.NewLine + Environment.NewLine
                                    + L.T("update.rollbackBackup", copy.Backup);
                            MessageBox.Show(message, L.T("update.applyFailedTitle"),
                                MessageBoxButtons.OK, MessageBoxIcon.Error);
                            OfferStartAfterFailure(target, mode, logPath, originalElevated, dataDir, restartEnvironment);
                            return 1;
                        }

                        // The helper is already elevated when needed, so it can remove
                        // older backups even though the de-elevated replacement tray
                        // cannot write to a protected installation directory.
                        // The current backup contains the helper's running image and
                        // cannot be deleted here. Hand it to a target-specific data
                        // directory with delete rights so the replacement tray can
                        // remove it after the service reaches a stable state.
                        MoveBackupForUserCleanup(copy.Backup, dataDir, logPath);
                        DeleteOldBackupsExcept(target, copy.Backup, logPath);
                        DeleteStaleStagingSnapshots(target, TimeSpan.FromMinutes(30));
                        CleanupStaleFiles(target, copy.Managed, logPath);
                        // Keep the verified backup until the new tray has reached a
                        // stable Running service (or a deliberate tray-only Stopped
                        // state). The helper can observe only process stability, not
                        // HTTP/service health; the new tray removes old backups later.
                        AppendLog(logPath, "restart requested; backup retained for recovery");
                        return 0;
                    }
                    finally
                    {
                        DeleteStagingSnapshot(snapshot);
                    }
                }
                catch (Exception ex)
                {
                    AppendLog(logPath, "apply failed: " + ex);
                    MessageBox.Show(L.T("update.applyFailedBody", ex.Message, logPath),
                        L.T("update.applyFailedTitle"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                    OfferStartAfterFailure(target, mode, logPath, originalElevated, dataDir, restartEnvironment);
                    return 1;
                }
            }
        }

        // Legacy path: copy the staging directory into a protected snapshot under the
        // target while denying writes to the source files, then verify the snapshot
        // against the hash the tray computed. New callers use SnapshotFromZip instead,
        // because the hash is computed after a user-writable extraction.
        private static string SnapshotStaging(string staging, string expectedHash, string target,
            string logPath, out string error)
        {
            error = "";
            string snapshot = Path.Combine(target, ".pi-web-tray-stage-" + Guid.NewGuid().ToString("N"));
            try
            {
                if (PathSafety.ContainsReparsePoint(target))
                    throw new InvalidDataException("update target is a reparse point");
                Directory.CreateDirectory(snapshot);
                if (PathSafety.ContainsReparsePoint(snapshot))
                    throw new InvalidDataException("update snapshot is a reparse point");
                ProtectOwnerForUpdate(snapshot, true);

                long totalBytes = 0;
                foreach (string source in Directory.GetFiles(staging, "*", SearchOption.AllDirectories))
                {
                    string relative = RelativePath(staging, source);
                    if (ShouldSkip(relative)) continue;
                    if (PathSafety.ContainsReparsePoint(source))
                        throw new InvalidDataException("staging contains a reparse point: " + relative);

                    string destination = Path.Combine(snapshot, relative);
                    if (PathSafety.ContainsReparsePoint(destination))
                        throw new InvalidDataException("staging destination is a reparse point: " + relative);
                    string parent = Path.GetDirectoryName(destination);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        bool parentExisted = Directory.Exists(parent);
                        Directory.CreateDirectory(parent);
                        if (!parentExisted) ProtectOwnerForUpdate(parent, true);
                    }

                    using (FileStream input = new FileStream(source, FileMode.Open,
                        FileAccess.Read, FileShare.Read))
                    {
                        // The staging directory is user-writable. Verify the file
                        // object the helper actually opened, not only the path that
                        // was checked above; a hard link or a link swapped into
                        // place afterwards must not copy a protected file here.
                        if (!LogHost.HandleMatchesExpectedPath(input, source))
                            throw new InvalidDataException("staging source changed: " + relative);
                        if (PathSafety.HasMultipleLinks(input.SafeFileHandle))
                            throw new InvalidDataException("staging source has multiple links: " + relative);

                        using (FileStream output = new FileStream(destination, FileMode.CreateNew,
                            FileAccess.Write, FileShare.None))
                        {
                            byte[] buffer = new byte[81920];
                            int read;
                            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                totalBytes += read;
                                if (totalBytes > MaxDownloadBytes)
                                    throw new InvalidDataException("staging is larger than the download limit");
                                output.Write(buffer, 0, read);
                            }
                        }
                    }
                    ProtectOwnerForUpdate(destination, false);
                }

                string actual = ComputeStagingHash(snapshot);
                if (!string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    error = L.T("update.error.stagingChanged");
                    AppendLog(logPath, "staging snapshot hash mismatch: expected " + expectedHash
                        + ", got " + actual);
                    DeleteStagingSnapshot(snapshot);
                    return null;
                }
                // This snapshot lives inside the installation directory. Repair its
                // owner now, before a crash or power loss can leave the next elevated
                // start refusing an otherwise protected installation.
                if (Elevation.IsElevated())
                {
                    string protectError;
                    if (!Autostart.ProtectInstallArtifacts(snapshot, out protectError))
                    {
                        error = protectError;
                        AppendLog(logPath, "staging snapshot owner repair failed: " + protectError);
                        DeleteStagingSnapshot(snapshot);
                        return null;
                    }
                }
                return snapshot;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                AppendLog(logPath, "staging snapshot failed: " + ex);
                DeleteStagingSnapshot(snapshot);
                return null;
            }
        }

        // Copy the verified zip into the protected target first, hash the copy, and
        // extract from that copy. The user-writable zip/staging cannot change the
        // bytes the helper authenticates and extracts.
        private static string SnapshotFromZip(string zipPath, string expectedHash, string target,
            string logPath, out string error)
        {
            error = "";
            string zipSnapshot = Path.Combine(target,
                ".pi-web-tray-stage-zip-" + Guid.NewGuid().ToString("N"));
            string snapshot = Path.Combine(target,
                ".pi-web-tray-stage-" + Guid.NewGuid().ToString("N"));
            bool success = false;
            try
            {
                if (PathSafety.ContainsReparsePoint(zipPath))
                    throw new InvalidDataException("update archive is a reparse point");
                if (PathSafety.ContainsReparsePoint(target))
                    throw new InvalidDataException("update target is a reparse point");

                Directory.CreateDirectory(target);
                if (PathSafety.ContainsReparsePoint(zipSnapshot))
                    throw new InvalidDataException("update archive snapshot is a reparse point");
                using (FileStream input = new FileStream(zipPath, FileMode.Open,
                    FileAccess.Read, FileShare.Read))
                {
                    // The archive path is user-writable. Verify the opened file
                    // object so a hard link or a link swapped in after the path
                    // check cannot make this elevated helper read and copy an
                    // arbitrary protected file.
                    if (!LogHost.HandleMatchesExpectedPath(input, zipPath))
                        throw new InvalidDataException("update archive changed while opening");
                    if (PathSafety.HasMultipleLinks(input.SafeFileHandle))
                        throw new InvalidDataException("update archive has multiple links");

                    using (FileStream output = new FileStream(zipSnapshot, FileMode.CreateNew,
                        FileAccess.Write, FileShare.None))
                    {
                        byte[] buffer = new byte[81920];
                        long totalBytes = 0;
                        int read;
                        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            totalBytes += read;
                            if (totalBytes > MaxDownloadBytes)
                                throw new InvalidDataException("update archive is larger than the download limit");
                            output.Write(buffer, 0, read);
                        }
                    }
                }
                ProtectOwnerForUpdate(zipSnapshot, false);

                string actual = ComputeSha256(zipSnapshot);
                if (!string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    error = L.T("update.error.zipChanged");
                    AppendLog(logPath, "zip snapshot hash mismatch: expected " + expectedHash
                        + ", got " + actual);
                    return null;
                }
                Directory.CreateDirectory(snapshot);
                if (PathSafety.ContainsReparsePoint(snapshot))
                    throw new InvalidDataException("update snapshot is a reparse point");
                ProtectOwnerForUpdate(snapshot, true);
                Extract(zipSnapshot, snapshot, true);
                if (!File.Exists(Path.Combine(snapshot, "pi-web-tray.exe")))
                {
                    error = L.T("update.error.noHelper");
                    AppendLog(logPath, "update archive has no pi-web-tray.exe");
                    return null;
                }
                if (Elevation.IsElevated())
                {
                    string protectError;
                    if (!Autostart.ProtectInstallArtifacts(snapshot, out protectError))
                    {
                        error = protectError;
                        AppendLog(logPath, "extracted snapshot owner repair failed: " + protectError);
                        return null;
                    }
                }

                success = true;
                return snapshot;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                AppendLog(logPath, "zip snapshot failed: " + ex);
                return null;
            }
            finally
            {
                try { if (File.Exists(zipSnapshot)) File.Delete(zipSnapshot); } catch (Exception) { }
                if (!success) DeleteStagingSnapshot(snapshot);
            }
        }

        private static void DeleteStagingSnapshot(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && Directory.Exists(path)
                    && !PathSafety.ContainsReparsePoint(path))
                {
                    PathSafety.DeleteTreeSafe(path);
                }
            }
            catch (Exception)
            {
            }
        }

        // A previous update can crash between moving pi-web-tray.exe into its backup and
        // copying the new one: the target then has no executable, every later update is
        // rejected by the installation check, and DeleteOldBackups would eventually remove
        // the leftover backup (the only surviving copy). Roll it back so this and future
        // updates work again without manual recovery.
        private static bool TryRecoverFromBackup(string target, string logPath)
        {
            try
            {
                // Only the known crash shape is safe to repair: the target lost its
                // executable between moving it to the backup and copying the new one.
                // Do not turn recovery into a generic "restore any backup" operation.
                if (File.Exists(Path.Combine(target, "pi-web-tray.exe"))) return false;

                string[] backups = Directory.GetDirectories(target, ".pi-web-tray-backup-*");
                // Prefer a complete snapshot, then the newest one. Alphabetical
                // ordering could otherwise restore an older or interrupted copy.
                bool hasComplete = false;
                foreach (string backup in backups)
                {
                    if (File.Exists(CompleteMarker(backup))) hasComplete = true;
                }
                Array.Sort(backups, delegate (string left, string right)
                {
                    bool leftComplete = File.Exists(CompleteMarker(left));
                    bool rightComplete = File.Exists(CompleteMarker(right));
                    if (leftComplete != rightComplete) return leftComplete ? -1 : 1;
                    int byTime = Directory.GetLastWriteTimeUtc(right)
                        .CompareTo(Directory.GetLastWriteTimeUtc(left));
                    if (byTime != 0) return byTime;
                    return StringComparer.OrdinalIgnoreCase.Compare(left, right);
                });
                foreach (string backup in backups)
                {
                    // Never fall through to a partially copied snapshot when a
                    // complete one is available; a failed restore should not make
                    // the target less recoverable.
                    if (hasComplete && !File.Exists(CompleteMarker(backup))) continue;
                    string reason;
                    if (!IsPiWebTrayInstallation(backup, out reason)) continue;
                    AppendLog(logPath, "target incomplete; recovering from " + backup);
                    if (Rollback(backup, target, new List<string>(), logPath)) return true;
                }
            }
            catch (Exception ex)
            {
                AppendLog(logPath, "backup recovery failed: " + ex.Message);
            }
            return false;
        }

        // Validate the target and recover only from the known interrupted-copy
        // shape. Used before the parent is allowed to exit and again after the gate.
        private static bool EnsureTargetInstallation(string target, string logPath, out string reason)
        {
            reason = "";
            if (!Directory.Exists(target))
            {
                reason = "target directory missing";
                return false;
            }

            if (IsPiWebTrayInstallation(target, out reason)) return true;
            if (TryRecoverFromBackup(target, logPath))
            {
                AppendLog(logPath, "target recovered from a leftover backup");
                if (IsPiWebTrayInstallation(target, out reason)) return true;
            }
            return false;
        }

        internal static bool IsPiWebTrayInstallation(string target, out string reason)
        {
            reason = "";
            try
            {
                string targetExe = Path.Combine(target, "pi-web-tray.exe");
                if (!File.Exists(targetExe))
                {
                    reason = "pi-web-tray.exe is missing";
                    return false;
                }

                FileVersionInfo info = FileVersionInfo.GetVersionInfo(targetExe);
                if (!string.Equals(info.ProductName, "Pi Web Tray", StringComparison.Ordinal))
                {
                    reason = "product name is '" + info.ProductName + "'";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                return false;
            }
        }

        private static void OfferStartAfterFailure(string target, ApplyStartMode mode, string logPath,
            bool originalElevated, string dataDir,
            IDictionary<string, string> restartEnvironment)
        {
            mode = HonorServiceStopRequest(mode, dataDir, logPath);
            try
            {
                string exe = Path.Combine(target, "pi-web-tray.exe");
                if (!File.Exists(exe)) return;

                DialogResult answer = MessageBox.Show(
                    L.T("update.startAfterFailureBody"),
                    L.T("update.applyFailedTitle"),
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button1);
                if (answer != DialogResult.Yes) return;

                string args = mode == ApplyStartMode.TrayOnly ? "--tray-only"
                    : mode == ApplyStartMode.ServiceSilent ? "--start-no-open" : "";

                // The helper usually runs elevated only because the installation
                // directory is protected. Do not silently leave an elevated tray
                // running after a failed update. Use Explorer's medium token exactly
                // like Updater.Restart; custom PI_WEB_TRAY_* overrides are copied into
                // the restart command.
                bool customEnvironment = HasCustomEnvironment()
                    || (restartEnvironment != null && restartEnvironment.Count > 0);
                if (!originalElevated && Elevation.IsElevated())
                {
                    try
                    {
                        HashSet<int> baselinePids = SnapshotTrayPids(exe);
                        bool started = false;
                        if (args.Length == 0 && !customEnvironment)
                        {
                            ProcessStartInfo viaExplorer = new ProcessStartInfo();
                            viaExplorer.FileName = ExplorerExe();
                            viaExplorer.Arguments = Shell.QuoteArg(exe);
                            viaExplorer.WorkingDirectory = target;
                            viaExplorer.UseShellExecute = true;
                            using (Process tray = Process.Start(viaExplorer))
                            {
                                started = tray != null;
                            }
                        }
                        else
                        {
                            started = LaunchViaExplorerCommand(target, args, logPath,
                                restartEnvironment) != null;
                        }

                        if (started)
                        {
                            // Explorer can accept the request and still fail to run the
                            // script. Observe a newly created, verified tray process
                            // before trusting it; otherwise a failed update would leave
                            // no tray at all while claiming success.
                            int newPid;
                            if (WaitForVerifiedTray(dataDir, 0, 5000, exe, baselinePids,
                                    StandardUserStableMilliseconds, null, out newPid))
                            {
                                AppendLog(logPath, "started after failure via explorer: pid=" + newPid);
                                return;
                            }
                            AppendLog(logPath, "explorer start after failure was not observed; falling back");
                        }
                        else
                        {
                            AppendLog(logPath, "explorer start after failure was not started; falling back");
                        }
                    }
                    catch (Exception explorerError)
                    {
                        // If Explorer is unavailable or refuses the launch, still make
                        // one direct attempt so a failed update cannot strand the user.
                        AppendLog(logPath, "explorer start after failure failed: " + explorerError);
                    }
                }

                if (!CanStartDirectly(originalElevated, Elevation.IsElevated()))
                {
                    AppendLog(logPath,
                        "de-elevated start after failure unavailable; refusing an elevated direct start");
                    return;
                }

                HashSet<int> directBaseline = SnapshotTrayPids(exe);
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = exe;
                psi.Arguments = args;
                psi.WorkingDirectory = target;
                psi.UseShellExecute = restartEnvironment == null
                    || restartEnvironment.Count == 0;
                ApplyRestartEnvironment(psi, restartEnvironment);
                using (Process tray = Process.Start(psi))
                {
                    if (tray == null)
                    {
                        AppendLog(logPath, "start after failure returned no process");
                        return;
                    }
                    int newPid;
                    if (!WaitForVerifiedTray(dataDir, 0, 5000, exe, directBaseline,
                            StandardUserStableMilliseconds, tray, out newPid))
                    {
                        AppendLog(logPath, "direct start after failure was not verified; stopping it");
                        try
                        {
                            if (!tray.HasExited)
                            {
                                tray.Kill();
                                try { tray.WaitForExit(2000); } catch (Exception) { }
                            }
                        }
                        catch (Exception)
                        {
                        }
                        return;
                    }
                }
                AppendLog(logPath, "started after failure: " + exe + " " + args);
            }
            catch (Exception ex)
            {
                AppendLog(logPath, "start after failure failed: " + ex);
            }
        }

        internal static bool TryParseApplyArgs(string[] args, out string staging, out string target,
            out int parentPid, out ApplyStartMode mode, out bool originalElevated,
            out string logPath, out string language, out string dataDir, out string stagingHash)
        {
            int port;
            return TryParseApplyArgs(args, out staging, out target, out parentPid, out mode,
                out originalElevated, out logPath, out language, out dataDir, out stagingHash,
                out port);
        }

        internal static bool TryParseApplyArgs(string[] args, out string staging, out string target,
            out int parentPid, out ApplyStartMode mode, out bool originalElevated,
            out string logPath, out string language, out string dataDir, out string stagingHash,
            out int port)
        {
            string zipPath;
            string zipChecksum;
            return TryParseApplyArgs(args, out staging, out target, out parentPid, out mode,
                out originalElevated, out logPath, out language, out dataDir, out stagingHash,
                out port, out zipPath, out zipChecksum);
        }

        internal static bool TryParseApplyArgs(string[] args, out string staging, out string target,
            out int parentPid, out ApplyStartMode mode, out bool originalElevated,
            out string logPath, out string language, out string dataDir, out string stagingHash,
            out int port, out string zipPath, out string zipChecksum)
        {
            string gateEventName;
            return TryParseApplyArgs(args, out staging, out target, out parentPid, out mode,
                out originalElevated, out logPath, out language, out dataDir, out stagingHash,
                out port, out zipPath, out zipChecksum, out gateEventName);
        }

        internal static bool TryParseApplyArgs(string[] args, out string staging, out string target,
            out int parentPid, out ApplyStartMode mode, out bool originalElevated,
            out string logPath, out string language, out string dataDir, out string stagingHash,
            out int port, out string zipPath, out string zipChecksum, out string gateEventName)
        {
            string ignored;
            return TryParseApplyArgsCore(args, out staging, out target, out parentPid, out mode,
                out originalElevated, out logPath, out language, out dataDir, out stagingHash,
                out port, out zipPath, out zipChecksum, out gateEventName, out ignored);
        }

        internal static bool TryParseApplyArgsCore(string[] args, out string staging,
            out string target, out int parentPid, out ApplyStartMode mode,
            out bool originalElevated, out string logPath, out string language,
            out string dataDir, out string stagingHash, out int port, out string zipPath,
            out string zipChecksum, out string gateEventName, out string restartEnvironment)
        {
            staging = "";
            target = "";
            logPath = "";
            language = "";
            dataDir = "";
            stagingHash = "";
            zipPath = "";
            zipChecksum = "";
            gateEventName = "";
            restartEnvironment = "";
            port = 0;
            parentPid = 0;
            mode = ApplyStartMode.Tray;
            originalElevated = false;

            int index = -1;
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--apply-update", StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    break;
                }
            }
            if (index < 0) return false;

            // The staging hash is mandatory. The port was added after the hash, the
            // verified zip path/checksum after the port, and the optional exit gate
            // after those. Older helper calls remain valid for compatibility. A
            // trailing --restart-env block was added after the gate.
            int tail = args.Length - index - 1;
            if (tail >= 2 && string.Equals(args[index + tail - 1],
                    RestartEnvironmentOption, StringComparison.OrdinalIgnoreCase))
            {
                restartEnvironment = args[index + tail];
                if (restartEnvironment.Length == 0) return false;
                tail -= 2;
            }
            bool hasPort = tail == 10 || tail == 11 || tail == 12 || tail == 13;
            bool hasZip = tail == 12 || tail == 13;
            bool hasGate = tail == 11 || tail == 13;
            if (tail != 9 && tail != 10 && tail != 11 && tail != 12 && tail != 13)
                return false;

            staging = args[index + 1];
            target = args[index + 2];
            if (!int.TryParse(args[index + 3], NumberStyles.Integer, CultureInfo.InvariantCulture, out parentPid)
                || parentPid < 0)
            {
                return false;
            }

            string modeText = args[index + 4];
            if (string.Equals(modeText, "tray", StringComparison.OrdinalIgnoreCase)) mode = ApplyStartMode.Tray;
            else if (string.Equals(modeText, "tray-only", StringComparison.OrdinalIgnoreCase)) mode = ApplyStartMode.TrayOnly;
            else if (string.Equals(modeText, "service-silent", StringComparison.OrdinalIgnoreCase)) mode = ApplyStartMode.ServiceSilent;
            else return false;

            originalElevated = string.Equals(args[index + 5], "1", StringComparison.Ordinal);
            logPath = args[index + 6];
            language = args[index + 7];
            dataDir = args[index + 8];
            stagingHash = args[index + 9];
            if (stagingHash.Length != 64 || !IsHexHash(stagingHash)) return false;
            if (hasPort
                && (!int.TryParse(args[index + 10], NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out port)
                    || port < 0 || port > 65535))
            {
                return false;
            }
            if (hasZip)
            {
                zipPath = args[index + 11];
                zipChecksum = args[index + 12];
                if (zipPath.Length == 0 || zipChecksum.Length != 64
                    || !IsHexHash(zipChecksum))
                {
                    return false;
                }
            }
            if (hasGate)
            {
                gateEventName = args[index + (hasZip ? 13 : 11)];
                if (gateEventName.Length == 0) return false;
            }

            // The helper is elevated. Keep its log and staging inside the installation's
            // data/target roots so forged arguments cannot turn AppendLog into an
            // arbitrary elevated file writer.
            staging = SafeFullPath(staging);
            target = SafeFullPath(target);
            logPath = SafeFullPath(logPath);
            dataDir = SafeFullPath(dataDir);
            if (staging.Length == 0 || target.Length == 0 || dataDir.Length == 0
                || logPath.Length == 0)
            {
                return false;
            }

            // The helper writes the log before it can trust most of the payload. Do not
            // let a forged argument turn that into an arbitrary file writer: only the
            // fixed update.log name is accepted, and never in a system directory.
            if (!string.Equals(Path.GetFileName(logPath), "update.log",
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (Config.IsSystemDirectory(dataDir)) return false;
            if (!IsPathUnder(logPath, dataDir) && !IsPathUnder(logPath, target))
                return false;

            // Staging must live under the data directory's update folder, which is the
            // layout Prepare always creates. Reject arbitrary staging roots and
            // reparse-point paths that could redirect an elevated write.
            string updateRoot = SafeFullPath(Path.Combine(dataDir, "update"));
            if (!IsPathUnder(staging, updateRoot)) return false;
            if (gateEventName.Length > 0)
            {
                gateEventName = SafeFullPath(gateEventName);
                if (gateEventName.Length == 0 || !IsPathUnder(gateEventName, updateRoot))
                    return false;
                if (PathSafety.ContainsReparsePoint(gateEventName)) return false;
            }
            if (zipPath.Length > 0)
            {
                zipPath = SafeFullPath(zipPath);
                if (zipPath.Length == 0 || !File.Exists(zipPath)) return false;
                if (!IsPathUnder(zipPath, updateRoot)) return false;
                if (PathSafety.ContainsReparsePoint(zipPath)) return false;
            }
            if (PathSafety.ContainsReparsePoint(dataDir)
                || PathSafety.ContainsReparsePoint(logPath)
                || PathSafety.ContainsReparsePoint(staging))
            {
                return false;
            }
            return true;
        }

        private static bool IsHexHash(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length != 64) return false;
            foreach (char c in value)
            {
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) return false;
            }
            return true;
        }

        private static bool IsPathUnder(string path, string root)
        {
            try
            {
                string fullPath = Path.GetFullPath(path)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string fullRoot = Path.GetFullPath(root)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static bool GateConfirmed(string path)
        {
            return GateHasText(path, "confirmed");
        }

        // A cancel signal only makes the helper abandon the update (fail-safe); it
        // never authorizes replacing files. It uses the same validation as the
        // confirmation so a reparse point or overlong file cannot be trusted.
        internal static bool GateCancelled(string path)
        {
            return GateHasText(path, "cancelled");
        }

        private static bool GateHasText(string path, string expected)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)
                    || PathSafety.ContainsReparsePoint(path))
                    return false;
                FileInfo info = new FileInfo(path);
                if (!info.Exists || info.Length > 64) return false;
                // Share read/write/delete: the helper polls this file while the tray
                // may still replace or delete it. A sharing violation must not make
                // a valid confirmation look missing.
                using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8, true))
                {
                    if (stream.Length > 64) return false;
                    return string.Equals(reader.ReadToEnd().Trim(),
                        expected, StringComparison.Ordinal);
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Waits for the parent tray to exit. Polls in short slices so a cancel gate
        // written while the parent is alive (blocked in a prompt) is noticed at once.
        // Returns true when the parent is gone (or the PID was reused); cancelled is
        // set and false returned when the gate asks the helper to give up.
        internal static bool WaitForParent(int pid, int timeoutMs, string expectedExe,
            string gatePath, out bool cancelled)
        {
            cancelled = false;
            if (pid <= 0) return true;

            try
            {
                // Open one handle to the original process. Polling by PID is wrong:
                // if the tray exits and Windows reuses its PID, a later lookup can
                // wait for an unrelated process and abort a valid update.
                using (Process parent = Process.GetProcessById(pid))
                {
                    // A different image path is not automatically proof that the
                    // parent exited: the same file can be reached through a symlink,
                    // junction, or 8.3 short name. Compare file identity, and only
                    // treat an unrelated image as a reused PID. If the image cannot
                    // be inspected, keep the handle and wait; never copy files while
                    // the real parent may still be alive.
                    if (!string.IsNullOrEmpty(expectedExe))
                    {
                        try
                        {
                            string image = NativeProcess.ImagePath(pid);
                            if (!string.IsNullOrEmpty(image)
                                && !PathSafety.SameFile(image, expectedExe))
                            {
                                return true;
                            }
                        }
                        catch (Exception)
                        {
                        }
                    }
                    try
                    {
                        if (parent.HasExited) return true;
                    }
                    catch (Exception)
                    {
                        return false;
                    }
                    if (timeoutMs <= 0) return false;

                    Stopwatch elapsed = Stopwatch.StartNew();
                    while (true)
                    {
                        long remaining = timeoutMs - elapsed.ElapsedMilliseconds;
                        if (remaining <= 0) return parent.HasExited;
                        int slice = (int)Math.Min(250L, remaining);
                        if (slice <= 0) slice = 1;
                        if (parent.WaitForExit(slice)) return true;
                        if (!string.IsNullOrEmpty(gatePath) && GateCancelled(gatePath))
                        {
                            cancelled = true;
                            return false;
                        }
                    }
                }
            }
            catch (ArgumentException)
            {
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
