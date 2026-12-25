// Pi Web Tray — restart the new tray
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
        // The state file is written very early in TrayApp's constructor. Observe the
        // new process long enough that an immediate crash in the new release is
        // not mistaken for a successful update before the new tray's backup cleanup.
        private const int StableTrayMilliseconds = 5000;

        // A standard-user replacement is started while the old tray is still alive,
        // so its first observable state is a new process waiting on the instance
        // mutex. A shorter stability window is enough to reject an immediate crash.
        private const int StandardUserProbeMilliseconds = 10000;
        private const int StandardUserStableMilliseconds = 1000;

        // A standard-user tray must not fall back to a direct child from an elevated
        // helper: Process.Start inherits the helper's full token, even without the
        // runas verb. Direct starts are allowed only when the original tray was
        // elevated or the helper itself is not elevated.
        internal static bool CanStartDirectly(bool originalElevated, bool helperElevated)
        {
            return originalElevated || !helperElevated;
        }

        // A --stop/--quit that arrives after the tray has handed control to the
        // helper cannot update the already-fixed start mode. Honour the persistent
        // user-stop marker at the last moment instead of resurrecting the service.
        private static ApplyStartMode HonorServiceStopRequest(ApplyStartMode mode,
            string dataDir, string logPath)
        {
            if (mode == ApplyStartMode.TrayOnly
                || !TrayState.ServiceStopRequested(dataDir))
                return mode;
            AppendLog(logPath, "service stop requested during update; restarting tray-only");
            return ApplyStartMode.TrayOnly;
        }

        private static readonly string[] RestartEnvironmentNames = new string[]
        {
            "PI_WEB_TRAY_INSTANCE", "PI_WEB_TRAY_PORT", "PI_WEB_TRAY_LANG",
            "PI_WEB_TRAY_HOME", "PI_WEB_TRAY_PORTABLE",
            "PI_WEB_TRAY_NO_NODE", "PI_WEB_TRAY_NO_PIWEB", "PI_WEB_TRAY_NO_PICLI"
        };

        // The block is passed on the helper command line, not through a
        // user-writable file. A process of the same user cannot modify the command
        // line of an already-created helper process.
        private const string RestartEnvironmentOption = "--restart-env";

        private static bool Restart(string target, ApplyStartMode mode, bool originalElevated,
            int parentPid, string logPath, string dataDir,
            IDictionary<string, string> restartEnvironment)
        {
            mode = HonorServiceStopRequest(mode, dataDir, logPath);
            string exe = Path.Combine(target, "pi-web-tray.exe");
            string arguments = mode == ApplyStartMode.TrayOnly ? "--tray-only"
                : mode == ApplyStartMode.ServiceSilent ? "--start-no-open" : "";
            bool helperElevated = Elevation.IsElevated();

            // An elevated helper would normally create an elevated child. Let Explorer
            // launch it with the logged-on user's medium token, then confirm that the
            // new tray wrote its state file. PI_WEB_TRAY_* overrides are copied into
            // the restart command because Explorer itself does not inherit them. If the
            // launch is not observable, fall back to a direct start.
            bool hasRestartEnvironment = restartEnvironment != null
                && restartEnvironment.Count > 0;
            bool customEnvironment = HasCustomEnvironment() || hasRestartEnvironment;
            if (!originalElevated && helperElevated)
            {
                string cmdPath = null;
                HashSet<int> baselinePids = SnapshotTrayPids(exe);
                HashSet<int> verificationBaseline = new HashSet<int>(baselinePids);
                try
                {
                    if (arguments.Length == 0 && !customEnvironment)
                    {
                        AppendLog(logPath, "restart via explorer (de-elevate)");
                        ProcessStartInfo viaExplorer = new ProcessStartInfo();
                        viaExplorer.FileName = ExplorerExe();
                        viaExplorer.Arguments = Shell.QuoteArg(exe);
                        viaExplorer.WorkingDirectory = target;
                        viaExplorer.UseShellExecute = true;
                        using (Process explorer = Process.Start(viaExplorer))
                        {
                        }
                    }
                    else
                    {
                        cmdPath = LaunchViaExplorerCommand(target, arguments, logPath,
                            restartEnvironment);
                    }

                    if ((arguments.Length == 0 && !customEnvironment) || cmdPath != null)
                    {
                        int newPid;
                        if (WaitForVerifiedTray(dataDir, parentPid, 10000, exe,
                                verificationBaseline, StableTrayMilliseconds, null, out newPid))
                        {
                            AppendLog(logPath,
                                "new tray observed after explorer restart: pid=" + newPid);
                            return true;
                        }
                        // A held instance mutex is not proof that the replacement tray
                        // started: another user or a stale/hung process can own it.
                        // Report failure so the caller rolls back instead of accepting
                        // an unverified restart. Terminate any new process that matches
                        // this restart command so it cannot wait on the old tray's mutex.
                        StopUnverifiedTrayProcesses(exe, baselinePids, arguments);
                        AppendLog(logPath,
                            "explorer restart not observed as a verified tray process");
                    }
                }
                catch (Exception ex)
                {
                    AppendLog(logPath, "explorer restart failed: " + ex.Message);
                }
                finally
                {
                    if (cmdPath != null)
                    {
                        try { File.Delete(cmdPath); } catch (Exception) { }
                    }
                }
            }

            if (!CanStartDirectly(originalElevated, helperElevated))
            {
                AppendLog(logPath,
                    "de-elevated restart unavailable; refusing to start an elevated replacement");
                return false;
            }

            try
            {
                AppendLog(logPath, "restart: " + exe + " " + arguments);
                HashSet<int> baselinePids = SnapshotTrayPids(exe);
                ProcessStartInfo direct = new ProcessStartInfo();
                direct.FileName = exe;
                direct.Arguments = arguments;
                direct.WorkingDirectory = target;
                // EnvironmentVariables are honored only without ShellExecute.
                direct.UseShellExecute = !hasRestartEnvironment;
                ApplyRestartEnvironment(direct, restartEnvironment);
                using (Process tray = Process.Start(direct))
                {
                    if (tray == null) return false;
                    int newPid;
                    if (WaitForVerifiedTray(dataDir, parentPid, 15000, exe,
                            baselinePids, StableTrayMilliseconds, tray, out newPid))
                    {
                        AppendLog(logPath, "new tray verified: pid=" + newPid);
                        return true;
                    }
                    try
                    {
                        int trayPid = tray.Id;
                        if (Sys.ProcessAlive(trayPid))
                        {
                            AppendLog(logPath,
                                "direct restart did not produce a verified tray process; stopping it");
                            DateTime trayStart = Sys.ProcessStartTime(trayPid);
                            Sys.KillTree(trayPid, trayStart, tray, true);
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
                AppendLog(logPath, "new tray did not start");
                return false;
            }
            catch (Exception ex)
            {
                AppendLog(logPath, "restart failed: " + ex);
                return false;
            }
        }

        internal static bool TrayInstanceRunning()
        {
            Mutex mutex = null;
            try
            {
                mutex = new Mutex(false, Instance.MutexName);
                if (!mutex.WaitOne(0)) return true;
                try { mutex.ReleaseMutex(); } catch (Exception) { }
                return false;
            }
            catch (AbandonedMutexException)
            {
                // The previous owner died while holding the lock; no live tray.
                try { if (mutex != null) mutex.ReleaseMutex(); } catch (Exception) { }
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                // Another user's tray owns the instance; absence of our state file
                // is not proof that starting another copy is safe.
                return true;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (mutex != null)
                {
                    try { mutex.Dispose(); } catch (Exception) { }
                }
            }
        }

        private static HashSet<int> SnapshotTrayPids(string expectedExe)
        {
            HashSet<int> result = new HashSet<int>();
            if (string.IsNullOrEmpty(expectedExe)) return result;
            try
            {
                string exeName = Path.GetFileName(expectedExe);
                foreach (int pid in NativeProcess.FindSessionProcessIds(exeName,
                             Sys.CurrentSessionId))
                {
                    if (IsExpectedTrayProcess(pid, expectedExe)) result.Add(pid);
                }
            }
            catch (Exception)
            {
            }
            return result;
        }

        // Wait until a tray process that was not running before the restart is
        // observable and still healthy after the stability window. A candidate can
        // come from the new process list (exe + session verified) or from the state
        // file written by the new tray, but every PID is checked against the full
        // executable path and the current Windows session.
        // Verify a process handle returned by a direct/elevated start. The replacement
        // process waits on the old tray's mutex until this tray exits, so it cannot
        // write its state file yet. Confirm PID, image path and Windows session stay
        // valid for a stability window instead of accepting StartHidden/RunElevated
        // merely because Process.Start returned.
        internal static bool WaitForStartedTrayProcess(Process process, string expectedExe,
            int timeoutMs, int stableMs, out int pid, out string error)
        {
            pid = 0;
            error = "";
            if (process == null)
            {
                error = "no process handle";
                return false;
            }
            try { pid = process.Id; }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            if (pid <= 0)
            {
                error = "invalid process id";
                return false;
            }
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            DateTime stableSince = DateTime.MinValue;
            string lastReason = "timed out waiting for a verified tray process";
            while (DateTime.UtcNow < deadline)
            {
                // Prefer the cross-integrity OpenProcess(SYNCHRONIZE) check used by
                // IsExpectedTrayProcess. Process.HasExited needs QUERY_INFORMATION,
                // which a standard-user tray is denied for an elevated replacement.
                if (!Sys.ProcessAlive(pid))
                {
                    try { error = "exit " + process.ExitCode; }
                    catch (Exception) { error = "exited"; }
                    return false;
                }
                if (IsExpectedTrayProcess(pid, expectedExe))
                {
                    if (stableSince == DateTime.MinValue) stableSince = DateTime.UtcNow;
                    if ((DateTime.UtcNow - stableSince).TotalMilliseconds >= stableMs)
                        return true;
                }
                else
                {
                    stableSince = DateTime.MinValue;
                    lastReason = "process did not match the expected tray executable/session";
                }
                Thread.Sleep(100);
            }
            error = lastReason;
            return false;
        }

        private static bool WaitForVerifiedTray(string dataDir, int oldPid, int timeoutMs,
            string expectedExe, HashSet<int> baselinePids, int stableMs,
            Process directProcess, out int verifiedPid)
        {
            verifiedPid = 0;
            if (baselinePids == null) baselinePids = new HashSet<int>();
            int directPid = 0;
            if (directProcess != null)
            {
                try { directPid = directProcess.Id; }
                catch (Exception) { return false; }
                if (directPid <= 0) return false;
            }
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (directProcess != null && !Sys.ProcessAlive(directPid)) return false;

                int statePid = ReadNewStateTrayPid(dataDir, oldPid, expectedExe);
                if (statePid > 0 && !baselinePids.Contains(statePid))
                {
                    if (WaitForStableTray(statePid, stableMs, expectedExe))
                    {
                        verifiedPid = statePid;
                        return true;
                    }
                    baselinePids.Add(statePid);
                }

                foreach (int pid in SnapshotTrayPids(expectedExe))
                {
                    if (pid == oldPid || baselinePids.Contains(pid)) continue;
                    if (WaitForStableTray(pid, stableMs, expectedExe))
                    {
                        verifiedPid = pid;
                        return true;
                    }
                    baselinePids.Add(pid);
                }
                Thread.Sleep(250);
            }
            return false;
        }

        // A replacement launched through Explorer/cmd can start late after the
        // verification window closed. Kill only a new process for the same executable
        // in this session whose command line carries the exact restart arguments;
        // baseline PIDs (the old tray and the helper itself) are never touched.
        private static void StopUnverifiedTrayProcesses(string expectedExe,
            HashSet<int> baselinePids, string arguments)
        {
            if (string.IsNullOrEmpty(expectedExe) || string.IsNullOrEmpty(arguments)
                || baselinePids == null) return;
            foreach (int pid in SnapshotTrayPids(expectedExe))
            {
                if (pid <= 4 || baselinePids.Contains(pid)) continue;
                try
                {
                    string commandLine = NativeProcess.CommandLine(pid);
                    if (string.IsNullOrEmpty(commandLine)
                        || commandLine.IndexOf(arguments, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    DateTime start = Sys.ProcessStartTime(pid);
                    Sys.KillTree(pid, start, null, true);
                }
                catch (Exception)
                {
                }
            }
        }

        private static int ReadNewStateTrayPid(string dataDir, int oldPid, string expectedExe)
        {
            if (string.IsNullOrEmpty(dataDir)) return 0;
            string[] paths = new string[]
            {
                TrayState.SessionStatePath(dataDir),
                Path.Combine(dataDir, "state.ini")
            };
            foreach (string path in paths)
            {
                try
                {
                    int pid;
                    if (!TryReadStatePid(path, out pid)) continue;
                    if (pid == oldPid || !IsExpectedTrayProcess(pid, expectedExe)) continue;
                    int session = NativeProcess.SessionId(pid);
                    if (session < 0 || session != Sys.CurrentSessionId) continue;
                    return pid;
                }
                catch (Exception)
                {
                }
            }
            return 0;
        }

        private static bool WaitForStableTray(int pid, int stableMs, string expectedExe)
        {
            DateTime stableSince = DateTime.UtcNow;
            while (DateTime.UtcNow - stableSince < TimeSpan.FromMilliseconds(stableMs))
            {
                if (!IsExpectedTrayProcess(pid, expectedExe)) return false;
                Thread.Sleep(100);
            }
            return IsExpectedTrayProcess(pid, expectedExe);
        }

        private static bool IsExpectedTrayProcess(int pid, string expectedExe)
        {
            if (pid <= 0 || string.IsNullOrEmpty(expectedExe) || !Sys.ProcessAlive(pid))
                return false;
            try
            {
                if (NativeProcess.SessionId(pid) != Sys.CurrentSessionId) return false;
                string image = NativeProcess.ImagePath(pid);
                if (string.IsNullOrEmpty(image)) return false;
                return PathSafety.SameFile(image, expectedExe);
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Start a replacement tray with the logged-on user's standard token.
        // Explorer is already running as the interactive user; asking it to run
        // the temporary command script de-elevates the child instead of inheriting
        // this tray's administrator token. The script also preserves the
        // documented PI_WEB_TRAY_* overrides through AppendRestartEnvironment.
        internal static bool StartStandardUserTray(string executablePath, string arguments,
            string logPath)
        {
            try
            {
                if (string.IsNullOrEmpty(executablePath)) return false;
                string target = Path.GetDirectoryName(executablePath);
                if (string.IsNullOrEmpty(target)) return false;

                HashSet<int> baselinePids = SnapshotTrayPids(executablePath);
                HashSet<int> verificationBaseline = new HashSet<int>(baselinePids);
                string cmdPath = LaunchViaExplorerCommand(target, arguments, logPath);
                if (cmdPath == null) return false;

                int newPid;
                if (!WaitForVerifiedTray(null, Sys.CurrentProcessId,
                        StandardUserProbeMilliseconds, executablePath, verificationBaseline,
                        StandardUserStableMilliseconds, null, out newPid))
                {
                    AppendLog(logPath,
                        "standard-user restart did not produce a verified tray process");
                    StopUnverifiedTrayProcesses(executablePath, baselinePids, arguments);
                    try { if (File.Exists(cmdPath)) File.Delete(cmdPath); }
                    catch (Exception) { }
                    return false;
                }
                AppendLog(logPath, "standard-user tray verified: pid=" + newPid);
                // The protected installation directory denies the standard-user
                // cmd script's own `del`, so remove the helper script here while
                // the elevated tray still owns the permissions.
                for (int i = 0; i < 5 && File.Exists(cmdPath); i++)
                {
                    try { File.Delete(cmdPath); } catch (Exception) { }
                    if (File.Exists(cmdPath)) Thread.Sleep(100);
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string LaunchViaExplorerCommand(string target,
            string arguments, string logPath,
            IDictionary<string, string> restartEnvironment = null)
        {
            try
            {
                // Write the script into the installation directory and use %~dp0
                // plus a relative executable name. The script body is then ASCII
                // even when the installation path contains Chinese/Japanese/etc.,
                // so cmd does not have to parse a Unicode path from the file.
                // The helper is elevated on this path, so the protected target is
                // writable while a standard user cannot tamper with the script.
                string exe = Path.Combine(target, "pi-web-tray.exe");
                string cmdPath = Path.Combine(target,
                    ".pi-web-tray-restart-" + Guid.NewGuid().ToString("N") + ".cmd");

                StringBuilder contentBuilder = new StringBuilder();
                contentBuilder.Append("@echo off\r\n");
                contentBuilder.Append("chcp 65001 >nul\r\n");
                AppendRestartEnvironment(contentBuilder, restartEnvironment);
                contentBuilder.Append("cd /d \"%~dp0\"\r\n");
                contentBuilder.Append("start \"\" \".\\" + Path.GetFileName(exe) + "\" ")
                    .Append(arguments).Append("\r\n");
                contentBuilder.Append("del /f /q \"%~f0\" >nul 2>&1\r\n");
                string content = contentBuilder.ToString();

                using (FileStream stream = new FileStream(cmdPath, FileMode.CreateNew,
                    FileAccess.Write, FileShare.None))
                using (StreamWriter writer = new StreamWriter(stream, new UTF8Encoding(false)))
                {
                    writer.Write(content);
                }

                // The elevated helper creates the script with its user as owner.
                // Repair that before it can poison the protected-install check.
                if (Elevation.IsElevated())
                {
                    string protectError;
                    if (!Autostart.ProtectFileOwner(cmdPath, out protectError))
                    {
                        AppendLog(logPath, "restart command owner repair failed: " + protectError);
                        try { File.Delete(cmdPath); } catch (Exception) { }
                        return null;
                    }
                }
                AppendLog(logPath, "restart command: " + cmdPath);

                ProcessStartInfo viaExplorer = new ProcessStartInfo();
                viaExplorer.FileName = ExplorerExe();
                viaExplorer.Arguments = Shell.QuoteArg(cmdPath);
                viaExplorer.WorkingDirectory = target;
                viaExplorer.UseShellExecute = true;
                using (Process explorer = Process.Start(viaExplorer))
                {
                    if (explorer == null)
                    {
                        try { File.Delete(cmdPath); } catch (Exception) { }
                        return null;
                    }
                }
                return cmdPath;
            }
            catch (Exception ex)
            {
                AppendLog(logPath, "explorer command failed: " + ex.Message);
                return null;
            }
        }

        // Explorer does not inherit the tray's environment. Preserve only the
        // documented PI_WEB_TRAY_* overrides; they are needed by named instances and
        // testing setups. All values are placed inside quoted set commands.
        private static void AppendRestartEnvironment(StringBuilder content,
            IDictionary<string, string> restartEnvironment = null)
        {
            foreach (string name in RestartEnvironmentNames)
            {
                string value = null;
                if (restartEnvironment != null)
                    restartEnvironment.TryGetValue(name, out value);
                if (string.IsNullOrEmpty(value))
                    value = Environment.GetEnvironmentVariable(name);
                if (string.IsNullOrEmpty(value)) continue;
                value = value.Replace("\r", "").Replace("\n", "")
                    .Replace("%", "%%").Replace("\"", "");
                content.Append("set \"").Append(name).Append('=').Append(value)
                    .Append("\"\r\n");
            }
        }

        private static void ApplyRestartEnvironment(ProcessStartInfo psi,
            IDictionary<string, string> restartEnvironment)
        {
            if (psi == null || restartEnvironment == null) return;
            foreach (string name in RestartEnvironmentNames)
            {
                string value;
                if (!restartEnvironment.TryGetValue(name, out value)) continue;
                if (string.IsNullOrEmpty(value)) continue;
                psi.EnvironmentVariables[name] = value;
            }
        }

        internal static string EncodeRestartEnvironment()
        {
            StringBuilder content = new StringBuilder();
            foreach (string name in RestartEnvironmentNames)
            {
                string value = Environment.GetEnvironmentVariable(name);
                if (string.IsNullOrEmpty(value)) continue;
                value = value.Replace("\r", "").Replace("\n", "");
                content.Append(name).Append('=').Append(value).Append('\n');
            }
            if (content.Length == 0) return "";
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(content.ToString()));
        }

        internal static Dictionary<string, string> DecodeRestartEnvironment(string encoded)
        {
            Dictionary<string, string> result = new Dictionary<string, string>(
                StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(encoded)) return result;
            try
            {
                byte[] bytes = Convert.FromBase64String(encoded);
                if (bytes.Length == 0 || bytes.Length > 32768) return result;
                string text = Encoding.UTF8.GetString(bytes);
                foreach (string rawLine in text.Split(new char[] { '\n' }))
                {
                    int separator = rawLine.IndexOf('=');
                    if (separator <= 0) continue;
                    string name = rawLine.Substring(0, separator);
                    string value = rawLine.Substring(separator + 1);
                    if (Array.IndexOf(RestartEnvironmentNames, name) < 0) continue;
                    if (string.IsNullOrEmpty(value)
                        || value.IndexOf('\r') >= 0 || value.IndexOf('\n') >= 0)
                        continue;
                    result[name] = value;
                }
            }
            catch (Exception)
            {
                // A malformed optional block is ignored; the helper still falls back
                // to its inherited environment for same-user launches.
            }
            return result;
        }

        // explorer.exe lives in %windir%, not in System32, and it must never be started
        // by its bare name: ShellExecute resolves a bare name through the caller's current
        // directory and PATH, so an imposter explorer.exe in a writable directory would run
        // elevated here. Resolve the absolute path instead, mirroring Sys.SystemExecutable.
        private static string ExplorerExe()
        {
            string path = Sys.ExplorerExecutable();
            if (string.IsNullOrEmpty(path))
                throw new InvalidOperationException("Windows directory is unavailable");
            return path;
        }

        private static bool HasCustomEnvironment()
        {
            // Used to decide whether an empty-argument restart needs the command
            // wrapper to preserve PI_WEB_TRAY_* overrides. Treat explicitly disabled
            // values (0/false/no) like an unset variable.
            bool lang = false;
            string language = Environment.GetEnvironmentVariable("PI_WEB_TRAY_LANG");
            if (!string.IsNullOrEmpty(language))
            {
                language = language.Trim();
                lang = language.Length > 0
                    && !string.Equals(language, L.Auto, StringComparison.OrdinalIgnoreCase);
            }

            int port;
            bool validPort = int.TryParse(Environment.GetEnvironmentVariable("PI_WEB_TRAY_PORT"),
                out port) && port > 0 && port <= 65535;

            return !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PI_WEB_TRAY_HOME"))
                || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PI_WEB_TRAY_INSTANCE"))
                || validPort
                || lang
                || Config.IsEnabled(Environment.GetEnvironmentVariable("PI_WEB_TRAY_PORTABLE"))
                || Config.IsEnabled(Environment.GetEnvironmentVariable("PI_WEB_TRAY_NO_NODE"))
                || Config.IsEnabled(Environment.GetEnvironmentVariable("PI_WEB_TRAY_NO_PIWEB"))
                || Config.IsEnabled(Environment.GetEnvironmentVariable("PI_WEB_TRAY_NO_PICLI"));
        }

        // Parse the tray PID recorded in a state file through a verified handle.
        // Shared with the test suite so the hardening above stays covered.
        internal static bool TryReadStatePid(string path, out int pid)
        {
            pid = 0;
            string[] lines = SafeFile.ReadVerifiedLines(path);
            if (lines == null) return false;
            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (!line.StartsWith("Pid=", StringComparison.OrdinalIgnoreCase)) continue;
                int parsed;
                if (!int.TryParse(line.Substring(4).Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out parsed) || parsed <= 0)
                {
                    return false;
                }
                pid = parsed;
                return true;
            }
            return false;
        }
    }
}
