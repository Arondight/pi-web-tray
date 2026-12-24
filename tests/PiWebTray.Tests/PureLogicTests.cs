// Pi Web Tray — pure-logic tests
//
// Run with `dotnet test`. These tests cover parsing, comparison, quoting, ini reading,
// localisation completeness and icon encoding. They use only local loopback sockets and
// do not access external networks or change machine state.
//
// Output is English on purpose: it is developer-facing, not part of the localised UI.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Xml;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PiWebTray
{
    [TestClass]
    public sealed class PureLogicTests
    {
        // One MSTest case per SelfTest group so a failure is attributed to the
        // group that caused it and can be re-run alone. The rows execute
        // sequentially in the same fixed order as the historical aggregate run,
        // so the process-wide state transitions between groups are unchanged.
        public static IEnumerable<object[]> PureLogicGroups()
        {
            foreach (string name in SelfTest.GroupNames())
                yield return new object[] { name };
        }

        [DataTestMethod]
        [DynamicData(nameof(PureLogicGroups), DynamicDataSourceType.Method)]
        public void PureLogicGroup(string name)
        {
            int failed = SelfTest.RunGroup(name);
            Assert.AreEqual(0, failed,
                "Pure-logic group '" + name + "' failed. See test output."
                + Environment.NewLine + SelfTest.FailureSummary());
        }

        [TestMethod]
        public void KillTreeFallsBackWhenTaskkillCannotFindThePid()
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
            psi.Arguments = "/c ping -n 30 127.0.0.1 >nul";
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            using (Process child = Process.Start(psi))
            {
                Assert.IsNotNull(child);
                try
                {
                    // The child's pid is not the pid passed to taskkill, so taskkill
                    // fails; the caller-owned fallback handle must still be used.
                    Sys.KillTree(int.MaxValue, null, child);
                    Assert.IsTrue(child.WaitForExit(5000),
                        "KillTree must use the fallback when taskkill cannot find the pid.");
                }
                finally
                {
                    try { if (!child.HasExited) child.Kill(); } catch (Exception) { }
                }
            }
        }

        [TestMethod]
        public void KillTreeWithoutWaitingStillKillsTheProcess()
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
            psi.Arguments = "/c ping -n 30 127.0.0.1 >nul";
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            using (Process child = Process.Start(psi))
            {
                Assert.IsNotNull(child);
                try
                {
                    Stopwatch elapsed = Stopwatch.StartNew();
                    Sys.KillTree(child.Id, null, null, false);
                    Assert.IsTrue(elapsed.ElapsedMilliseconds < 2000,
                        "A non-blocking KillTree must not wait for taskkill.");
                    Assert.IsTrue(child.WaitForExit(5000),
                        "The detached taskkill must still terminate the process.");
                }
                finally
                {
                    try { if (!child.HasExited) child.Kill(); } catch (Exception) { }
                }
            }
        }

        [TestMethod]
        public void KillTreeUsesTheCallerOwnedHandleWhenStartTimeIsUnknown()
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
            psi.Arguments = "/c ping -n 30 127.0.0.1 >nul";
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            using (Process child = Process.Start(psi))
            {
                Assert.IsNotNull(child);
                try
                {
                    Sys.KillTree(child.Id, DateTime.MinValue, child);
                    Assert.IsTrue(child.WaitForExit(3000),
                        "KillTree must use the safe fallback handle when start time is unavailable.");
                }
                finally
                {
                    try { if (!child.HasExited) child.Kill(); } catch (Exception) { }
                }
            }
        }

        [TestMethod]
        public void ProcessRunnerProvidesACallerOwnedHandleToOnStarted()
        {
            Process observed = null;
            int observedPid = 0;
            bool killed = false;
            ProcessResult result = ProcessRunner.Run(
                Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe",
                "/c ping -n 30 127.0.0.1 >nul", null, 10000, null, null,
                delegate (int pid, Process process)
                {
                    observedPid = pid;
                    observed = process;
                    Sys.KillTree(pid, DateTime.MinValue, process);
                    try { killed = process.WaitForExit(5000); } catch (Exception) { }
                });
            Assert.IsTrue(result.Started, "ProcessRunner did not start the test child.");
            Assert.IsTrue(observedPid > 0, "OnStarted did not receive a PID.");
            Assert.IsNotNull(observed, "OnStarted did not receive the owned process handle.");
            Assert.IsTrue(killed, "The caller-owned handle could not terminate the test child.");
        }

        [TestMethod]
        public void EffectivePortPrefersTheRecordedLivePort()
        {
            string originalHome = Environment.GetEnvironmentVariable("PI_WEB_TRAY_HOME");
            string originalInstance = Environment.GetEnvironmentVariable("PI_WEB_TRAY_INSTANCE");
            string home = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-effective-port-" + Guid.NewGuid().ToString("N"));
            TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            try
            {
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_HOME", home);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE",
                    "EffectivePort" + Guid.NewGuid().ToString("N").Substring(0, 8));
                listener.Start();
                int livePort = ((IPEndPoint)listener.LocalEndpoint).Port;

                Config config = new Config();
                config.Port = livePort == 65535 ? livePort - 1 : livePort + 1;
                int configuredPort = config.Port;
                TrayState.Save(System.Diagnostics.Process.GetCurrentProcess().Id, false, livePort);

                Program.PortSource source;
                Assert.AreEqual(livePort, Program.EffectivePort(config, out source),
                    "A live tray's recorded port must win over the CLI's configured port.");
                Assert.AreEqual(Program.PortSource.TrayRecorded, source,
                    "A recorded listening port must be reported as the recorded source.");

                using (ManualResetEventSlim held = new ManualResetEventSlim(false))
                using (ManualResetEventSlim release = new ManualResetEventSlim(false))
                {
                    Thread holder = new Thread(delegate ()
                    {
                        using (Mutex mutex = new Mutex(false, Instance.MutexName))
                        {
                            try
                            {
                                mutex.WaitOne();
                                held.Set();
                                release.Wait(5000);
                                mutex.ReleaseMutex();
                            }
                            catch (Exception)
                            {
                            }
                        }
                    });
                    holder.IsBackground = true;
                    holder.Start();
                    try
                    {
                        Assert.IsTrue(held.Wait(5000),
                            "The test mutex holder did not start.");
                        Program.PortSource liveSource;
                        Assert.AreEqual(livePort, Program.EffectivePort(config, out liveSource),
                            "A running tray's state port must win.");
                        Assert.AreEqual(Program.PortSource.TrayRunning, liveSource,
                            "A live tray's port must be reported as the running source.");
                    }
                    finally
                    {
                        release.Set();
                        holder.Join(5000);
                    }
                }

                listener.Stop();
                Assert.AreEqual(configuredPort, Program.EffectivePort(config, out source),
                    "A recorded port that is no longer listening must not be used.");
                Assert.AreEqual(Program.PortSource.Config, source,
                    "A closed recorded port must fall back to the configured source.");
            }
            finally
            {
                try { listener.Stop(); } catch (Exception) { }
                if (originalHome == null)
                    Environment.SetEnvironmentVariable("PI_WEB_TRAY_HOME", null);
                else
                    Environment.SetEnvironmentVariable("PI_WEB_TRAY_HOME", originalHome);
                if (originalInstance == null)
                    Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", null);
                else
                    Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", originalInstance);
                try { if (Directory.Exists(home)) Directory.Delete(home, true); } catch (Exception) { }
            }
        }

        [TestMethod]
        public void CmdQuoteSurvivesPercentAndSpaces()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-cmdquote-" + Guid.NewGuid().ToString("N"));
            string directory = Path.Combine(root, "100% a b");
            string file = Path.Combine(directory, "payload.txt");
            try
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(file, "quoted-ok", new UTF8Encoding(false));
                string command = "type " + Shell.CmdQuote(file);
                ProcessResult run = ProcessRunner.Run(
                    Sys.SystemExecutable("cmd.exe"), Shell.CmdLine(command),
                    root, 10000, null, null);
                Assert.IsTrue(run.Started, "cmd.exe did not start.");
                Assert.IsFalse(run.TimedOut, "cmd.exe timed out.");
                Assert.AreEqual(0, run.ExitCode, "cmd.exe could not read the quoted path.");
                StringAssert.Contains(run.Output, "quoted-ok");
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        [TestMethod]
        public void UpdateGateRequiresConfirmedContent()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-gate-" + Guid.NewGuid().ToString("N"));
            string gate = Path.Combine(root, "gate");
            try
            {
                Directory.CreateDirectory(root);
                Assert.IsFalse(Updater.GateConfirmed(gate), "A missing gate must not confirm.");
                File.WriteAllText(gate, "wrong", new UTF8Encoding(false));
                Assert.IsFalse(Updater.GateConfirmed(gate), "An arbitrary gate file must not confirm.");
                Assert.IsFalse(Updater.GateCancelled(gate), "An arbitrary gate file must not cancel.");
                File.WriteAllText(gate, "cancelled", new UTF8Encoding(false));
                Assert.IsFalse(Updater.GateConfirmed(gate), "A cancel gate must not confirm.");
                Assert.IsTrue(Updater.GateCancelled(gate), "The cancel signal was not recognized.");
                File.WriteAllText(gate, "confirmed", new UTF8Encoding(false));
                Assert.IsTrue(Updater.GateConfirmed(gate), "The parent confirmation was not recognized.");
                Assert.IsFalse(Updater.GateCancelled(gate), "A confirmation must not cancel.");
                File.Delete(gate);
                Assert.IsFalse(Updater.GateConfirmed(gate), "A deleted gate must not confirm.");
                Assert.IsFalse(Updater.GateCancelled(gate), "A deleted gate must not cancel.");

                string real = Path.Combine(root, "real");
                string link = Path.Combine(root, "link");
                Directory.CreateDirectory(real);
                File.WriteAllText(Path.Combine(real, "gate-cancel"), "cancelled",
                    new UTF8Encoding(false));
                if (SelfTest.CreateJunction(link, real))
                {
                    try
                    {
                        Assert.IsFalse(Updater.GateCancelled(Path.Combine(link, "gate-cancel")),
                            "A cancel gate reached through a junction must be rejected.");
                    }
                    finally
                    {
                        try { Directory.Delete(link, false); } catch (Exception) { }
                    }
                }
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        [TestMethod]
        public void WaitForParentHonorsCancelGate()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-wait-" + Guid.NewGuid().ToString("N"));
            string gate = Path.Combine(root, "gate");
            try
            {
                Directory.CreateDirectory(root);
                int pid = Process.GetCurrentProcess().Id;
                bool cancelled;
                Assert.IsFalse(Updater.WaitForParent(pid, 300, "", gate, out cancelled),
                    "The test process cannot exit while waiting.");
                Assert.IsFalse(cancelled, "A missing gate must not cancel the wait.");
                File.WriteAllText(gate, "confirmed", new UTF8Encoding(false));
                Assert.IsFalse(Updater.WaitForParent(pid, 300, "", gate, out cancelled),
                    "A confirmation must not end the wait early.");
                Assert.IsFalse(cancelled, "A confirmation must not cancel the wait.");
                File.WriteAllText(gate, "cancelled", new UTF8Encoding(false));
                Stopwatch elapsed = Stopwatch.StartNew();
                Assert.IsFalse(Updater.WaitForParent(pid, 10000, "", gate, out cancelled),
                    "A cancelled wait must report that the parent did not exit.");
                Assert.IsTrue(cancelled, "The cancel gate was not reported.");
                Assert.IsTrue(elapsed.ElapsedMilliseconds < 5000,
                    "The cancel gate was not noticed promptly.");
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        [TestMethod]
        public void CancelWaitingHelperGateWritesCancelAndRejectsJunctions()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-cancel-gate-" + Guid.NewGuid().ToString("N"));
            string gate = Path.Combine(root, "gate");
            try
            {
                Directory.CreateDirectory(root);
                Assert.IsTrue(Updater.CancelWaitingHelperGate(gate),
                    "The timeout path must be able to write a cancel gate.");
                Assert.IsTrue(Updater.GateCancelled(gate), "The written gate must cancel the helper.");
                Assert.IsFalse(Updater.GateConfirmed(gate), "A cancel gate must not confirm the update.");
                File.WriteAllText(gate, "confirmed", new UTF8Encoding(false));
                Assert.IsTrue(Updater.CancelWaitingHelperGate(gate),
                    "A later cancel must replace an existing gate.");
                Assert.IsTrue(Updater.GateCancelled(gate));

                string real = Path.Combine(root, "real");
                string link = Path.Combine(root, "link");
                Directory.CreateDirectory(real);
                string linkedGate = Path.Combine(link, "gate-cancel");
                File.WriteAllText(Path.Combine(real, "gate-cancel"), "cancelled",
                    new UTF8Encoding(false));
                if (SelfTest.CreateJunction(link, real))
                {
                    try
                    {
                        Assert.IsFalse(Updater.CancelWaitingHelperGate(linkedGate),
                            "A cancel gate reached through a junction must be rejected before deletion.");
                        Assert.IsTrue(File.Exists(Path.Combine(real, "gate-cancel")),
                            "Rejecting a junction gate must not delete the linked target file.");
                    }
                    finally
                    {
                        try { Directory.Delete(link, false); } catch (Exception) { }
                    }
                }
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        [TestMethod]
        public void UpdateRollbackRemovesNewDirectoryWhenCopyFails()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-rollback-fail-" + Guid.NewGuid().ToString("N"));
            string target = Path.Combine(root, "target");
            string staging = Path.Combine(root, "staging");
            string logPath = Path.Combine(root, "update.log");
            try
            {
                Directory.CreateDirectory(target);
                Directory.CreateDirectory(staging);
                File.WriteAllText(Path.Combine(target, "old-node.txt"), "old-file");
                File.WriteAllText(Path.Combine(target, Updater.ManifestName), "old-node.txt\n");
                string stagedDir = Path.Combine(staging, "old-node.txt");
                Directory.CreateDirectory(stagedDir);
                string stagedChild = Path.Combine(stagedDir, "child.txt");
                File.WriteAllText(stagedChild, "new-child");

                Exception failure = null;
                using (FileStream lockStream = new FileStream(stagedChild, FileMode.Open,
                    FileAccess.Read, FileShare.None))
                {
                    try { Updater.CopyFiles(staging, target, logPath); }
                    catch (Exception ex) { failure = ex; }
                }
                Assert.IsNotNull(failure, "A locked source file must make CopyFiles fail.");
                Assert.IsTrue(File.Exists(Path.Combine(target, "old-node.txt")),
                    "Rollback must restore the old file at the path it occupied before the update.");
                Assert.IsFalse(Directory.Exists(Path.Combine(target, "old-node.txt")),
                    "Rollback must remove the empty directory created for the new layout.");
                Assert.AreEqual("old-file", File.ReadAllText(Path.Combine(target, "old-node.txt")));
                Assert.AreEqual(0, Directory.GetDirectories(target, ".pi-web-tray-backup-*").Length,
                    "A complete rollback must remove the temporary backup.");
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        [TestMethod]
        public void WaitForStartedTrayProcessValidatesProcessAndExit()
        {
            string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            Assert.IsTrue(File.Exists(cmd), "cmd.exe must exist for the restart verification test.");

            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = cmd;
            psi.Arguments = "/c ping -n 30 127.0.0.1 >nul";
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            using (Process child = Process.Start(psi))
            {
                Assert.IsNotNull(child);
                try
                {
                    int pid;
                    string error;
                    Assert.IsTrue(Updater.WaitForStartedTrayProcess(child, cmd, 3000, 150,
                        out pid, out error),
                        "A matching child process must pass verification: " + error);
                    Assert.AreEqual(child.Id, pid);

                    Assert.IsFalse(Updater.WaitForStartedTrayProcess(child,
                        typeof(PureLogicTests).Assembly.Location, 400, 50, out pid, out error),
                        "A process with the wrong image path must not be accepted.");
                    Assert.IsFalse(string.IsNullOrEmpty(error));
                }
                finally
                {
                    try { if (!child.HasExited) child.Kill(); } catch (Exception) { }
                }
            }

            ProcessStartInfo exitPsi = new ProcessStartInfo();
            exitPsi.FileName = cmd;
            exitPsi.Arguments = "/c exit 7";
            exitPsi.UseShellExecute = false;
            exitPsi.CreateNoWindow = true;
            using (Process exited = Process.Start(exitPsi))
            {
                Assert.IsNotNull(exited);
                Assert.IsTrue(exited.WaitForExit(5000), "The test child must exit.");
                int pid;
                string error;
                Assert.IsFalse(Updater.WaitForStartedTrayProcess(exited, cmd, 1000, 50,
                    out pid, out error), "An already exited child must fail verification.");
                Assert.IsTrue(error != null && error.Contains("7"),
                    "The verification error should expose the child exit code: " + error);
            }
        }

        [TestMethod]
        public void TaskXmlOwnershipMatchesCurrentUser()
        {
            string sid;
            using (System.Security.Principal.WindowsIdentity identity =
                System.Security.Principal.WindowsIdentity.GetCurrent())
            {
                Assert.IsNotNull(identity.User, "The test process has no user SID.");
                sid = identity.User.Value;
            }

            XmlDocument document = new XmlDocument();
            document.LoadXml(
                "<Task><Principals><Principal><UserId>" + sid + "</UserId></Principal></Principals>"
                + "<Triggers><LogonTrigger><UserId>" + sid + "</UserId></LogonTrigger></Triggers></Task>");
            bool explicitUser;
            Assert.IsTrue(Autostart.TaskXmlUserMatchesCurrentUser(document, out explicitUser),
                "A current-user task was treated as foreign.");
            Assert.IsTrue(explicitUser,
                "A task with an explicit current-user principal was not marked explicit.");

            document.LoadXml(
                "<Task><Principals><Principal><UserId>S-1-5-21-1-2-3-4</UserId></Principal></Principals>"
                + "<Triggers><LogonTrigger><UserId>S-1-5-21-1-2-3-4</UserId></LogonTrigger></Triggers></Task>");
            Assert.IsFalse(Autostart.TaskXmlUserMatchesCurrentUser(document),
                "Another user's task was treated as current.");

            document.LoadXml("<Task />");
            Assert.IsTrue(Autostart.TaskXmlUserMatchesCurrentUser(document, out explicitUser),
                "A legacy any-user task was rejected.");
            Assert.IsFalse(explicitUser,
                "A legacy any-user task was marked as explicitly owned.");
        }
    }

    internal static class SelfTest
    {
        private static int _passed;
        private static readonly List<string> Failures = new List<string>();

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateHardLinkW(string newFileName,
            string existingFileName, IntPtr securityAttributes);

        // The groups run in this fixed order, matching the historical single
        // aggregate run so results stay comparable. Each group is self-contained
        // (it restores environment variables and sets any language it needs), so
        // the suite does not rely on this order; it is kept only for consistency.
        private static KeyValuePair<string, Action>[] Groups()
        {
            return new KeyValuePair<string, Action>[]
            {
                new KeyValuePair<string, Action>("VersionCompareTests", VersionCompareTests),
                new KeyValuePair<string, Action>("VersionParseTests", VersionParseTests),
                new KeyValuePair<string, Action>("ClipTests", ClipTests),
                new KeyValuePair<string, Action>("PathSplitTests", PathSplitTests),
                new KeyValuePair<string, Action>("ConfigSafetyTests", ConfigSafetyTests),
                new KeyValuePair<string, Action>("EnvironmentHardeningTests", EnvironmentHardeningTests),
                new KeyValuePair<string, Action>("PendingInstallTests", PendingInstallTests),
                new KeyValuePair<string, Action>("InstallerProgressTests", InstallerProgressTests),
                new KeyValuePair<string, Action>("ProxySettingsTests", ProxySettingsTests),
                new KeyValuePair<string, Action>("ProxyConnectionTests", ProxyConnectionTests),
                new KeyValuePair<string, Action>("SocksBridgeTests", SocksBridgeTests),
                new KeyValuePair<string, Action>("ProxyResetTests", ProxyResetTests),
                new KeyValuePair<string, Action>("NodeDownloadTests", NodeDownloadTests),
                new KeyValuePair<string, Action>("NodePresenceTests", NodePresenceTests),
                new KeyValuePair<string, Action>("NodePresenceStateTests", NodePresenceStateTests),
                new KeyValuePair<string, Action>("QuoteTests", QuoteTests),
                new KeyValuePair<string, Action>("IniReadTests", IniReadTests),
                new KeyValuePair<string, Action>("InstanceSuffixTests", InstanceSuffixTests),
                new KeyValuePair<string, Action>("InstanceHomeIsolationTests", InstanceHomeIsolationTests),
                new KeyValuePair<string, Action>("OperationLockTests", OperationLockTests),
                new KeyValuePair<string, Action>("SignalTests", SignalTests),
                new KeyValuePair<string, Action>("AutostartPathTests", AutostartPathTests),
                new KeyValuePair<string, Action>("AutostartAclTests", AutostartAclTests),
                new KeyValuePair<string, Action>("AutostartTaskXmlTests", AutostartTaskXmlTests),
                new KeyValuePair<string, Action>("PathSafetyHardLinkTests", PathSafetyHardLinkTests),
                new KeyValuePair<string, Action>("DeleteTreeSafeTests", DeleteTreeSafeTests),
                new KeyValuePair<string, Action>("SafeFileTests", SafeFileTests),
                new KeyValuePair<string, Action>("LogWriterTests", LogWriterTests),
                new KeyValuePair<string, Action>("StateMachineTests", StateMachineTests),
                new KeyValuePair<string, Action>("TrayClickTests", TrayClickTests),
                new KeyValuePair<string, Action>("UpdateRestartPolicyTests", UpdateRestartPolicyTests),
                new KeyValuePair<string, Action>("AutoRestartStopIntentTests", AutoRestartStopIntentTests),
                new KeyValuePair<string, Action>("ConfiguredValuesTests", ConfiguredValuesTests),
                new KeyValuePair<string, Action>("NpmWorkingDirectoryTests", NpmWorkingDirectoryTests),
                new KeyValuePair<string, Action>("FirewallRuleTests", FirewallRuleTests),
                new KeyValuePair<string, Action>("LocalizationTests", LocalizationTests),
                new KeyValuePair<string, Action>("IconEncodingTests", IconEncodingTests),
                new KeyValuePair<string, Action>("InstallArgumentsTests", InstallArgumentsTests),
                new KeyValuePair<string, Action>("SafeTagTests", SafeTagTests),
                new KeyValuePair<string, Action>("UpdateTests", UpdateTests),
                new KeyValuePair<string, Action>("InstallServiceStopTests", InstallServiceStopTests),
                new KeyValuePair<string, Action>("RestartArgumentsTests", RestartArgumentsTests),
                new KeyValuePair<string, Action>("UnexpectedStopTests", UnexpectedStopTests),
                new KeyValuePair<string, Action>("StartSuppressionTests", StartSuppressionTests),
                new KeyValuePair<string, Action>("PortChangeTests", PortChangeTests),
                new KeyValuePair<string, Action>("ServiceRestoreTests", ServiceRestoreTests),
                new KeyValuePair<string, Action>("UpdateCancellationTests", UpdateCancellationTests),
                new KeyValuePair<string, Action>("UpdateCopyTests", UpdateCopyTests),
                new KeyValuePair<string, Action>("UpdateManifestHardlinkTests", UpdateManifestHardlinkTests),
                new KeyValuePair<string, Action>("UpdateCleanupTests", UpdateCleanupTests),
                new KeyValuePair<string, Action>("WriteDiagTests", WriteDiagTests),
                new KeyValuePair<string, Action>("UpdateRollbackTests", UpdateRollbackTests),
                new KeyValuePair<string, Action>("UpdateLayoutTransitionTests", UpdateLayoutTransitionTests),
                new KeyValuePair<string, Action>("UpdateSnapshotMoveTests", UpdateSnapshotMoveTests),
                new KeyValuePair<string, Action>("UpdateRunningExecutableTests", UpdateRunningExecutableTests),
                new KeyValuePair<string, Action>("UpdateTargetTests", UpdateTargetTests),
                new KeyValuePair<string, Action>("StaleBackupTests", StaleBackupTests),
                new KeyValuePair<string, Action>("UpdateBackupHandoffTests", UpdateBackupHandoffTests),
                new KeyValuePair<string, Action>("UpdateBackupSiblingHandoffTests", UpdateBackupSiblingHandoffTests),
                new KeyValuePair<string, Action>("PendingOwnerActionTests", PendingOwnerActionTests),
                new KeyValuePair<string, Action>("LogHostTests", LogHostTests),
                new KeyValuePair<string, Action>("UnsafeLogFallbackTests", UnsafeLogFallbackTests),
                new KeyValuePair<string, Action>("LogViewTests", LogViewTests),
                new KeyValuePair<string, Action>("ServiceProbeTests", ServiceProbeTests),
                new KeyValuePair<string, Action>("UpdaterRestartMutexTests", UpdaterRestartMutexTests),
                new KeyValuePair<string, Action>("StateFileTests", StateFileTests),
                new KeyValuePair<string, Action>("HttpProbeTestsSkip", HttpProbeTestsSkip),
                new KeyValuePair<string, Action>("UpdaterExtractTests", UpdaterExtractTests),
                new KeyValuePair<string, Action>("UpdaterTrustTests", UpdaterTrustTests),
                new KeyValuePair<string, Action>("RestartEnvironmentSafetyTests", RestartEnvironmentSafetyTests),
                new KeyValuePair<string, Action>("UpdaterSourceIdentityTests", UpdaterSourceIdentityTests),
                new KeyValuePair<string, Action>("ConfigDefaultTests", ConfigDefaultTests),
                new KeyValuePair<string, Action>("PortWaitTests", PortWaitTests)
            };
        }

        internal static string[] GroupNames()
        {
            KeyValuePair<string, Action>[] groups = Groups();
            string[] names = new string[groups.Length];
            for (int i = 0; i < groups.Length; i++) names[i] = groups[i].Key;
            return names;
        }

        internal static string FailureSummary()
        {
            return string.Join(Environment.NewLine, Failures.ToArray());
        }

        // Run one group with fresh counters. The group order in Groups() is the
        // execution order of the data-driven tests, matching the old aggregate.
        internal static int RunGroup(string name)
        {
            _passed = 0;
            Failures.Clear();

            bool found = false;
            foreach (KeyValuePair<string, Action> group in Groups())
            {
                if (!string.Equals(group.Key, name, StringComparison.Ordinal)) continue;
                found = true;
                group.Value();
                break;
            }
            if (!found) Failures.Add("unknown test group: " + name);

            Console.WriteLine();
            if (Failures.Count == 0)
            {
                Console.WriteLine("[ok] " + name + ": " + _passed + " checks passed");
                return 0;
            }

            Console.WriteLine("[failed] " + name + ": " + Failures.Count + " of "
                + (_passed + Failures.Count) + " checks failed:");
            foreach (string failure in Failures) Console.WriteLine("  - " + failure);
            return 1;
        }

        // ---------------- helpers ----------------

        private static void Check(string name, bool condition)
        {
            if (condition) _passed++;
            else Failures.Add(name);
        }

        private static void CheckEqual(string name, object expected, object actual)
        {
            bool same = expected == null ? actual == null : expected.Equals(actual);
            if (same) _passed++;
            else Failures.Add(name + ": expected <" + expected + "> but was <" + actual + ">");
        }

        // ---------------- tests ----------------

        private static void PortWaitTests()
        {
            // Functional checks on a real loopback listener plus a wall-clock
            // budget guard: the wait helpers must count probe time against the
            // timeout, not only their sleep intervals.
            TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            try
            {
                Stopwatch watch = Stopwatch.StartNew();
                Check("WaitPortOpen sees a live listener", Net.WaitPortOpen(port, 5000));
                Check("WaitPortOpen returns promptly", watch.ElapsedMilliseconds < 3000);

                watch = Stopwatch.StartNew();
                Check("WaitPortClosed gives up on an open port", !Net.WaitPortClosed(port, 400));
                Check("WaitPortClosed honors the wall-clock budget", watch.ElapsedMilliseconds < 3000);

                listener.Stop();
                watch = Stopwatch.StartNew();
                Check("WaitPortClosed sees the closed port", Net.WaitPortClosed(port, 5000));
                Check("WaitPortClosed returns promptly", watch.ElapsedMilliseconds < 3000);

                watch = Stopwatch.StartNew();
                Check("WaitPortOpen gives up on a closed port", !Net.WaitPortOpen(port, 400));
                Check("WaitPortOpen honors the wall-clock budget", watch.ElapsedMilliseconds < 3000);
            }
            finally
            {
                try { listener.Stop(); } catch (Exception) { }
            }
        }

        private static void VersionCompareTests()
        {
            CheckEqual("compare 22.19.0 == 22.19", 0, VersionUtil.Compare("22.19.0", "22.19.0"));
            CheckEqual("compare 22.19.1 > 22.19.0", 1, VersionUtil.Compare("22.19.1", "22.19.0"));
            CheckEqual("compare 22.18.9 < 22.19.0", -1, VersionUtil.Compare("22.18.9", "22.19.0"));
            CheckEqual("compare v22.23.1 > 22.19.0", 1, VersionUtil.Compare("v22.23.1", "22.19.0"));
            CheckEqual("compare 23.0.0 > 22.19.0", 1, VersionUtil.Compare("23.0.0", "22.19.0"));
            CheckEqual("compare 22.19 == 22.19.0", 0, VersionUtil.Compare("22.19", "22.19.0"));
            Check("at least 22.19.0", VersionUtil.AtLeast("22.19.0", "22.19.0"));
            Check("at least v24.1.0", VersionUtil.AtLeast("v24.1.0", "22.19.0"));
            Check("not at least 22.18.0", !VersionUtil.AtLeast("22.18.0", "22.19.0"));
            CheckEqual("stable is newer than the same pre-release", 1,
                VersionUtil.Compare("1.2.3", "1.2.3-beta"));
            CheckEqual("pre-release is older than stable", -1,
                VersionUtil.Compare("1.2.3-beta", "1.2.3"));
            CheckEqual("pre-release with a numeric suffix orders numerically", 1,
                VersionUtil.Compare("1.2.3-beta.10", "1.2.3-beta.2"));
            CheckEqual("identical pre-releases compare equal", 0,
                VersionUtil.Compare("1.2.3-beta.2", "1.2.3-beta.2"));
            CheckEqual("build metadata does not create a pre-release", 0,
                VersionUtil.Compare("1.0.0+build-1", "1.0.0"));
            CheckEqual("build metadata is ignored in version ordering", 1,
                VersionUtil.Compare("1.0.1+build-1", "1.0.0"));
            // A numeric core beyond Int32 must compare by magnitude, not overflow
            // and silently drop the whole version to 0.0.0.
            CheckEqual("huge numeric core is newer", 1,
                VersionUtil.Compare("99999999999.0.0", "1.0.0"));
            CheckEqual("huge numeric core is newer (reversed)", -1,
                VersionUtil.Compare("1.0.0", "99999999999.0.0"));
            CheckEqual("equal huge cores", 0,
                VersionUtil.Compare("99999999999.0.0", "99999999999.0.0"));
            CheckEqual("longer huge core is newer", -1,
                VersionUtil.Compare("99999999999.0.0", "100000000000.0.0"));
            CheckEqual("huge core with pre-release sorts before its stable", -1,
                VersionUtil.Compare("99999999999.0.0-beta", "99999999999.0.0"));
            CheckEqual("leading zeros in the core are ignored", 0,
                VersionUtil.Compare("01.02.03", "1.2.3"));
            Check("a huge release tag is offered as newer", Updater.IsNewer("99999999999.0.0", "0.5.2"));
        }

        private static void VersionParseTests()
        {
            int[] parts = VersionUtil.Parse("v22.23.1-pre.2");
            Check("parse length 3", parts.Length == 3);
            Check("parse major 22", parts.Length > 0 && parts[0] == 22);
            Check("parse minor 23", parts.Length > 1 && parts[1] == 23);
            Check("parse patch 1", parts.Length > 2 && parts[2] == 1);
            CheckEqual("parse empty", 0, VersionUtil.Parse("").Length);
            CheckEqual("parse junk", 0, VersionUtil.Parse("abc").Length);
        }

        private static void ClipTests()
        {
            CheckEqual("clip short", "abc", Shell.Clip("abc", 10));
            CheckEqual("clip null", "", Shell.Clip(null, 10));
            string clipped = Shell.Clip(new string('x', 100), 63);
            CheckEqual("clip length", 63, clipped.Length);
            Check("clip keeps tail marker", clipped.EndsWith("...", StringComparison.Ordinal));
            CheckEqual("clip tiny budget", 3, Shell.Clip(new string('x', 10), 3).Length);
        }

        private static void ConfigSafetyTests()
        {
            Check("data directory is the default", Config.ShouldUseDataDir(false, false, false));
            Check("system installs use the data directory", Config.ShouldUseDataDir(false, true, true));
            Check("portable mode is an explicit opt-in", !Config.ShouldUseDataDir(false, false, true));
            Check("isolated instances never share the ini", Config.ShouldUseDataDir(true, false, true));
            Check("the admin task is per user",
                Autostart.TaskName.StartsWith("PiWebTray-", StringComparison.Ordinal)
                && !string.Equals(Autostart.TaskName, Autostart.LegacyTaskName, StringComparison.Ordinal));
            CheckEqual("the default Run value is unchanged", "PiWebTray",
                Autostart.ScopedName(Autostart.BaseRunValueName, ""));
            CheckEqual("the Run value is scoped to this instance",
                Autostart.ScopedName(Autostart.BaseRunValueName, Instance.Suffix),
                Autostart.RunValueName);
            CheckEqual("a named instance gets a scoped Run value", "PiWebTray.PortableTest",
                Autostart.ScopedName(Autostart.BaseRunValueName, ".PortableTest"));
            CheckEqual("a named instance gets a scoped task name", "PiWebTray-S-1-5-21-1.PortableTest",
                Autostart.ScopedName("PiWebTray-S-1-5-21-1", ".PortableTest"));

            string currentSid;
            using (System.Security.Principal.WindowsIdentity identity =
                System.Security.Principal.WindowsIdentity.GetCurrent())
            {
                currentSid = identity.User.Value;
            }
            CheckEqual("process user SID is readable", currentSid,
                NativeProcess.UserSid(System.Diagnostics.Process.GetCurrentProcess().Id));

            // Assert the full scoped name, not only a prefix: a machine-wide task
            // regression or a missing instance suffix would otherwise pass.
            CheckEqual("admin task name is scoped to this user and instance",
                Autostart.ScopedName("PiWebTray-" + currentSid, Instance.Suffix),
                Autostart.TaskName);

            CheckEqual("redacts URL user info",
                "https://***@example.test/path",
                Shell.RedactSecrets("https://user:pass@example.test/path"));
            CheckEqual("redacts SOCKS proxy user info",
                "socks5://***@127.0.0.1:1080",
                Shell.RedactSecrets("socks5://user:pass@127.0.0.1:1080"));
            CheckEqual("redacts legacy SOCKS proxy user info",
                "socks://***@127.0.0.1:1080",
                Shell.RedactSecrets("socks://user:pass@127.0.0.1:1080"));
            CheckEqual("redacts query tokens",
                "https://example.test/?token=***&x=1",
                Shell.RedactSecrets("https://example.test/?token=secret&x=1"));
            CheckEqual("keeps ordinary URLs",
                "https://registry.example.test/",
                Shell.RedactSecrets("https://registry.example.test/"));
            CheckEqual("redacts access tokens",
                "https://example.test/?access_token=***",
                Shell.RedactSecrets("https://example.test/?access_token=secret"));
            CheckEqual("redacts npm _authToken registry form",
                "//registry.example.test/:_authToken=***",
                Shell.RedactSecrets("//registry.example.test/:_authToken=npm-secret"));
            CheckEqual("redacts npm _password registry form",
                "//registry.example.test/:_password=***",
                Shell.RedactSecrets("//registry.example.test/:_password=hunter2"));
            CheckEqual("redacts npm registry path token form",
                "//registry.example.test/repository/npm/:_authToken=***",
                Shell.RedactSecrets("//registry.example.test/repository/npm/:_authToken=npm-secret"));
            CheckEqual("redacts bare npm api_key",
                "api_key=***",
                Shell.RedactSecrets("api_key=s3cr3t"));
            CheckEqual("redacts bare npm client_secret",
                "client_secret=***",
                Shell.RedactSecrets("client_secret=shh"));
            CheckEqual("redacts api_key",
                "https://example.test/?api_key=***",
                Shell.RedactSecrets("https://example.test/?api_key=s3cr3t"));
            CheckEqual("redacts private_token",
                "https://example.test/?private_token=***",
                Shell.RedactSecrets("https://example.test/?private_token=glpat-x"));
            CheckEqual("redacts client_secret",
                "https://example.test/?client_secret=***",
                Shell.RedactSecrets("https://example.test/?client_secret=shh"));
            CheckEqual("redacts npm environment credential form",
                "npm_config__authToken=***",
                Shell.RedactSecrets("npm_config__authToken=npm-secret"));
            CheckEqual("redacts npm environment password form",
                "npm_config__password=***",
                Shell.RedactSecrets("npm_config__password=hunter2"));
            CheckEqual("redacts bare pwd",
                "pwd=***",
                Shell.RedactSecrets("pwd=hunter2"));
            CheckEqual("redacts Bearer token",
                "Authorization: Bearer ***",
                Shell.RedactSecrets("Authorization: Bearer abc123secret"));
            CheckEqual("redacts Basic auth header",
                "Proxy-Authorization: Basic ***",
                Shell.RedactSecrets("Proxy-Authorization: Basic dXNlcjpwYXNz"));
            CheckEqual("keeps ordinary words after Basic",
                "Basic setup complete",
                Shell.RedactSecrets("Basic setup complete"));

            string expectedScript = @"C:\one\pi-web.js";
            string expectedNode = typeof(ServiceProbe).Assembly.Location;
            PortOwnerInfo owner = new PortOwnerInfo
            {
                Owner = PortOwner.PiWeb,
                ScriptPath = expectedScript,
                ImagePath = expectedNode.ToUpperInvariant()
            };
            Check("accepts the same pi-web script and Node image",
                ServiceProbe.MatchesExpectedScript(owner, @"c:\ONE\pi-web.js", expectedNode));
            Check("rejects another installation",
                !ServiceProbe.MatchesExpectedScript(owner, @"C:\two\pi-web.js", expectedNode));
            Check("rejects a command line without a script path",
                !ServiceProbe.MatchesExpectedScript(new PortOwnerInfo
                {
                    Owner = PortOwner.PiWeb,
                    ImagePath = expectedNode
                }, @"C:\two\pi-web.js", expectedNode));
            Check("rejects an unknown expected script",
                !ServiceProbe.MatchesExpectedScript(owner, "", expectedNode));
            Check("rejects an unknown expected Node image",
                !ServiceProbe.MatchesExpectedScript(owner, expectedScript, ""));
            Check("rejects a listener with no image evidence",
                !ServiceProbe.MatchesExpectedScript(new PortOwnerInfo
                {
                    Owner = PortOwner.PiWeb,
                    ScriptPath = expectedScript
                }, expectedScript, expectedNode));
            Check("accepts another Node.js image for the same script",
                ServiceProbe.MatchesExpectedScript(new PortOwnerInfo
                {
                    Owner = PortOwner.PiWeb,
                    ScriptPath = expectedScript,
                    ImagePath = @"C:\other\nodejs\node.exe"
                }, expectedScript, expectedNode));
            Check("rejects a non-Node image carrying the same pi-web script",
                !ServiceProbe.MatchesExpectedScript(new PortOwnerInfo
                {
                    Owner = PortOwner.PiWeb,
                    ScriptPath = expectedScript,
                    ImagePath = typeof(SelfTest).Assembly.Location
                }, expectedScript, expectedNode));
        }

        private static void PathSplitTests()
        {
            List<string> dirs = EnvironmentProbe.SplitPath(" C:\\a ;\"C:\\b\";;c:\\A ");
            CheckEqual("path split count", 2, dirs.Count);
            CheckEqual("path split first", "C:\\a", dirs[0]);
            CheckEqual("path split second", "C:\\b", dirs[1]);
            CheckEqual("path split empty", 0, EnvironmentProbe.SplitPath("").Count);
        }

        private static void ProxySettingsTests()
        {
            ProxySettings proxy;
            string error;
            Check("empty proxy is valid", ProxySettings.TryParse("", out proxy, out error));
            CheckEqual("empty proxy kind", ProxyKind.None, proxy.Kind);
            Check("HTTP proxy parses",
                ProxySettings.TryParse("http://127.0.0.1:7890", out proxy, out error)
                && proxy.Kind == ProxyKind.Http && proxy.Host == "127.0.0.1" && proxy.Port == 7890);
            Check("SOCKS5 proxy parses",
                ProxySettings.TryParse("socks5://user:pass@127.0.0.1:1080", out proxy, out error)
                && proxy.Kind == ProxyKind.Socks5 && proxy.User == "user" && proxy.Password == "pass");
            CheckEqual("proxy display hides credentials", "socks5://127.0.0.1:1080", proxy.Display);
            Check("invalid proxy scheme rejected",
                !ProxySettings.TryParse("ftp://127.0.0.1:21", out proxy, out error));
            Check("proxy path rejected",
                !ProxySettings.TryParse("http://127.0.0.1:8080/path", out proxy, out error));
            Check("explicit proxy port zero is rejected",
                !ProxySettings.TryParse("http://127.0.0.1:0", out proxy, out error));
            Check("SOCKS5 proxy defaults to port 1080",
                ProxySettings.TryParse("socks5://127.0.0.1", out proxy, out error)
                && proxy.Port == 1080);
        }

        private static void ProxyConnectionTests()
        {
            int httpPort = StartHttpProxy();
            string error;
            Check("HTTP proxy test", ProxySettings.Test("http://127.0.0.1:" + httpPort, out error));
            int socksPort = StartSocksProxy();
            Check("SOCKS proxy test", ProxySettings.Test("socks5://127.0.0.1:" + socksPort, out error));
        }

        private static int StartHttpProxy()
        {
            TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Thread worker = new Thread(delegate ()
            {
                try
                {
                    using (TcpClient client = listener.AcceptTcpClient())
                    using (NetworkStream stream = client.GetStream())
                    {
                        byte[] buffer = new byte[4096];
                        int total = 0;
                        while (total < buffer.Length)
                        {
                            int read = stream.Read(buffer, total, buffer.Length - total);
                            if (read <= 0) break;
                            total += read;
                            string text = Encoding.ASCII.GetString(buffer, 0, total);
                            if (text.Contains("\r\n\r\n")) break;
                        }
                        byte[] reply = Encoding.ASCII.GetBytes(
                            "HTTP/1.1 200 Connection established\r\n\r\n");
                        stream.Write(reply, 0, reply.Length);
                    }
                }
                catch (Exception) { }
                finally { listener.Stop(); }
            });
            worker.IsBackground = true;
            worker.Start();
            return port;
        }

        private static int StartSocksProxy()
        {
            TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Thread worker = new Thread(delegate ()
            {
                try
                {
                    using (TcpClient client = listener.AcceptTcpClient())
                    using (NetworkStream stream = client.GetStream())
                    {
                        byte[] greeting = new byte[3];
                        ReadExact(stream, greeting);
                        byte[] method = new byte[] { 5, 0 };
                        stream.Write(method, 0, method.Length);

                        byte[] request = new byte[4];
                        ReadExact(stream, request);
                        if (request[3] == 3)
                        {
                            int length = stream.ReadByte();
                            if (length < 0) return;
                            byte[] rest = new byte[length + 2];
                            ReadExact(stream, rest);
                        }
                        byte[] reply = new byte[]
                        {
                            5, 0, 0, 1, 127, 0, 0, 1, 0, 80
                        };
                        stream.Write(reply, 0, reply.Length);
                    }
                }
                catch (Exception) { }
                finally { listener.Stop(); }
            });
            worker.IsBackground = true;
            worker.Start();
            return port;
        }

        private static void SocksBridgeTests()
        {
            int echoPort = StartEchoServer();
            int socksPort = StartForwardingSocksProxy(echoPort);
            ProxySettings proxy;
            string error;
            Check("bridge SOCKS proxy parses",
                ProxySettings.TryParse("socks5://127.0.0.1:" + socksPort, out proxy, out error));

            using (SocksHttpBridge bridge = new SocksHttpBridge(proxy))
            using (TcpClient client = new TcpClient())
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                client.Connect(IPAddress.Loopback, bridge.Port);
                NetworkStream stream = client.GetStream();
                byte[] connect = Encoding.ASCII.GetBytes(
                    "CONNECT 127.0.0.1:" + echoPort + " HTTP/1.1\r\n"
                    + "Host: 127.0.0.1:" + echoPort + "\r\n\r\n");
                stream.Write(connect, 0, connect.Length);
                stream.Flush();

                string header = ReadHeader(stream);
                Check("bridge accepts the current process",
                    header != null && header.StartsWith("HTTP/1.1 200", StringComparison.Ordinal));
                if (header == null || !header.StartsWith("HTTP/1.1 200", StringComparison.Ordinal))
                    return;

                byte[] payload = new byte[] { 1, 2, 3 };
                stream.Write(payload, 0, payload.Length);
                stream.Flush();
                byte[] reply = new byte[3];
                ReadExact(stream, reply);
                Check("bridge relays tunnel bytes",
                    reply[0] == 1 && reply[1] == 2 && reply[2] == 3);
            }
        }

        private static void ProxyResetTests()
        {
            ProxyTransport.Reset();
            string error;
            Check("proxy reset configures a bridge",
                ProxyTransport.Configure("socks5://127.0.0.1:1", out error));
            System.Reflection.FieldInfo field = typeof(ProxyTransport).GetField(
                "_bridge", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            SocksHttpBridge bridge = field == null ? null : field.GetValue(null) as SocksHttpBridge;
            Check("proxy bridge exists before reset", bridge != null);
            if (bridge == null)
            {
                ProxyTransport.Reset();
                return;
            }

            ProxyTransport.Reset();
            SocksHttpBridge after = field.GetValue(null) as SocksHttpBridge;
            Check("proxy reset releases the bridge", after == null);
            ProxyTransport.Reset();
        }

        private static int StartEchoServer()
        {
            TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Thread worker = new Thread(delegate ()
            {
                try
                {
                    using (TcpClient client = listener.AcceptTcpClient())
                    using (NetworkStream stream = client.GetStream())
                    {
                        byte[] payload = new byte[3];
                        ReadExact(stream, payload);
                        stream.Write(payload, 0, payload.Length);
                        stream.Flush();
                    }
                }
                catch (Exception) { }
                finally { listener.Stop(); }
            });
            worker.IsBackground = true;
            worker.Start();
            return port;
        }

        private static int StartForwardingSocksProxy(int echoPort)
        {
            TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Thread worker = new Thread(delegate ()
            {
                try
                {
                    using (TcpClient client = listener.AcceptTcpClient())
                    using (NetworkStream stream = client.GetStream())
                    {
                        byte[] greeting = new byte[3];
                        ReadExact(stream, greeting);
                        stream.Write(new byte[] { 5, 0 }, 0, 2);

                        byte[] request = new byte[4];
                        ReadExact(stream, request);
                        if (request[3] == 1) ReadExact(stream, new byte[6]);
                        else if (request[3] == 4) ReadExact(stream, new byte[18]);
                        else
                        {
                            int length = stream.ReadByte();
                            if (length < 0) return;
                            ReadExact(stream, new byte[length + 2]);
                        }

                        using (TcpClient target = new TcpClient())
                        {
                            target.Connect(IPAddress.Loopback, echoPort);
                            stream.Write(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 }, 0, 10);
                            RelayRaw(client, target);
                        }
                    }
                }
                catch (Exception) { }
                finally { listener.Stop(); }
            });
            worker.IsBackground = true;
            worker.Start();
            return port;
        }

        private static void RelayRaw(TcpClient first, TcpClient second)
        {
            NetworkStream left = first.GetStream();
            NetworkStream right = second.GetStream();
            Thread upload = new Thread(delegate ()
            {
                try { CopyRaw(left, right); } catch (Exception) { }
            });
            Thread download = new Thread(delegate ()
            {
                try { CopyRaw(right, left); } catch (Exception) { }
            });
            upload.IsBackground = true;
            download.IsBackground = true;
            upload.Start();
            download.Start();
            upload.Join(5000);
            download.Join(5000);
        }

        private static void CopyRaw(Stream input, Stream output)
        {
            byte[] buffer = new byte[4096];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                output.Write(buffer, 0, read);
                output.Flush();
            }
        }

        private static string ReadHeader(Stream stream)
        {
            MemoryStream data = new MemoryStream();
            int state = 0;
            while (data.Length < 8192)
            {
                int value = stream.ReadByte();
                if (value < 0) break;
                data.WriteByte((byte)value);
                if ((state == 0 && value == '\r') || (state == 1 && value == '\n')
                    || (state == 2 && value == '\r') || (state == 3 && value == '\n'))
                {
                    state++;
                    if (state == 4) break;
                }
                else
                {
                    state = value == '\r' ? 1 : 0;
                }
            }
            return data.Length == 0 ? null : Encoding.ASCII.GetString(data.ToArray());
        }

        private static void ReadExact(Stream stream, byte[] buffer)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = stream.Read(buffer, offset, buffer.Length - offset);
                if (read <= 0) throw new EndOfStreamException();
                offset += read;
            }
        }

        private static void PendingInstallTests()
        {
            string root = Path.Combine(Path.GetTempPath(), "pi-web-tray-pending-" + Guid.NewGuid().ToString("N"));
            Config config = new Config();
            config.OutputDir = root;
            try
            {
                Directory.CreateDirectory(root);
                Check("no pending install initially", !Installer.HasPending(config));
                Check("pending marker can be written", Installer.MarkPending(config));
                Check("pending install is detected", Installer.HasPending(config));
                Installer.ClearPending(config);
                Check("pending install can be cleared", !Installer.HasPending(config));

                string file = Path.Combine(root, "not-a-directory");
                File.WriteAllText(file, "x");
                config.OutputDir = file;
                Check("pending marker reports an unusable output directory",
                    !Installer.MarkPending(config));
            }
            finally
            {
                try { Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        private static void InstallerProgressTests()
        {
            Installer.ResetProgress();
            InstallProgress progress = Installer.Snapshot();
            Check("install progress resets step count", progress.StepCount == 0);
            Check("install progress resets step", progress.Step == 0);
            Check("install progress resets the last npm line",
                string.IsNullOrEmpty(progress.LastLine));
        }

        private static void NodeDownloadTests()
        {
            CheckEqual("Windows 7 Node.js download", NodeDownloads.Windows7Url,
                NodeDownloads.UrlFor(new Version(6, 1, 7601)));
            CheckEqual("Windows 8.1 Node.js download", NodeDownloads.Windows81Url,
                NodeDownloads.UrlFor(new Version(6, 3, 9600)));
            CheckEqual("newer Windows Node.js download", NodeDownloads.DefaultUrl,
                NodeDownloads.UrlFor(new Version(10, 0, 19045)));
            CheckEqual("unknown Windows Node.js download", NodeDownloads.DefaultUrl,
                NodeDownloads.UrlFor(null));
            Check("current Windows version is readable", WindowsVersion.Current.Major >= 6);
            Check("legacy download uses the pinned version",
                NodeDownloads.Windows7Url.Contains(NodeDownloads.PinnedVersion));
            Check("8.1 download uses the pinned version",
                NodeDownloads.Windows81Url.Contains(NodeDownloads.PinnedVersion));
            Check("Windows 7 uses the community build",
                NodeDownloads.UsesCommunityBuild(new Version(6, 1, 7601)));
            Check("Windows 8.1 does not use the community build",
                !NodeDownloads.UsesCommunityBuild(new Version(6, 3, 9600)));
            Check("Windows 10 does not use the community build",
                !NodeDownloads.UsesCommunityBuild(new Version(10, 0, 19045)));
            Check("no community build without a version",
                !NodeDownloads.UsesCommunityBuild(null));

            // The console hint shown by --install must carry the same link as the tray menu.
            L.Use("en");
            Check("console hint carries the download url",
                L.T("install.installNode", ProbeResult.NodeMinimum, NodeDownloads.Windows7Url)
                    .Contains(NodeDownloads.Windows7Url));

            string missingBody = L.T("node.missingBody", "Node.js was not found",
                ProbeResult.NodeMinimum, NodeDownloads.DefaultUrl);
            Check("missing Node prompt carries the minimum version",
                missingBody.Contains(ProbeResult.NodeMinimum));
            Check("missing Node prompt carries the download url",
                missingBody.Contains(NodeDownloads.DefaultUrl));
            Check("missing Node prompt keeps the reason", missingBody.Contains("was not found"));
        }

        private static void NodePresenceTests()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-node-presence-" + Guid.NewGuid().ToString("N"));
            string node = Path.Combine(root, "node.exe");
            Config config = new Config();
            config.NodePath = node;
            try
            {
                Check("configured Node candidate is listed",
                    EnvironmentProbe.NodeCandidates(config).Contains(node));
                Check("a missing configured Node path is not authoritative",
                    !EnvironmentProbe.HasUsableConfiguredNodePath(config));

                string missing = EnvironmentProbe.NodePresenceSignature(config);
                Check("missing configured Node is not in the signature",
                    missing.IndexOf(node, StringComparison.OrdinalIgnoreCase) < 0);

                Directory.CreateDirectory(root);
                File.WriteAllBytes(node, new byte[] { 0x4D, 0x5A });
                Check("an existing configured Node path is authoritative",
                    EnvironmentProbe.HasUsableConfiguredNodePath(config));
                string installed = EnvironmentProbe.NodePresenceSignature(config);
                Check("installed Node is in the signature",
                    installed.IndexOf(node, StringComparison.OrdinalIgnoreCase) >= 0);
                Check("Node signature changes when node.exe appears",
                    !string.Equals(missing, installed, StringComparison.Ordinal));

                File.Delete(node);
                Check("a removed configured Node path becomes non-authoritative",
                    !EnvironmentProbe.HasUsableConfiguredNodePath(config));
                string removed = EnvironmentProbe.NodePresenceSignature(config);
                Check("removed Node is no longer in the signature",
                    removed.IndexOf(node, StringComparison.OrdinalIgnoreCase) < 0);
                Check("Node signature changes when node.exe disappears",
                    !string.Equals(installed, removed, StringComparison.Ordinal));
            }
            finally
            {
                try { Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        private static void NodePresenceStateTests()
        {
            NodePresenceState state = new NodePresenceState();
            Check("node presence starts unknown", !state.Known && !state.Present);
            Check("first empty fingerprint is a silent baseline",
                !state.Update("") && state.Known && !state.Present);
            Check("still empty is not a second event", !state.Update(""));
            Check("appearing Node.js is an event",
                state.Update("node") && state.Present);
            Check("same Node.js fingerprint is quiet", !state.Update("node"));

            Check("first missing sample keeps the old state",
                !state.Update("") && state.Present);
            Check("confirmed missing Node.js is an event",
                state.Update("") && !state.Present);
            Check("missing Node.js stays quiet", !state.Update(""));
            Check("restored Node.js is an event",
                state.Update("node") && state.Present);

            NodePresenceState transient = new NodePresenceState();
            transient.Update("node");
            Check("one missing sample is ignored during an upgrade",
                !transient.Update("") && transient.Present);
            Check("Node.js returning before confirmation is quiet",
                !transient.Update("node") && transient.Present);
        }

        private static void QuoteTests()
        {
            CheckEqual("quote plain", "\"C:\\Program Files\\node.exe\"", Shell.Quote("C:\\Program Files\\node.exe"));
            CheckEqual("cmd line", "/d /v:off /s /c \"cmd\"", Shell.CmdLine("cmd"));
            CheckEqual("quote arg plain", "\"abc\"", Shell.QuoteArg("abc"));
            CheckEqual("quote arg spaces", "\"a b\"", Shell.QuoteArg("a b"));
            CheckEqual("quote arg trailing slash", "\"C:\\dir\\\\\"", Shell.QuoteArg("C:\\dir\\"));
            CheckEqual("quote arg embedded quote", "\"a\\\"b\"", Shell.QuoteArg("a\"b"));
            CheckEqual("quote arg null", "\"\"", Shell.QuoteArg(null));
            CheckEqual("cmd quote escapes percent", "\"C:\\x\"^%\"PATH\"^%\"\"",
                Shell.CmdQuote("C:\\x%PATH%"));
            bool controlRejected = false;
            try { Shell.CmdQuote("a\nb"); }
            catch (ArgumentException) { controlRejected = true; }
            Check("cmd quote rejects control characters", controlRejected);
            CheckEqual("path prefix trims trailing separators", @"C:\Dir",
                ProcessRunner.PathPrefix(@"C:\Dir\"));
            CheckEqual("path prefix preserves a drive root", @"C:\",
                ProcessRunner.PathPrefix(@"C:\"));
            CheckEqual("path prefix ignores an empty directory", "",
                ProcessRunner.PathPrefix(""));
            Check("empty path prefix does not create an empty PATH entry",
                !ProcessRunner.WithPathPrefix("").ContainsKey("PATH"));
        }

        private static void IniReadTests()
        {
            string path = Path.Combine(Path.GetTempPath(), "pi-web-tray-selftest.ini");
            try
            {
                File.WriteAllText(path,
                    "; comment\r\nLanguage = en\r\nPort=30141   ; trailing note\r\nEmpty=\r\n"
                    + "WorkDir=C:\\work;old\r\nQuoted=\"C:\\Program Files\\x\"\r\nHash=https://example.test/#frag\r\n",
                    new UTF8Encoding(false));

                CheckEqual("ini read language", "en", Config.ReadIniValue(path, "language"));
                CheckEqual("ini read padded key", "en", Config.ReadIniValue(path, "  Language  "));
                CheckEqual("ini strips trailing comment", "30141", Config.ReadIniValue(path, "port"));
                CheckEqual("ini empty value", "", Config.ReadIniValue(path, "empty"));
                CheckEqual("ini missing key", "", Config.ReadIniValue(path, "nope"));
                CheckEqual("ini missing file", "", Config.ReadIniValue(path + ".missing", "port"));
                CheckEqual("ini keeps semicolon in value", "C:\\work;old", Config.ReadIniValue(path, "workdir"));
                CheckEqual("ini unquotes value", "C:\\Program Files\\x", Config.ReadIniValue(path, "quoted"));
                CheckEqual("ini keeps hash in value", "https://example.test/#frag", Config.ReadIniValue(path, "hash"));

                string key;
                string value;
                Check("ini rejects comment line", !Config.TryParseLine("; Port=1", out key, out value));
                Check("ini rejects line without equals", !Config.TryParseLine("Port", out key, out value));
                Check("ini rejects empty key", !Config.TryParseLine("=1", out key, out value));
                Check("drive root uses the data directory", Config.IsSystemDirectory(Path.GetPathRoot(Path.GetTempPath())));
                Check("user data directory stays portable", !Config.IsSystemDirectory(Path.Combine(Shell.LocalAppData(), "pi-web-tray-selftest")));

                string writePath = path + ".write";
                try
                {
                    Config writeConfig = new Config();
                    writeConfig.IniPath = writePath;
                    List<KeyValuePair<string, string>> values = new List<KeyValuePair<string, string>>();
                    values.Add(new KeyValuePair<string, string>("Port", "30200"));
                    values.Add(new KeyValuePair<string, string>("NodePath", "C:/work;old"));
                    values.Add(new KeyValuePair<string, string>("NpmRegistry", "https://example.test/#frag"));
                    values.Add(new KeyValuePair<string, string>("Proxy", "http://user:p\"ass;x@host:8080"));
                    values.Add(new KeyValuePair<string, string>("Language", "zh-Hant"));
                    Check("ini values written", writeConfig.SetValues(values));
                    string parsedKey;
                    string parsedValue;
                    CheckEqual("ini quoted semicolon parses", "C:/work;old",
                        Config.TryParseLine("NodePath=\"C:/work;old\"", out parsedKey, out parsedValue)
                            ? parsedValue : "parse-failed");
                    CheckEqual("ini doubled quote parses", "a\"b;c",
                        Config.TryParseLine("Proxy=\"a\"\"b;c\"", out parsedKey, out parsedValue)
                            ? parsedValue : "parse-failed");
                    CheckEqual("ini closed quote ignores trailing text", "abc",
                        Config.TryParseLine("Key=\"abc\" tail", out parsedKey, out parsedValue)
                            ? parsedValue : "parse-failed");
                    CheckEqual("ini unterminated double quote recovers content", "C:/node",
                        Config.TryParseLine("NodePath=\"C:/node", out parsedKey, out parsedValue)
                            ? parsedValue : "parse-failed");
                    CheckEqual("ini unterminated single quote recovers content", "latest",
                        Config.TryParseLine("InstallTag='latest", out parsedKey, out parsedValue)
                            ? parsedValue : "parse-failed");
                    CheckEqual("ini unterminated quote keeps doubled quotes", "a\"b",
                        Config.TryParseLine("Proxy=\"a\"\"b", out parsedKey, out parsedValue)
                            ? parsedValue : "parse-failed");
                    CheckEqual("ini written port", "30200", Config.ReadIniValue(writePath, "port"));
                    CheckEqual("ini written semicolon path", "C:/work;old", Config.ReadIniValue(writePath, "NodePath"));
                    CheckEqual("ini written hash URL", "https://example.test/#frag", Config.ReadIniValue(writePath, "npmregistry"));
                    CheckEqual("ini written quoted value round-trips",
                        "http://user:p\"ass;x@host:8080", Config.ReadIniValue(writePath, "proxy"));
                    CheckEqual("ini written language", "zh-Hant", Config.ReadIniValue(writePath, "language"));

                    File.WriteAllText(writePath, "Port=1\nPort=2\n", new UTF8Encoding(false));
                    Check("duplicate ini key is rewritten", writeConfig.SetValue("Port", "30333"));
                    CheckEqual("duplicate ini key keeps the new value", "30333",
                        Config.ReadIniValue(writePath, "port"));
                    string duplicateText = File.ReadAllText(writePath);
                    Check("duplicate ini key leaves no stale copies",
                        !duplicateText.Contains("Port=1") && !duplicateText.Contains("Port=2"));

                    string hardTarget = path + ".hard-target";
                    string hardLink = path + ".hard-link";
                    try
                    {
                        File.WriteAllText(hardTarget, "Port=30500\n", new UTF8Encoding(false));
                        if (CreateHardLinkW(hardLink, hardTarget, IntPtr.Zero))
                        {
                            CheckEqual("a hard-linked ini is not read", "",
                                Config.ReadIniValue(hardLink, "port"));
                            Config hardConfig = new Config();
                            hardConfig.IniPath = hardLink;
                            Check("a hard-linked ini is not rewritten",
                                !hardConfig.SetValue("Port", "30501"));
                            CheckEqual("a rejected hard-linked ini leaves its target unchanged",
                                "Port=30500\n", File.ReadAllText(hardTarget));
                        }
                    }
                    finally
                    {
                        try { File.Delete(hardLink); } catch (Exception) { }
                        try { File.Delete(hardTarget); } catch (Exception) { }
                    }
                }
                finally
                {
                    try { File.Delete(writePath); } catch (Exception) { }
                }
            }
            finally
            {
                try { File.Delete(path); } catch (Exception) { }
            }
        }

        private static void InstanceSuffixTests()
        {
            string original = Environment.GetEnvironmentVariable("PI_WEB_TRAY_INSTANCE");
            try
            {
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", null);
                CheckEqual("suffix none", "", Instance.Suffix);
                Check("mutex default", Instance.MutexName.EndsWith("C2B1B0", StringComparison.Ordinal));

                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", "dev");
                CheckEqual("suffix dev", ".dev", Instance.Suffix);
                Check("mutex suffixed", Instance.MutexName.EndsWith(".dev", StringComparison.Ordinal));

                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", "a b/c\\d");
                string sanitisedSuffix = Instance.Suffix;
                Check("suffix sanitised has a stable prefix",
                    sanitisedSuffix.StartsWith(".abcd-", StringComparison.Ordinal));

                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", "abcd");
                Check("sanitised names cannot collide with a literal name",
                    !string.Equals(sanitisedSuffix, Instance.Suffix, StringComparison.Ordinal));

                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", "Dev");
                CheckEqual("suffix is case-normalized", ".dev", Instance.Suffix);

                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", new string('x', 80));
                CheckEqual("suffix truncated with a collision-resistant hash", 42,
                    Instance.Suffix.Length);

                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", "@@@");
                Check("an invalid instance does not become the default instance",
                    Instance.Suffix.Length > 1 && Instance.Suffix != ".i");
            }
            finally
            {
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", original);
            }
        }

        private static void InstanceHomeIsolationTests()
        {
            string originalHome = Environment.GetEnvironmentVariable("PI_WEB_TRAY_HOME");
            string originalInstance = Environment.GetEnvironmentVariable("PI_WEB_TRAY_INSTANCE");
            string temp = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-home-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(temp);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_HOME", temp);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", null);
                CheckEqual("HOME override is honored", Path.GetFullPath(temp), TrayState.Folder);

                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", "dev");
                CheckEqual("HOME plus instance keeps the data isolated",
                    Path.Combine(Path.GetFullPath(temp), "pi-web-tray.dev"), TrayState.Folder);

                Environment.SetEnvironmentVariable("PI_WEB_TRAY_HOME", null);
                Check("instance suffix remains in the default data path",
                    TrayState.Folder.EndsWith("pi-web-tray.dev", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_HOME", originalHome);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", originalInstance);
                try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch (Exception) { }
            }
        }

        private static void EnvironmentHardeningTests()
        {
            System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo();
            psi.EnvironmentVariables["NODE_OPTIONS"] = "--require evil.js";
            psi.EnvironmentVariables["npm_config_script_shell"] = "evil.exe";
            psi.EnvironmentVariables["COR_PROFILER"] = "evil";
            psi.EnvironmentVariables["COMPlus_Test"] = "1";
            ProcessRunner.HardenEnvironment(psi, true);
            Check("elevated child drops NODE_OPTIONS", !psi.EnvironmentVariables.ContainsKey("NODE_OPTIONS"));
            Check("elevated child drops npm_config_*", !psi.EnvironmentVariables.ContainsKey("npm_config_script_shell"));
            Check("elevated child drops COR_PROFILER", !psi.EnvironmentVariables.ContainsKey("COR_PROFILER"));
            Check("elevated child drops COMPlus_*", !psi.EnvironmentVariables.ContainsKey("COMPlus_Test"));
            Check("elevated child has an absolute ComSpec",
                Path.IsPathRooted(psi.EnvironmentVariables["ComSpec"] ?? ""));

            System.Diagnostics.ProcessStartInfo normal = new System.Diagnostics.ProcessStartInfo();
            normal.EnvironmentVariables["NODE_OPTIONS"] = "--require user.js";
            ProcessRunner.HardenEnvironment(normal, false);
            Check("non-elevated child keeps user environment",
                normal.EnvironmentVariables.ContainsKey("NODE_OPTIONS"));
        }

        private static void OperationLockTests()
        {
            string name = @"Local\PiWebTray.SelfTest." + Guid.NewGuid().ToString("N");
            bool blocked = false;
            using (OperationLock first = OperationLock.TryAcquire(name))
            {
                Check("operation lock can be acquired", first != null);
                Check("a lock held by the current thread is not reported available",
                    !OperationLock.IsAvailable(name));
                if (first != null)
                {
                    Thread other = new Thread(delegate ()
                    {
                        using (OperationLock second = OperationLock.TryAcquire(name))
                            blocked = second == null;
                    });
                    other.IsBackground = true;
                    other.Start();
                    if (!other.Join(5000)) blocked = false;
                }
            }

            Check("operation lock is not re-entrant across threads", blocked);
            using (OperationLock after = OperationLock.TryAcquire(name))
                Check("operation lock is released", after != null);

            // The stop lock is acquired by the UI thread and released by the stop
            // worker. A Mutex would reject that release; the cross-thread lock must not.
            string crossName = @"Local\PiWebTray.SelfTestCross." + Guid.NewGuid().ToString("N");
            OperationLock cross = OperationLock.TryAcquireCrossThread(crossName);
            Check("cross-thread lock can be acquired", cross != null);
            if (cross != null)
            {
                Check("a held cross-thread lock is not reported available",
                    !OperationLock.IsAvailable(crossName));
                bool blockedCross = false;
                Thread probe = new Thread(delegate ()
                {
                    using (OperationLock second = OperationLock.TryAcquireCrossThread(crossName))
                        blockedCross = second == null;
                });
                probe.IsBackground = true;
                probe.Start();
                if (!probe.Join(5000)) blockedCross = false;
                Check("cross-thread lock is exclusive", blockedCross);

                bool released = false;
                Thread releaser = new Thread(delegate ()
                {
                    try { cross.Dispose(); released = true; } catch (Exception) { }
                });
                releaser.IsBackground = true;
                releaser.Start();
                if (!releaser.Join(5000)) released = false;
                Check("cross-thread lock releases from another thread", released);

                using (OperationLock after = OperationLock.TryAcquireCrossThread(crossName))
                    Check("cross-thread lock is released", after != null);
                if (!released) cross.Dispose();
                Check("a released cross-thread lock is reported available",
                    OperationLock.IsAvailable(crossName));
            }

            CheckEqual("update lock name is stable",
                OperationLock.UpdateName(@"C:\Apps\PiWebTray"),
                OperationLock.UpdateName(@"c:\apps\piwebtray\"));
            Check("update lock names differ by installation",
                !string.Equals(OperationLock.UpdateName(@"C:\Apps\One"),
                    OperationLock.UpdateName(@"C:\Apps\Two"), StringComparison.Ordinal));
            Check("operation locks use the global namespace",
                OperationLock.UpdateName(@"C:\Apps\One").StartsWith(@"Global\",
                    StringComparison.OrdinalIgnoreCase));
            CheckEqual("stop lock is scoped to the instance",
                @"Local\PiWebTray.StopLock" + Instance.Suffix, OperationLock.StopName);
            Check("stop lock does not collide with the stop event",
                !string.Equals(OperationLock.StopName, Instance.StopSignalName,
                    StringComparison.OrdinalIgnoreCase));
        }

        private static void SignalTests()
        {
            string name = @"Local\PiWebTray.SelfTest.Signal."
                + Guid.NewGuid().ToString("N");
            Check("sending to a missing signal fails", !Program.SendSignal(name));
            bool exists = false;
            try
            {
                using (EventWaitHandle missing = EventWaitHandle.OpenExisting(name))
                {
                    exists = true;
                }
            }
            catch (Exception)
            {
            }
            Check("a failed signal is not created", !exists);

            bool created;
            using (EventWaitHandle signal = new EventWaitHandle(false,
                EventResetMode.AutoReset, name, out created))
            using (EventWaitHandle waiter = EventWaitHandle.OpenExisting(name))
            {
                Check("sending to an existing signal succeeds", Program.SendSignal(name));
                Check("the existing signal receives the event", waiter.WaitOne(1000));
            }
        }

        private static void AutostartPathTests()
        {
            string temp = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-autostart-" + Guid.NewGuid().ToString("N"));
            string exe = Path.Combine(temp, "pi-web-tray.exe");
            try
            {
                Directory.CreateDirectory(temp);
                File.WriteAllText(exe, "test");
                Check("user-writable install is detected", Autostart.IsUserWritableInstall(exe));

                string message;
                Check("admin autostart is refused for a user-writable install",
                    !Autostart.Apply(true, true, false, exe, out message)
                    && !string.IsNullOrEmpty(message));

                string originalInstance = Environment.GetEnvironmentVariable(
                    "PI_WEB_TRAY_INSTANCE");
                try
                {
                    Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", "named-selftest");
                    Check("named instance autostart is refused instead of starting the default instance",
                        !Autostart.Apply(true, false, false, exe, out message)
                        && !string.IsNullOrEmpty(message));
                }
                finally
                {
                    Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE",
                        originalInstance);
                }

                CheckEqual("task user matches current SID", true,
                    Autostart.TaskUserIdMatchesCurrentUser(
                        System.Security.Principal.WindowsIdentity.GetCurrent().User.Value));
                Check("task user rejects another SID",
                    !Autostart.TaskUserIdMatchesCurrentUser("S-1-5-21-1-2-3-4"));
                Check("an unresolved bare user name is not treated as the current user",
                    !Autostart.TaskUserIdMatchesCurrentUser(
                        "pi-web-tray-no-such-user-" + Guid.NewGuid().ToString("N")));
                Check("task without UserId is the legacy any-user task",
                    Autostart.TaskUserIdMatchesCurrentUser(""));
                Check("task-not-found output is recognized",
                    Autostart.IsTaskNotFoundOutput("ERROR: " + new Win32Exception(2).Message));
                Check("access-denied output is not treated as absent",
                    !Autostart.IsTaskNotFoundOutput("ERROR: " + new Win32Exception(5).Message));
                MethodInfo queryTask = typeof(Autostart).GetMethod("QueryTaskOrUnknown",
                    BindingFlags.Static | BindingFlags.NonPublic);
                Check("task query helper is available", queryTask != null);
                if (queryTask != null)
                {
                    object missingTask = null;
                    try
                    {
                        missingTask = queryTask.Invoke(null, new object[]
                        {
                            "PiWebTray-NoSuch-" + Guid.NewGuid().ToString("N")
                        });
                    }
                    catch (Exception)
                    {
                    }
                    Check("a genuinely missing task is reported absent",
                        missingTask is bool && (bool)missingTask == false);
                }

                string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                if (!string.IsNullOrEmpty(programFiles))
                {
                    Check("Program Files is treated as protected",
                        !Autostart.IsUserWritableInstall(Path.Combine(programFiles, "pi-web-tray.exe")));
                }

                CheckEqual("quoted Run value target",
                    @"C:\Apps\Pi Web Tray\pi-web-tray.exe",
                    Autostart.RunValueTarget("\"C:\\Apps\\Pi Web Tray\\pi-web-tray.exe\" --autostart"));
                CheckEqual("unquoted Run value target",
                    @"C:\Apps\pi-web-tray.exe",
                    Autostart.RunValueTarget(@"C:\Apps\pi-web-tray.exe --autostart"));
                CheckEqual("empty Run value target", "", Autostart.RunValueTarget(""));

                string command = Autostart.BuildSecureDirectoryCommand(
                    @"C:\Program Files\Pi Web Tray");
                Check("repair uses icacls",
                    command.Contains(Shell.Quote(Sys.SystemExecutable("icacls.exe"))));
                Check("repair sets an Administrators owner",
                    command.Contains(" /setowner \"*S-1-5-32-544\" /t /l"));
                Check("repair resets the root ACL first",
                    command.Contains(" /reset && "));
                Check("repair removes inherited ACLs", command.Contains(" /inheritance:r"));
                Check("repair grants SYSTEM full control",
                    command.Contains("*S-1-5-18:(OI)(CI)F"));
                Check("repair grants Administrators full control",
                    command.Contains("*S-1-5-32-544:(OI)(CI)F"));
                Check("repair leaves Users read-only",
                    command.Contains("*S-1-5-32-545:(OI)(CI)RX"));
                Check("repair resets child file ACLs", command.Contains("\\*\" /reset /t /l"));
            }
            finally
            {
                try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch (Exception) { }
            }
        }

        private static void AutostartAclTests()
        {
            SecurityIdentifier otherUser = new SecurityIdentifier(
                "S-1-5-21-1111111111-2222222222-3333333333-1001");
            SecurityIdentifier localSystem = new SecurityIdentifier(
                WellKnownSidType.LocalSystemSid, null);
            SecurityIdentifier administrators = new SecurityIdentifier(
                WellKnownSidType.BuiltinAdministratorsSid, null);

            DirectorySecurity write = new DirectorySecurity();
            write.AddAccessRule(new FileSystemAccessRule(otherUser,
                FileSystemRights.Modify, AccessControlType.Allow));
            Check("another user's write ACE is treated as unsafe",
                Autostart.HasUnsafeAccess(write, FileSystemRights.WriteData));

            DirectorySecurity read = new DirectorySecurity();
            read.AddAccessRule(new FileSystemAccessRule(otherUser,
                FileSystemRights.ReadAndExecute, AccessControlType.Allow));
            Check("another user's read ACE is not treated as write access",
                !Autostart.HasUnsafeAccess(read, FileSystemRights.WriteData));

            DirectorySecurity inheritOnly = new DirectorySecurity();
            inheritOnly.AddAccessRule(new FileSystemAccessRule(otherUser,
                FileSystemRights.Modify, InheritanceFlags.ContainerInherit
                    | InheritanceFlags.ObjectInherit,
                PropagationFlags.InheritOnly, AccessControlType.Allow));
            Check("inherit-only write ACE does not apply to this object",
                !Autostart.HasUnsafeAccess(inheritOnly, FileSystemRights.WriteData));

            DirectorySecurity trusted = new DirectorySecurity();
            trusted.AddAccessRule(new FileSystemAccessRule(localSystem,
                FileSystemRights.FullControl, AccessControlType.Allow));
            trusted.AddAccessRule(new FileSystemAccessRule(administrators,
                FileSystemRights.FullControl, AccessControlType.Allow));
            Check("SYSTEM and Administrators write ACEs are trusted",
                !Autostart.HasUnsafeAccess(trusted, FileSystemRights.WriteData));

            DirectorySecurity untrustedOwner = new DirectorySecurity();
            untrustedOwner.SetOwner(otherUser);
            Check("another user as owner is untrusted",
                Autostart.IsUntrustedOwner(untrustedOwner));

            DirectorySecurity trustedOwner = new DirectorySecurity();
            trustedOwner.SetOwner(localSystem);
            Check("SYSTEM as owner is trusted",
                !Autostart.IsUntrustedOwner(trustedOwner));

            Check("runtime logs are not loaded by the elevated tray",
                !Autostart.IsElevatedLoadedFile("server.log"));
            Check("the portable ini is loaded by the elevated tray",
                Autostart.IsElevatedLoadedFile("pi-web-tray.ini"));
            Check("the update manifest is loaded by the elevated helper",
                Autostart.IsElevatedLoadedFile("pi-web-tray.files.txt"));
            Check("satellite resource DLLs are loaded",
                Autostart.IsElevatedLoadedFile(Path.Combine("zh-Hans", "pi-web-tray.resources.dll")));
            Check("application config files are loaded",
                Autostart.IsElevatedLoadedFile("pi-web-tray.exe.config"));
        }

        private static void PathSafetyHardLinkTests()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-hardlink-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                string target = Path.Combine(root, "target.txt");
                string link = Path.Combine(root, "link.txt");
                File.WriteAllText(target, "hard-link-test");
                Check("a file without a hard link is accepted",
                    !PathSafety.ContainsHardLinkInTree(root));

                string remote = @"\\server\share\pi-web.js";
                // The same spelling is the same file object even when the location is a
                // redirected network profile: refusing it would make the tray unable to
                // recognise its own service. Only a different spelling must not follow a
                // remote or linked path to prove identity.
                Check("an identical UNC file path is the same file",
                    PathSafety.SameLocalFile(remote, remote));
                Check("an identical UNC directory path is the same directory",
                    PathSafety.SameDirectory(@"\\server\share\dir", @"\\server\share\dir"));
                Check("a different UNC spelling does not prove identity",
                    !PathSafety.SameLocalFile(remote, @"\\server\share2\pi-web.js"));

                string junctionTarget = Path.Combine(root, "junction-target");
                string junction = Path.Combine(root, "junction-link");
                Directory.CreateDirectory(junctionTarget);
                string junctionFile = Path.Combine(junctionTarget, "pi-web.js");
                File.WriteAllText(junctionFile, "ordinary local file");
                Check("identical ordinary local file paths remain valid",
                    PathSafety.SameLocalFile(junctionFile, junctionFile));
                if (CreateJunction(junction, junctionTarget))
                {
                    string alias = Path.Combine(junction, "pi-web.js");
                    Check("identical file paths through a junction are the same file",
                        PathSafety.SameLocalFile(alias, alias));
                    Check("an identical junction directory is the same directory",
                        PathSafety.SameDirectory(junction, junction));
                    // A different spelling that crosses the junction must still be rejected.
                    Check("a junction alias does not match its target by identity",
                        !PathSafety.SameLocalFile(alias, junctionFile));
                    Directory.Delete(junction, false);
                }
                else
                {
                    Console.WriteLine("[skip] junctions unavailable for local identity test");
                }

                if (!CreateHardLinkW(link, target, IntPtr.Zero))
                {
                    // FAT/exotic temp volumes cannot create hard links; the method
                    // itself is still covered by the single-link case above.
                    Console.WriteLine("[skip] hard links are unavailable on this temp volume");
                    return;
                }

                Check("a hard link in the installation tree is rejected",
                    PathSafety.ContainsHardLinkInTree(root));
                Check("a hard link is another name for the same file",
                    PathSafety.SameFile(target, link));
                Check("a hard link is still a local file identity",
                    PathSafety.SameLocalFile(target, link));
                Check("a hard link is not a trusted task identity",
                    !PathSafety.SameSingleLinkLocalFile(target, link));
                string other = Path.Combine(root, "other.txt");
                File.WriteAllText(other, "different-file");
                Check("different files are not the same file",
                    !PathSafety.SameFile(target, other));
                string directory = Path.Combine(root, "directory");
                Directory.CreateDirectory(directory);
                Check("a directory compares as the same directory",
                    PathSafety.SameDirectory(directory, Path.Combine(root, ".", "directory")));
                Check("a directory trailing separator is the same directory",
                    PathSafety.SameDirectory(directory,
                        directory + Path.DirectorySeparatorChar));
                Check("different directories are not the same directory",
                    !PathSafety.SameDirectory(directory, root));
                Check("a remote path is not opened for a local identity check",
                    !PathSafety.SameFile(@"\\server\share\missing.txt", target));
                Check("a remote path is never treated as a local task/script file",
                    !PathSafety.SameLocalFile(@"\\server\share\missing.txt", target));
                Check("canonical paths ignore dot segments",
                    string.Equals(PathSafety.CanonicalPath(directory + "\\.\\"),
                        Path.GetFullPath(directory), StringComparison.OrdinalIgnoreCase));
                Check("update locks share one name for equivalent spellings",
                    OperationLock.UpdateName(directory + "\\.\\")
                    == OperationLock.UpdateName(directory));
                using (FileStream stream = new FileStream(link, FileMode.Open,
                    FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    Check("a hard-linked handle is detected",
                        PathSafety.HasMultipleLinks(stream.SafeFileHandle));
                    Check("a handle and its path identify the same file",
                        PathSafety.SameFile(stream.SafeFileHandle, link));
                    Check("a handle and an alias identify the same file",
                        PathSafety.SameFile(stream.SafeFileHandle, target));
                    Check("a handle and another file do not compare equal",
                        !PathSafety.SameFile(stream.SafeFileHandle, other));
                }
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        // Create a directory junction without requiring elevation (mklink /J).
        internal static bool CreateJunction(string link, string target)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
                psi.Arguments = "/c mklink /J \"" + link + "\" \"" + target + "\"";
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                using (Process p = Process.Start(psi))
                {
                    p.WaitForExit(10000);
                    return p.ExitCode == 0;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Verified file I/O must refuse hard links and reparse points so an elevated
        // reader/writer cannot be redirected to a protected file through a planted name.
        private static void SafeFileTests()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-safefile-" + Guid.NewGuid().ToString("N"));
            string target = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-safefile-t-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                Directory.CreateDirectory(target);
                string file = Path.Combine(root, "data.txt");

                Check("WriteVerifiedText creates a new file",
                    SafeFile.WriteVerifiedText(file, "hello\r\nworld", true));
                Check("ReadVerifiedText round-trips content",
                    SafeFile.ReadVerifiedText(file) == "hello\r\nworld");
                string[] lines = SafeFile.ReadVerifiedLines(file);
                Check("ReadVerifiedLines splits lines",
                    lines != null && lines.Length == 2 && lines[0] == "hello" && lines[1] == "world");
                Check("ReadVerifiedText returns null for a missing file",
                    SafeFile.ReadVerifiedText(Path.Combine(root, "missing.txt")) == null);
                Check("ReadVerifiedLines returns null for a missing file",
                    SafeFile.ReadVerifiedLines(Path.Combine(root, "missing.txt")) == null);

                string bin = Path.Combine(root, "data.bin");
                byte[] bytes = new byte[] { 1, 2, 3, 250, 255 };
                Check("WriteVerifiedBytes creates a new file", SafeFile.WriteVerifiedBytes(bin, bytes));
                byte[] read = File.ReadAllBytes(bin);
                bool same = read.Length == bytes.Length;
                for (int i = 0; same && i < bytes.Length; i++) same = read[i] == bytes[i];
                Check("WriteVerifiedBytes round-trips bytes", same);

                string link = Path.Combine(root, "link.txt");
                if (CreateHardLinkW(link, file, IntPtr.Zero))
                {
                    Check("ReadVerifiedText refuses a hard link", SafeFile.ReadVerifiedText(link) == null);
                    Check("ReadVerifiedLines refuses a hard link", SafeFile.ReadVerifiedLines(link) == null);
                }
                else
                {
                    Console.WriteLine("[skip] hard links unavailable for SafeFile test");
                }

                string jdir = Path.Combine(root, "junction");
                File.WriteAllText(Path.Combine(target, "secret.txt"), "protected");
                if (CreateJunction(jdir, target))
                {
                    Check("ReadVerifiedText refuses a reparse-point path",
                        SafeFile.ReadVerifiedText(Path.Combine(jdir, "secret.txt")) == null);
                    Check("WriteVerifiedText refuses a reparse-point path",
                        !SafeFile.WriteVerifiedText(Path.Combine(jdir, "new.txt"), "x", false));
                    try { Directory.Delete(jdir, false); } catch (Exception) { }
                }
                else
                {
                    Console.WriteLine("[skip] junctions unavailable for SafeFile test");
                }
            }
            finally
            {
                try { if (Directory.Exists(root)) PathSafety.DeleteTreeSafe(root); } catch (Exception) { }
                try { if (Directory.Exists(target)) Directory.Delete(target, true); } catch (Exception) { }
            }
        }

        private static void LogWriterTests()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-logwriter-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                string line = LogWriter.FormatLine("token=supersecret");
                Check("FormatLine redacts secrets",
                    line.IndexOf("supersecret", StringComparison.Ordinal) < 0
                    && line.IndexOf("***", StringComparison.Ordinal) >= 0);
                Check("FormatLine prefixes a timestamp",
                    System.Text.RegularExpressions.Regex.IsMatch(line,
                        @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2} "));
                Check("FormatLine tolerates null", LogWriter.FormatLine(null) != null);

                string path = Path.Combine(root, "server.log");
                LogWriter.Append(path, "first line");
                Check("Append writes a timestamped line",
                    File.Exists(path)
                    && File.ReadAllText(path).IndexOf("first line", StringComparison.Ordinal) >= 0);

                // A file already over the limit is moved aside on the next append.
                string big = Path.Combine(root, "big.log");
                File.WriteAllBytes(big, new byte[LogWriter.MaxBytes + 1]);
                LogWriter.AppendRaw(big, "after-rotation");
                Check("AppendRaw rotates a file over the size limit", File.Exists(big + ".1"));
                Check("AppendRaw writes the new line after rotation",
                    File.ReadAllText(big).IndexOf("after-rotation", StringComparison.Ordinal) >= 0);

                File.WriteAllText(big, new string('r', (int)LogWriter.MaxBytes + 1));
                File.WriteAllText(big + ".1", "stale backup");
                Check("handle-bound rotation replaces an existing backup",
                    LogHost.Rotate(big) && !File.Exists(big)
                    && new FileInfo(big + ".1").Length == LogWriter.MaxBytes + 1);
                Check("handle-bound rotation does not retain the stale backup",
                    File.ReadAllText(big + ".1") != "stale backup");

                string target = Path.Combine(root, "target.log");
                File.WriteAllText(target, "original");
                string link = Path.Combine(root, "link.log");
                if (CreateHardLinkW(link, target, IntPtr.Zero))
                {
                    LogWriter.AppendRaw(link, "should-not-appear");
                    Check("AppendRaw refuses a hard link",
                        File.ReadAllText(target).IndexOf("should-not-appear", StringComparison.Ordinal) < 0);
                    File.WriteAllText(target, new string('h', (int)LogWriter.MaxBytes + 1));
                    LogWriter.AppendRaw(link, "must-not-rotate");
                    Check("rotation refuses a hard-linked source",
                        !File.Exists(link + ".1") && File.Exists(link));
                    Check("a refused hard-link rotation leaves the target unchanged",
                        File.ReadAllText(target).Length == LogWriter.MaxBytes + 1
                        && File.ReadAllText(target).IndexOf("must-not-rotate",
                            StringComparison.Ordinal) < 0);
                }
                else
                {
                    Console.WriteLine("[skip] hard links unavailable for LogWriter test");
                }

                string junctionTarget = Path.Combine(root, "rotation-target");
                string junction = Path.Combine(root, "rotation-link");
                Directory.CreateDirectory(junctionTarget);
                string protectedLog = Path.Combine(junctionTarget, "reparse.log");
                File.WriteAllText(protectedLog, new string('j', (int)LogWriter.MaxBytes + 1));
                if (CreateJunction(junction, junctionTarget))
                {
                    string alias = Path.Combine(junction, "reparse.log");
                    Check("direct rotation rejects a reparse-point source path",
                        !LogHost.Rotate(alias));
                    LogWriter.AppendRaw(alias, "must-not-cross-junction");
                    Check("reparse-point rotation leaves the source in place",
                        File.Exists(protectedLog) && !File.Exists(protectedLog + ".1"));
                    Check("reparse-point rotation does not append to the target",
                        File.ReadAllText(protectedLog).Length == LogWriter.MaxBytes + 1
                        && File.ReadAllText(protectedLog).IndexOf("must-not-cross-junction",
                            StringComparison.Ordinal) < 0);
                    Directory.Delete(junction, false);
                }
                else
                {
                    Console.WriteLine("[skip] junctions unavailable for LogWriter rotation test");
                }
            }
            finally
            {
                try { if (Directory.Exists(root)) PathSafety.DeleteTreeSafe(root); } catch (Exception) { }
            }
        }

        private static void StateMachineTests()
        {
            // A report window can finish its own probe after the tray already re-probed;
            // only a strictly newer result may replace the applied one.
            ProbeResult newer = new ProbeResult();
            newer.DetectedAt = new DateTime(2026, 1, 1, 12, 0, 10, DateTimeKind.Utc);
            ProbeResult older = new ProbeResult();
            older.DetectedAt = new DateTime(2026, 1, 1, 12, 0, 5, DateTimeKind.Utc);
            Check("an older probe result is rejected", TrayApp.IsStaleProbe(older, newer));
            Check("a newer probe result is applied", !TrayApp.IsStaleProbe(newer, older));
            Check("an identical probe result is not rejected", !TrayApp.IsStaleProbe(newer, newer));
            Check("an un-stamped result is never rejected",
                !TrayApp.IsStaleProbe(new ProbeResult(), newer));
            Check("a probe with no current result is applied",
                !TrayApp.IsStaleProbe(newer, null));

            // PhaseTrace is a bounded, ordered audit trail of phase transitions.
            PhaseTrace trace = new PhaseTrace(3);
            Check("empty trace has no entries", trace.Snapshot().Length == 0);
            trace.Record(Phase.Checking, Phase.Stopped);
            trace.Record(Phase.Stopped, Phase.Starting);
            trace.Record(Phase.Starting, Phase.Running);
            string[] snap = trace.Snapshot();
            Check("trace records transitions in order",
                snap.Length == 3 && snap[0] == "Checking -> Stopped" && snap[2] == "Starting -> Running");
            trace.Record(Phase.Running, Phase.Stopping);
            snap = trace.Snapshot();
            Check("trace is bounded to capacity", snap.Length == 3);
            Check("trace drops the oldest entry",
                snap[0] == "Stopped -> Starting" && snap[2] == "Running -> Stopping");
            PhaseTrace tiny = new PhaseTrace(0);
            tiny.Record(Phase.Checking, Phase.Stopped);
            tiny.Record(Phase.Stopped, Phase.Running);
            Check("capacity is clamped to at least one", tiny.Snapshot().Length == 1);

            // StateInvariants: a settled legitimate state is consistent.
            Check("valid state has no violations",
                StateInvariants.Check(0, 0, Phase.Running).Count == 0);
            Check("valid state at the retry cap is consistent",
                StateInvariants.Check(2, 3, Phase.Stopped).Count == 0);
            Check("negative modal depth is a violation",
                StateInvariants.Check(-1, 0, Phase.Running).Count > 0);
            Check("negative retry count is a violation",
                StateInvariants.Check(0, -1, Phase.Running).Count > 0);
            Check("retry count above the cap is a violation",
                StateInvariants.Check(0, 4, Phase.Running).Count > 0);
            Check("undefined phase is a violation",
                StateInvariants.Check(0, 0, (Phase)999).Count > 0);

            // PendingStartAfterUpdate consolidates five fields; Clear resets them all.
            PendingStartAfterUpdate req = new PendingStartAfterUpdate();
            Check("new pending start request is inactive",
                !req.Active && !req.Open && req.At == DateTime.MinValue
                && req.WarnAt == DateTime.MinValue && req.Deadline == DateTime.MinValue);
            req.Active = true;
            req.Open = true;
            req.At = DateTime.Now;
            req.WarnAt = DateTime.Now;
            req.Deadline = DateTime.Now;
            req.Clear();
            Check("Clear resets the whole request",
                !req.Active && !req.Open && req.At == DateTime.MinValue
                && req.WarnAt == DateTime.MinValue && req.Deadline == DateTime.MinValue);
        }

        private static void DeleteTreeSafeTests()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-deltree-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);

                // A plain tree is removed completely.
                string plain = Path.Combine(root, "plain");
                Directory.CreateDirectory(Path.Combine(plain, "sub"));
                File.WriteAllText(Path.Combine(plain, "a.txt"), "a");
                File.WriteAllText(Path.Combine(plain, "sub", "b.txt"), "b");
                Check("delete a plain tree", PathSafety.DeleteTreeSafe(plain));
                Check("plain tree is gone", !Directory.Exists(plain));

                string target = Path.Combine(root, "target");
                Directory.CreateDirectory(target);
                File.WriteAllText(Path.Combine(target, "precious.txt"), "keep");

                // A child junction is removed as a link; its target survives and the
                // rest of the tree is still cleaned up (recursive Directory.Delete
                // would abort here and block cleanup forever).
                string parent = Path.Combine(root, "parent");
                Directory.CreateDirectory(Path.Combine(parent, "sub"));
                File.WriteAllText(Path.Combine(parent, "sub", "c.txt"), "c");
                string junction = Path.Combine(parent, "link");
                if (!CreateJunction(junction, target))
                {
                    Console.WriteLine("[skip] junctions are unavailable on this volume");
                    return;
                }
                Check("junction was created", Directory.Exists(junction));
                Check("delete a tree with a child junction", PathSafety.DeleteTreeSafe(parent));
                Check("tree with junction is gone", !Directory.Exists(parent));
                Check("junction target survived the cleanup",
                    File.Exists(Path.Combine(target, "precious.txt")));

                // A dangling junction (target missing) must not block the cleanup.
                string dangling = Path.Combine(root, "dangling");
                Directory.CreateDirectory(dangling);
                if (CreateJunction(Path.Combine(dangling, "dlink"),
                    Path.Combine(root, "missing-target")))
                {
                    Check("delete a tree with a dangling junction",
                        PathSafety.DeleteTreeSafe(dangling));
                    Check("dangling tree is gone", !Directory.Exists(dangling));
                }

                // A junction as the root: only the link entry is removed.
                string rootLink = Path.Combine(root, "rootlink");
                if (CreateJunction(rootLink, target))
                {
                    Check("delete a junction root", PathSafety.DeleteTreeSafe(rootLink));
                    Check("junction root is gone", !Directory.Exists(rootLink));
                    Check("junction root target survived",
                        File.Exists(Path.Combine(target, "precious.txt")));
                }

                // A missing directory is reported as failure (fail closed), not success.
                Check("missing directory fails closed",
                    !PathSafety.DeleteTreeSafe(Path.Combine(root, "does-not-exist")));
            }
            finally
            {
                try { PathSafety.DeleteTreeSafe(root); } catch (Exception) { }
            }
        }

        private static void AutostartTaskXmlTests()
        {
            const string sid = "S-1-5-21-2119269988-3384628244-2020626179-1001";
            const string exe = @"C:\Program Files\Pi Web Tray\pi-web-tray.exe";
            byte[] bytes = Autostart.BuildTaskXml(exe, sid);

            XmlDocument document = new XmlDocument();
            using (MemoryStream stream = new MemoryStream(bytes))
            {
                document.Load(stream);
            }

            Check("task XML has a logon trigger",
                document.GetElementsByTagName("LogonTrigger", "*").Count == 1);
            Check("task XML has no any-user trigger",
                document.GetElementsByTagName("LogonTrigger", "*").Count == 1
                && document.GetElementsByTagName("LogonTrigger", "*")[0]
                    .SelectNodes("descendant::*[local-name()='UserId']") != null
                && document.GetElementsByTagName("LogonTrigger", "*")[0]
                    .SelectNodes("descendant::*[local-name()='UserId']").Count == 1);
            CheckEqual("task XML uses the user SID in both UserId fields", 2,
                document.GetElementsByTagName("UserId", "*").Count);
            bool windows7 = WindowsVersion.Current.Major == 6
                && WindowsVersion.Current.Minor == 1;
            if (windows7)
            {
                Check("Windows 7 task XML does not pin a schema version",
                    !document.DocumentElement.HasAttribute("version"));
            }
            else
            {
                CheckEqual("Windows 8+ task XML uses the 1.2 task version", "1.2",
                    document.DocumentElement.GetAttribute("version"));
            }
            CheckEqual("task XML trigger user", sid,
                ((XmlElement)document.GetElementsByTagName("LogonTrigger", "*")[0])
                    .GetElementsByTagName("UserId", "*")[0].InnerText);
            CheckEqual("task XML principal user", sid,
                ((XmlElement)document.GetElementsByTagName("Principal", "*")[0])
                    .GetElementsByTagName("UserId", "*")[0].InnerText);
            CheckEqual("task XML allows starting on batteries", "false",
                document.GetElementsByTagName("DisallowStartIfOnBatteries", "*")[0].InnerText);
            CheckEqual("task XML keeps running on batteries", "false",
                document.GetElementsByTagName("StopIfGoingOnBatteries", "*")[0].InnerText);
            CheckEqual("task XML has no execution time limit", "PT0S",
                document.GetElementsByTagName("ExecutionTimeLimit", "*")[0].InnerText);
            CheckEqual("task XML runs highest available", "HighestAvailable",
                document.GetElementsByTagName("RunLevel", "*")[0].InnerText);
            CheckEqual("task XML command", exe,
                document.GetElementsByTagName("Command", "*")[0].InnerText);
            CheckEqual("task XML arguments", "--autostart",
                document.GetElementsByTagName("Arguments", "*")[0].InnerText);
            XmlDocument win7Document = new XmlDocument();
            using (MemoryStream stream = new MemoryStream(
                Autostart.BuildTaskXml(exe, sid, new Version(6, 1, 7601))))
            {
                win7Document.Load(stream);
            }
            Check("Windows 7 task XML omits the optional schema version",
                !win7Document.DocumentElement.HasAttribute("version"));
            XmlDocument win10Document = new XmlDocument();
            using (MemoryStream stream = new MemoryStream(
                Autostart.BuildTaskXml(exe, sid, new Version(10, 0, 19045))))
            {
                win10Document.Load(stream);
            }
            CheckEqual("Windows 8+ task XML uses the 1.2 task version", "1.2",
                win10Document.DocumentElement.GetAttribute("version"));

            Check("generated task XML is enabled", Autostart.IsTaskXmlEnabled(document));
            Check("generated task XML has safe admin settings",
                Autostart.TaskXmlSupportsAdminAutostart(document));

            // Build with the real test executable and current user so path and
            // ownership identity can be evaluated.
            string actualSid;
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                actualSid = identity.User == null ? "" : identity.User.Value;
            }
            Check("the test process has a user SID", actualSid.Length > 0);
            byte[] actualBytes = Autostart.BuildTaskXml(
                System.Windows.Forms.Application.ExecutablePath, actualSid);
            XmlDocument currentTask = new XmlDocument();
            using (MemoryStream stream = new MemoryStream(actualBytes))
            {
                currentTask.Load(stream);
            }
            Autostart.TaskXmlEvaluation currentEvaluation =
                Autostart.EvaluateTaskXml("current-task", currentTask);
            Check("an explicit current-user task is accepted",
                currentEvaluation != null && currentEvaluation.MatchesExecutable);

            XmlDocument noUserTask = (XmlDocument)currentTask.CloneNode(true);
            List<XmlNode> userNodes = new List<XmlNode>();
            foreach (XmlNode node in noUserTask.GetElementsByTagName("UserId", "*"))
                userNodes.Add(node);
            foreach (XmlNode node in userNodes)
                if (node.ParentNode != null) node.ParentNode.RemoveChild(node);
            Autostart.TaskXmlEvaluation noUserEvaluation =
                Autostart.EvaluateTaskXml("current-task", noUserTask);
            Check("a no-user current task is not treated as the current user's task",
                noUserEvaluation != null && !noUserEvaluation.MatchesExecutable);
            Check("a no-user current task is still recognized as targeting us",
                noUserEvaluation != null && noUserEvaluation.TargetsExecutable);
            Autostart.TaskXmlEvaluation legacyUserEvaluation =
                Autostart.EvaluateTaskXml(Autostart.LegacyTaskName, noUserTask);
            Check("a no-user legacy task remains recognizable",
                legacyUserEvaluation != null && legacyUserEvaluation.MatchesExecutable);

            XmlDocument missingTriggerUser = (XmlDocument)currentTask.CloneNode(true);
            XmlNode triggerUser = missingTriggerUser.SelectSingleNode(
                "//*[local-name()='LogonTrigger']/*[local-name()='UserId']");
            if (triggerUser != null && triggerUser.ParentNode != null)
                triggerUser.ParentNode.RemoveChild(triggerUser);
            Check("a task without a trigger user is not explicit",
                !Autostart.HasExplicitTaskUsers(missingTriggerUser));
            Check("a task without a trigger user is not admin-safe",
                !Autostart.TaskXmlSupportsAdminAutostart(missingTriggerUser));
            Autostart.TaskXmlEvaluation missingTriggerEvaluation =
                Autostart.EvaluateTaskXml("current-task", missingTriggerUser);
            Check("a task without a trigger user is not treated as ours",
                missingTriggerEvaluation != null && !missingTriggerEvaluation.MatchesExecutable);

            XmlDocument extraAction = new XmlDocument();
            using (MemoryStream stream = new MemoryStream(actualBytes))
            {
                extraAction.Load(stream);
            }
            XmlElement actions = (XmlElement)extraAction.GetElementsByTagName(
                "Actions", "*")[0];
            XmlElement extraExec = extraAction.CreateElement(
                "Exec", extraAction.DocumentElement.NamespaceURI);
            XmlElement extraCommand = extraAction.CreateElement(
                "Command", extraAction.DocumentElement.NamespaceURI);
            extraCommand.InnerText = "cmd.exe";
            extraExec.AppendChild(extraCommand);
            actions.AppendChild(extraExec);
            Check("a task with an extra action is not a single-action task",
                !Autostart.HasSingleExecAction(extraAction));
            Check("a task with an extra action is not admin-safe",
                !Autostart.TaskXmlSupportsAdminAutostart(extraAction));
            Autostart.TaskXmlEvaluation extraEvaluation =
                Autostart.EvaluateTaskXml("current-task", extraAction);
            Check("a task with an extra action is not treated as our task",
                extraEvaluation != null && !extraEvaluation.MatchesExecutable);

            XmlDocument leastPrivilege = new XmlDocument();
            using (MemoryStream stream = new MemoryStream(bytes))
            {
                leastPrivilege.Load(stream);
            }
            ((XmlElement)leastPrivilege.GetElementsByTagName("RunLevel", "*")[0]).InnerText =
                "LeastPrivilege";
            Check("admin autostart rejects least-privilege tasks",
                !Autostart.TaskXmlSupportsAdminAutostart(leastPrivilege));
            XmlDocument passwordLogon = new XmlDocument();
            using (MemoryStream stream = new MemoryStream(bytes))
            {
                passwordLogon.Load(stream);
            }
            ((XmlElement)passwordLogon.GetElementsByTagName("LogonType", "*")[0]).InnerText =
                "Password";
            Check("admin autostart rejects password logon tasks",
                !Autostart.TaskXmlSupportsAdminAutostart(passwordLogon));
            XmlDocument batteryLimited = new XmlDocument();
            using (MemoryStream stream = new MemoryStream(bytes))
            {
                batteryLimited.Load(stream);
            }
            ((XmlElement)batteryLimited.GetElementsByTagName(
                "DisallowStartIfOnBatteries", "*")[0]).InnerText = "true";
            Check("admin autostart rejects battery-blocked tasks",
                !Autostart.TaskXmlSupportsAdminAutostart(batteryLimited));
            XmlDocument timeLimited = new XmlDocument();
            using (MemoryStream stream = new MemoryStream(bytes))
            {
                timeLimited.Load(stream);
            }
            ((XmlElement)timeLimited.GetElementsByTagName(
                "ExecutionTimeLimit", "*")[0]).InnerText = "PT72H";
            Check("admin autostart rejects execution-time-limited tasks",
                !Autostart.TaskXmlSupportsAdminAutostart(timeLimited));
            Check("empty task arguments still start the service",
                Autostart.TaskArgumentsStartService(""));
            Check("autostart arguments start the service",
                Autostart.TaskArgumentsStartService("--autostart"));
            Check("start-no-open arguments start the service",
                Autostart.TaskArgumentsStartService("--start-no-open"));
            Check("tray-only arguments do not satisfy start-at-login",
                !Autostart.TaskArgumentsStartService("--tray-only"));
            Check("mixed unsafe arguments are rejected",
                !Autostart.TaskArgumentsStartService("--autostart --tray-only"));
            Check("a no-user legacy task blocks a duplicate admin entry",
                Autostart.LegacyTaskBlocksAdminCreation(true, false, true));
            Check("an owned legacy task can be replaced",
                !Autostart.LegacyTaskBlocksAdminCreation(true, true, true));
            Check("a foreign legacy task does not block admin autostart",
                !Autostart.LegacyTaskBlocksAdminCreation(true, false, false));
            Check("a tray-only Run value does not start the service",
                !Autostart.RunValueStartsService("\"C:\\Apps\\pi-web-tray.exe\" --tray-only"));
            Check("a normal quoted Run value starts the service",
                Autostart.RunValueStartsService("\"C:\\Apps\\pi-web-tray.exe\""));
            Check("an autostart Run value starts the service",
                Autostart.RunValueStartsService("\"C:\\Apps\\pi-web-tray.exe\" --autostart"));

            // A task disabled in Task Scheduler has Settings/Enabled=false while the
            // logon trigger can still be true. The parser must not pick the trigger's
            // Enabled element (which is first in document order).
            const string disabledXml =
                "<Task xmlns='http://schemas.microsoft.com/windows/2004/02/mit/task'>"
                + "<Triggers><LogonTrigger><Enabled>true</Enabled></LogonTrigger></Triggers>"
                + "<Settings><Enabled>false</Enabled></Settings></Task>";
            XmlDocument disabled = new XmlDocument();
            disabled.LoadXml(disabledXml);
            Check("disabled task settings override an enabled trigger",
                !Autostart.IsTaskXmlEnabled(disabled));

            XmlDocument noTrigger = new XmlDocument();
            noTrigger.LoadXml("<Task><Settings><Enabled>true</Enabled></Settings></Task>");
            Check("a task without a logon trigger is not treated as an enabled login task",
                !Autostart.IsTaskXmlEnabled(noTrigger));
        }

        private static void TrayClickTests()
        {
            DateTime start = new DateTime(2026, 1, 1, 12, 0, 0);
            Check("first tray click is handled",
                TrayApp.ShouldHandleTrayClick(DateTime.MinValue, start, 500));
            Check("rapid second tray click is ignored",
                !TrayApp.ShouldHandleTrayClick(start, start.AddMilliseconds(250), 500));
            Check("tray click after the debounce is handled",
                TrayApp.ShouldHandleTrayClick(start, start.AddMilliseconds(500), 500));
            Check("a slower system double-click interval is honored",
                !TrayApp.ShouldHandleTrayClick(start, start.AddMilliseconds(750), 900));
            Check("a click after a slower interval is handled",
                TrayApp.ShouldHandleTrayClick(start, start.AddMilliseconds(900), 900));
        }

        private static void UpdateRestartPolicyTests()
        {
            Check("update restarts after an unexpected stop",
                TrayApp.ShouldRestartServiceAfterUpdate(true, false, true));
            Check("update restarts a service that was running",
                TrayApp.ShouldRestartServiceAfterUpdate(true, false, false));
            Check("update does not restart a service that was stopped",
                !TrayApp.ShouldRestartServiceAfterUpdate(false, false, false));
            Check("update restores a running service with AutoRestart off",
                TrayApp.ShouldRestartServiceAfterUpdate(true, false, false));
            Check("an explicit stop wins over AutoRestart",
                !TrayApp.ShouldRestartServiceAfterUpdate(true, true, true));
            Check("a crash still restarts with AutoRestart off only when explicitly marked",
                TrayApp.ShouldRestartServiceAfterUpdate(false, false, true));

            Check("helper waits when a silent service is ours",
                TrayApp.ShouldWaitForServicePortBeforeUpdate(true, false, true));
            Check("helper does not wait when a silent service has no listener",
                !TrayApp.ShouldWaitForServicePortBeforeUpdate(true, false, false));
            Check("helper does not wait for a foreign listener with restart policy",
                !TrayApp.ShouldWaitForServicePortBeforeUpdate(true, true, false));
            Check("helper waits while our service is still listening",
                TrayApp.ShouldWaitForServicePortBeforeUpdate(false, true, true));
            Check("helper does not wait for a foreign listener after a user stop",
                !TrayApp.ShouldWaitForServicePortBeforeUpdate(false, true, false));
            Check("helper does not wait for a foreign listener when no service ran",
                !TrayApp.ShouldWaitForServicePortBeforeUpdate(false, false, false));
            Check("helper waits when the port owner probe was incomplete",
                TrayApp.ShouldWaitForServicePortBeforeUpdate(false, false, false, true));
            Check("helper waits when an incomplete owner is combined with a silent service",
                TrayApp.ShouldWaitForServicePortBeforeUpdate(true, false, false, true));

            Check("a completed update check waits for an open modal window",
                TrayApp.ShouldDeferUpdateWhileModal(UpdateStage.Checking, true));
            Check("an update download does not wait for an open modal window",
                !TrayApp.ShouldDeferUpdateWhileModal(UpdateStage.Downloading, true));
            Check("applying an update does not wait for an open modal window",
                !TrayApp.ShouldDeferUpdateWhileModal(UpdateStage.Applying, true));
            Check("no update result is deferred without a modal window",
                !TrayApp.ShouldDeferUpdateWhileModal(UpdateStage.Checking, false));
            CheckEqual("a finished download closes modal windows before continuing",
                TrayApp.UpdatePollAction.CloseModalsAndWait,
                TrayApp.DecideUpdatePollAction(UpdateStage.Downloading, true));
            CheckEqual("a finished apply closes modal windows before continuing",
                TrayApp.UpdatePollAction.CloseModalsAndWait,
                TrayApp.DecideUpdatePollAction(UpdateStage.Applying, true));
            CheckEqual("a finished update consumes the result without a modal window",
                TrayApp.UpdatePollAction.Consume,
                TrayApp.DecideUpdatePollAction(UpdateStage.Downloading, false));
            CheckEqual("a finished check waits for an open modal window",
                TrayApp.UpdatePollAction.Wait,
                TrayApp.DecideUpdatePollAction(UpdateStage.Checking, true));
        }

        private static void FirewallRuleTests()
        {
            string add = Firewall.BuildAddRuleArguments(30141);
            Check("firewall add rule uses the service port", add.Contains("localport=30141"));
            Check("firewall add rule allows inbound TCP", add.Contains("dir=in")
                && add.Contains("action=allow") && add.Contains("protocol=TCP"));
            Check("firewall add rule covers all network profiles",
                add.Contains("profile=domain,private,public"));
            string set = Firewall.BuildSetRuleArguments(30141);
            Check("firewall set rule keeps one rule and updates its port",
                set.Contains("set rule name=") && set.Contains("localport=30141"));
            Check("firewall set rule restores the expected policy",
                set.Contains("dir=in") && set.Contains("action=allow")
                && set.Contains("protocol=TCP") && set.Contains("enable=yes")
                && set.Contains("profile=domain,private,public"));
            string delete = Firewall.BuildDeleteRuleArguments();
            Check("firewall delete rule targets the same name",
                delete.Contains("delete rule name=")
                && delete.Contains(Shell.Quote(Firewall.RuleName())));
            Check("firewall add rule targets the same name",
                Firewall.BuildAddRuleArguments(30141).Contains("add rule name=")
                && Firewall.BuildAddRuleArguments(30141).Contains(Shell.Quote(Firewall.RuleName())));

            CheckEqual("firewall distinguishes a missing rule from a query failure",
                FirewallRuleState.Missing, Firewall.ClassifyRuleQueryError(
                    new COMException("missing", unchecked((int)0x80070002))));
            // The COM interop layer maps ERROR_FILE_NOT_FOUND to FileNotFoundException
            // rather than COMException; classification must not depend on the type.
            CheckEqual("firewall classifies the mapped file-not-found error",
                FirewallRuleState.Missing, Firewall.ClassifyRuleQueryError(
                    new System.IO.FileNotFoundException("missing")));
            CheckEqual("firewall treats access denied as unknown",
                FirewallRuleState.Unknown, Firewall.ClassifyRuleQueryError(
                    new COMException("denied", unchecked((int)0x80070005))));
            CheckEqual("firewall unwraps reflected COM errors",
                FirewallRuleState.Missing, Firewall.ClassifyRuleQueryError(
                    new System.Reflection.TargetInvocationException(
                        new COMException("missing", unchecked((int)0x80070002)))));
            CheckEqual("firewall does not infer absence from a non-COM error",
                FirewallRuleState.Unknown,
                Firewall.ClassifyRuleQueryError(new InvalidOperationException("failed")));
            CheckEqual("firewall does not infer absence from no error evidence",
                FirewallRuleState.Unknown, Firewall.ClassifyRuleQueryError(null));
        }

        private static void NpmWorkingDirectoryTests()
        {
            Config config = new Config();
            config.DataDir = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-npm-data-" + Guid.NewGuid().ToString("N"));

            string directory = EnvironmentProbe.NpmWorkingDirectory();
            Check("npm working directory is available",
                !string.IsNullOrEmpty(directory) && Directory.Exists(directory));
            Check("npm uses the user home instead of a data subfolder",
                string.Equals(Path.GetFullPath(directory), Path.GetFullPath(Shell.Home()),
                    StringComparison.OrdinalIgnoreCase));
            Check("npm does not recreate the old data npm folder",
                !string.Equals(Path.GetFullPath(directory),
                    Path.GetFullPath(Path.Combine(config.DataDir, "npm")),
                    StringComparison.OrdinalIgnoreCase));
        }

        private static void AutoRestartStopIntentTests()
        {
            Check("a failed stop keeps the intent through PortConflict",
                !TrayApp.ShouldClearUserStopMarker(Phase.PortConflict));
            Check("a failed stop keeps the intent through Failed",
                !TrayApp.ShouldClearUserStopMarker(Phase.Failed));
            Check("a stopped service clears an old stop marker",
                TrayApp.ShouldClearUserStopMarker(Phase.Stopped));
            Check("install waits while the stop worker is running",
                !TrayApp.CanStartInstallAfterStopWorker(Phase.Stopped, true, false));
            Check("install waits for the install-stop continuation",
                !TrayApp.CanStartInstallAfterStopWorker(Phase.Stopped, false, true));
            Check("install waits while the phase is still stopping",
                !TrayApp.CanStartInstallAfterStopWorker(Phase.Stopping, false, false));
            Check("install can start after the stop worker is stable",
                TrayApp.CanStartInstallAfterStopWorker(Phase.Stopped, false, false));
            TrayApp app = (TrayApp)System.Runtime.Serialization.FormatterServices
                .GetUninitializedObject(typeof(TrayApp));
            BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            FieldInfo updateLock = typeof(TrayApp).GetField("_updateLock", flags);
            FieldInfo configField = typeof(TrayApp).GetField("_config", flags);
            FieldInfo probeField = typeof(TrayApp).GetField("_probe", flags);
            FieldInfo stoppedField = typeof(TrayApp).GetField("_serviceStoppedByUser", flags);
            FieldInfo restartField = typeof(TrayApp).GetField("_autoRestartAt", flags);
            MethodInfo schedule = typeof(TrayApp).GetMethod("ScheduleAutoRestart", flags);
            Check("auto-restart test fields are available",
                updateLock != null && configField != null && probeField != null
                && stoppedField != null && restartField != null && schedule != null);
            if (updateLock == null || configField == null || probeField == null
                || stoppedField == null || restartField == null || schedule == null) return;

            updateLock.SetValue(app, new object());
            configField.SetValue(app, new Config { AutoRestart = true });
            ProbeResult ready = new ProbeResult();
            ready.NodeFound = true;
            ready.NodeRunnable = true;
            ready.NpmFound = true;
            ready.NodeVersion = ProbeResult.NodeMinimum;
            ready.PiWebFound = true;
            ready.PiWebScript = typeof(Program).Assembly.Location;
            ready.PiCliFound = true;
            probeField.SetValue(app, ready);
            stoppedField.SetValue(app, true);
            restartField.SetValue(app, DateTime.MinValue);

            schedule.Invoke(app, null);
            Check("a user stop suppresses auto restart",
                (DateTime)restartField.GetValue(app) == DateTime.MinValue);

            string originalHome = Environment.GetEnvironmentVariable("PI_WEB_TRAY_HOME");
            string home = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-auto-restart-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(home);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_HOME", home);
                TrayState.RequestServiceStop(home);
                stoppedField.SetValue(app, false);
                restartField.SetValue(app, DateTime.MinValue);
                schedule.Invoke(app, null);
                Check("a persisted user-stop marker suppresses auto restart",
                    (DateTime)restartField.GetValue(app) == DateTime.MinValue);
            }
            finally
            {
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_HOME", originalHome);
                TrayState.ClearServiceStopRequest(home);
                try { if (Directory.Exists(home)) Directory.Delete(home, true); } catch (Exception) { }
            }
        }

        private static void ConfiguredValuesTests()
        {
            string originalHome = Environment.GetEnvironmentVariable("PI_WEB_TRAY_HOME");
            string originalInstance = Environment.GetEnvironmentVariable("PI_WEB_TRAY_INSTANCE");
            string originalPort = Environment.GetEnvironmentVariable("PI_WEB_TRAY_PORT");
            string originalLang = Environment.GetEnvironmentVariable("PI_WEB_TRAY_LANG");
            string originalPortable = Environment.GetEnvironmentVariable("PI_WEB_TRAY_PORTABLE");
            string originalNode = Environment.GetEnvironmentVariable("NODE_TEST");
            string originalRegistry = Environment.GetEnvironmentVariable("REG_TEST");
            string originalProxy = Environment.GetEnvironmentVariable("PROXY_TEST");
            string originalTag = Environment.GetEnvironmentVariable("TAG_TEST");
            string temp = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-config-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(temp);
                CheckEqual("relative config paths resolve against the installation directory",
                    Path.Combine(temp, "node.exe"), Config.ResolvePath(temp, "node.exe"));
                string iniPath = Path.Combine(temp, "pi-web-tray.ini");
                Environment.SetEnvironmentVariable("NODE_TEST", System.Windows.Forms.Application.ExecutablePath);
                Environment.SetEnvironmentVariable("REG_TEST", "https://registry.example.test");
                Environment.SetEnvironmentVariable("PROXY_TEST", "http://127.0.0.1:1");
                Environment.SetEnvironmentVariable("TAG_TEST", "latest");
                File.WriteAllText(iniPath,
                    "Port=30211\nWorkingDir=%USERPROFILE%\nLanguage=en\nInstallPi=0\n"
                    + "NodePath=%NODE_TEST%\nNpmRegistry=%REG_TEST%\n"
                    + "Proxy=%PROXY_TEST%\nNetworkAccess=1\nInstallTag=%TAG_TEST%\n",
                    new UTF8Encoding(false));

                Environment.SetEnvironmentVariable("PI_WEB_TRAY_HOME", temp);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", null);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_PORT", "30222");
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_LANG", "en");
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_PORTABLE", null);

                Config config = Config.Load(true);
                CheckEqual("ini port is preserved separately", 30211, config.ConfiguredPort);
                CheckEqual("environment port is effective", 30222, config.Port);
                Check("port override is recorded", config.PortFromEnvironment);
                CheckEqual("node path keeps its raw ini value",
                    "%NODE_TEST%", config.ConfiguredNodePath);
                CheckEqual("node path is expanded for use",
                    System.Windows.Forms.Application.ExecutablePath, config.NodePath);
                CheckEqual("registry keeps its raw ini value",
                    "%REG_TEST%", config.ConfiguredNpmRegistry);
                CheckEqual("registry is expanded for use",
                    "https://registry.example.test", config.NpmRegistry);
                CheckEqual("proxy keeps its raw ini value",
                    "%PROXY_TEST%", config.ConfiguredProxy);
                CheckEqual("proxy is expanded for use",
                    "http://127.0.0.1:1", config.Proxy);
                Check("network access can be enabled from the ini", config.NetworkAccess);
                CheckEqual("tag keeps its raw ini value",
                    "%TAG_TEST%", config.ConfiguredInstallTag);
                CheckEqual("tag is expanded for use", "latest", config.InstallTag);
                Check("install Pi can be disabled from the ini", !config.InstallPi);

                using (SettingsForm form = new SettingsForm(config))
                {
                    System.Reflection.FieldInfo field = typeof(SettingsForm).GetField("_port",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    System.Windows.Forms.NumericUpDown port = field == null ? null : field.GetValue(form)
                        as System.Windows.Forms.NumericUpDown;
                    CheckEqual("settings shows the persisted port", 30211, port == null ? -1 : (int)port.Value);

                    System.Reflection.MethodInfo save = typeof(SettingsForm).GetMethod("SaveSettings",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    CheckEqual("settings save succeeds", true,
                        save == null ? null : save.Invoke(form, new object[] { false }));
                }

                string saved = File.ReadAllText(iniPath);
                Check("settings preserves the configured port", saved.Contains("Port=30211"));
                Check("settings preserves the disabled install Pi option",
                    saved.Contains("InstallPi=0"));
                Check("settings preserves the node path template",
                    saved.Contains("NodePath=%NODE_TEST%"));
                Check("settings preserves the registry template",
                    saved.Contains("NpmRegistry=%REG_TEST%"));
                Check("settings preserves the proxy template",
                    saved.Contains("Proxy=%PROXY_TEST%"));
                Check("settings preserves network access",
                    saved.Contains("NetworkAccess=1"));
                Check("settings preserves the tag template",
                    saved.Contains("InstallTag=%TAG_TEST%"));
                CheckEqual("environment port is still effective after save", 30222, config.Port);

                Environment.SetEnvironmentVariable("PI_WEB_TRAY_PORTABLE", "1");
                Config portableHome = Config.Load(true);
                Check("HOME takes precedence over portable mode",
                    Path.GetFullPath(portableHome.IniPath).StartsWith(
                        Path.GetFullPath(temp) + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase));
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_PORTABLE", null);

                Environment.SetEnvironmentVariable("PI_WEB_TRAY_PORT", null);
                Config withoutOverride = Config.Load(true);
                CheckEqual("configured port is effective without an override",
                    withoutOverride.ConfiguredPort, withoutOverride.Port);
                Check("no port override is recorded without the variable",
                    !withoutOverride.PortFromEnvironment);

                // A temporary UI-language override must not become the value that
                // Settings persists when the ini has no Language key.
                File.WriteAllText(iniPath, "Port=30211" + Environment.NewLine);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_LANG", "zh");
                Config languageOverride = Config.Load(false);
                CheckEqual("environment language is not persisted as configured",
                    L.Auto, languageOverride.ConfiguredLanguage);
            }
            finally
            {
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_HOME", originalHome);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", originalInstance);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_PORT", originalPort);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_LANG", originalLang);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_PORTABLE", originalPortable);
                Environment.SetEnvironmentVariable("NODE_TEST", originalNode);
                Environment.SetEnvironmentVariable("REG_TEST", originalRegistry);
                Environment.SetEnvironmentVariable("PROXY_TEST", originalProxy);
                Environment.SetEnvironmentVariable("TAG_TEST", originalTag);
                try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch (Exception) { }
            }
        }

        private static void StaleBackupTests()
        {
            string target = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-backups-" + Guid.NewGuid().ToString("N"));
            string oldBackup = Path.Combine(target, ".pi-web-tray-backup-old");
            string newBackup = Path.Combine(target, ".pi-web-tray-backup-new");
            string protectedBackup = Path.Combine(target, ".pi-web-tray-backup-protected");
            string staleCopyBackup = Path.Combine(target, ".pi-web-tray-backup-stale-copy");
            string completeBackup = Path.Combine(target, ".pi-web-tray-backup-complete");
            string staleStage = Path.Combine(target, ".pi-web-tray-stage-old");
            string currentBackup = Path.Combine(target, ".pi-web-tray-backup-current");
            string olderBackup = Path.Combine(target, ".pi-web-tray-backup-older");
            try
            {
                Directory.CreateDirectory(oldBackup);
                Directory.CreateDirectory(newBackup);
                Directory.CreateDirectory(protectedBackup);
                Directory.CreateDirectory(staleCopyBackup);
                Directory.CreateDirectory(completeBackup);
                Directory.CreateDirectory(staleStage);
                Directory.CreateDirectory(currentBackup);
                Directory.CreateDirectory(olderBackup);
                File.WriteAllText(currentBackup + ".complete", "");
                File.WriteAllText(olderBackup + ".complete", "");
                // A failed rollback is protected by .keep; an interrupted backup has
                // only .incomplete and must be preserved; a finished backup has both
                // markers and can be retried after a failed directory delete.
                File.WriteAllText(protectedBackup + ".keep", "");
                File.WriteAllText(staleCopyBackup + ".incomplete", "");
                File.WriteAllText(completeBackup + ".incomplete", "");
                File.WriteAllText(completeBackup + ".complete", "");
                Directory.SetLastWriteTimeUtc(oldBackup, DateTime.UtcNow.AddHours(-2));
                Directory.SetLastWriteTimeUtc(newBackup, DateTime.UtcNow);
                Directory.SetLastWriteTimeUtc(protectedBackup, DateTime.UtcNow.AddHours(-2));
                Directory.SetLastWriteTimeUtc(staleCopyBackup, DateTime.UtcNow.AddHours(-2));
                Directory.SetLastWriteTimeUtc(completeBackup, DateTime.UtcNow.AddHours(-2));
                Directory.SetLastWriteTimeUtc(staleStage, DateTime.UtcNow.AddHours(-2));

                Updater.DeleteStaleBackups(target, TimeSpan.FromMinutes(30));
                Check("stale update backup is removed", !Directory.Exists(oldBackup));
                Check("recent update backup is kept", Directory.Exists(newBackup));
                Check("rollback-protected backup is never removed automatically",
                    Directory.Exists(protectedBackup));
                Check("interrupted backup without a complete marker is preserved",
                    Directory.Exists(staleCopyBackup));
                Check("finished backup is retried after a failed delete",
                    !Directory.Exists(completeBackup));

                Updater.DeleteOldBackupsExcept(target, currentBackup, null);
                Check("current update backup is retained by the helper cleanup",
                    Directory.Exists(currentBackup));
                Check("older complete backup is removed by the helper cleanup",
                    !Directory.Exists(olderBackup));
                Check("hard-link/rollback protection still applies to helper cleanup",
                    Directory.Exists(protectedBackup)
                    && Directory.Exists(staleCopyBackup));

                Updater.DeleteStaleStagingSnapshots(target, TimeSpan.FromMinutes(30));
                Check("stale staging snapshot is removed", !Directory.Exists(staleStage));
            }
            finally
            {
                try { if (Directory.Exists(target)) Directory.Delete(target, true); } catch (Exception) { }
            }
        }

        private static void UpdateBackupSiblingHandoffTests()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-sibling-" + Guid.NewGuid().ToString("N"));
            string target = Path.Combine(root, "target");
            string dataPath = Path.Combine(root, "not-a-directory");
            string logPath = Path.Combine(root, "update.log");
            string backup = Path.Combine(target, ".pi-web-tray-backup-sibling");
            try
            {
                Directory.CreateDirectory(backup);
                File.WriteAllText(Path.Combine(backup, "pi-web-tray.exe"), "old");
                File.WriteAllText(backup + ".incomplete", "");
                File.WriteAllText(backup + ".complete", "");
                // A file at the configured data root makes the normal data-store
                // move fail. The handoff must fall back to the target's sibling
                // cleanup directory, which is always on the same volume.
                File.WriteAllText(dataPath, "not a directory");

                if (ElevatedHandoffParentWritable(target))
                {
                    Check("elevated sibling handoff refuses a user-writable parent",
                        !Updater.MoveBackupForUserCleanup(backup, dataPath, logPath));
                    Check("refused sibling handoff keeps the target backup",
                        Directory.Exists(backup));
                    return;
                }

                Check("sibling backup handoff succeeds",
                    Updater.MoveBackupForUserCleanup(backup, dataPath, logPath));
                Check("sibling handoff removes the target backup",
                    !Directory.Exists(backup));
                string siblingRoot = Updater.TargetCleanupRoot(target);
                string[] moved = Directory.GetDirectories(
                    siblingRoot, ".pi-web-tray-backup-*");
                Check("sibling handoff moves the backup outside the target",
                    moved.Length == 1
                    && File.Exists(Path.Combine(moved[0], "pi-web-tray.exe")));
                Directory.SetLastWriteTimeUtc(moved[0], DateTime.UtcNow.AddHours(-2));
                Updater.DeleteStaleBackups(siblingRoot, TimeSpan.FromMinutes(30));
                Check("sibling backup is removable by cleanup",
                    !Directory.Exists(moved[0]));
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        private static void PendingOwnerActionTests()
        {
            // A pending owner-check continuation keeps the visible phase stable.
            // The busy gate must still include it, otherwise an install, update or
            // autostart operation can race the continuation.
            TrayApp app = (TrayApp)System.Runtime.Serialization.FormatterServices
                .GetUninitializedObject(typeof(TrayApp));
            FieldInfo install = typeof(TrayApp).GetField("_installAfterOwnerCheck",
                BindingFlags.Instance | BindingFlags.NonPublic);
            FieldInfo start = typeof(TrayApp).GetField("_startAfterOwnerCheck",
                BindingFlags.Instance | BindingFlags.NonPublic);
            FieldInfo stop = typeof(TrayApp).GetField("_stopAfterOwnerCheck",
                BindingFlags.Instance | BindingFlags.NonPublic);
            MethodInfo busy = typeof(TrayApp).GetMethod("IsServiceActionInProgress",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Check("busy-gate fields are available", install != null && start != null
                && stop != null && busy != null);
            if (install == null || start == null || stop == null || busy == null) return;

            Check("an empty pending-action set is idle",
                !(bool)busy.Invoke(app, null));
            install.SetValue(app, true);
            Check("pending install owner check is busy",
                (bool)busy.Invoke(app, null));
            install.SetValue(app, false);
            start.SetValue(app, true);
            Check("pending start owner check is busy",
                (bool)busy.Invoke(app, null));
            start.SetValue(app, false);
            stop.SetValue(app, true);
            Check("pending stop owner check is busy",
                (bool)busy.Invoke(app, null));
            stop.SetValue(app, false);
            Check("clearing pending actions restores idle",
                !(bool)busy.Invoke(app, null));
        }

        private static void UpdateBackupHandoffTests()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-handoff-" + Guid.NewGuid().ToString("N"));
            string target = Path.Combine(root, "target");
            string dataDir = Path.Combine(root, "data");
            string logPath = Path.Combine(root, "update.log");
            string backup = Path.Combine(target, ".pi-web-tray-backup-handoff");
            Process running = null;
            try
            {
                Directory.CreateDirectory(backup);
                // The helper's backup contains the executable that is still running.
                // Use a real image to cover moving a directory with an open executable.
                File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    Path.Combine(backup, "pi-web-tray.exe"), true);
                File.WriteAllText(backup + ".incomplete", "");
                File.WriteAllText(backup + ".complete", "");
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = Path.Combine(backup, "pi-web-tray.exe");
                psi.Arguments = "/c ping -n 20 127.0.0.1 >nul";
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                running = Process.Start(psi);
                Thread.Sleep(300);

                if (ElevatedHandoffParentWritable(target))
                {
                    // The target's parent is user-writable in this fixture. An
                    // elevated helper must refuse to hand the backup to a store a
                    // standard-user process could replace with a junction.
                    Check("elevated handoff refuses a user-writable cleanup parent",
                        !Updater.MoveBackupForUserCleanup(backup, dataDir, logPath));
                    Check("refused handoff keeps the backup in the target",
                        Directory.Exists(backup));
                    return;
                }

                Check("protected backup handoff succeeds",
                    Updater.MoveBackupForUserCleanup(backup, dataDir, logPath));
                Check("handoff removes the backup from the protected target",
                    !Directory.Exists(backup));
                string moved = FindMovedBackup(target, dataDir);
                Check("handoff moves a running helper backup",
                    moved != null
                    && File.Exists(Path.Combine(moved, "pi-web-tray.exe")));
                Check("handoff moves the completion markers",
                    moved != null
                    && File.Exists(moved + ".incomplete")
                    && File.Exists(moved + ".complete"));

                if (!running.HasExited) running.Kill();
                running.WaitForExit(5000);
                if (moved != null)
                {
                    string handoff = Path.GetDirectoryName(moved);
                    Directory.SetLastWriteTimeUtc(moved, DateTime.UtcNow.AddHours(-2));
                    Updater.DeleteStaleBackups(handoff, TimeSpan.FromMinutes(30));
                    Check("moved backup is removable by the standard-user cleanup path",
                        !Directory.Exists(moved));
                }
            }
            finally
            {
                if (running != null)
                {
                    try { if (!running.HasExited) running.Kill(); } catch (Exception) { }
                    try { running.WaitForExit(5000); } catch (Exception) { }
                    try { running.Dispose(); } catch (Exception) { }
                }
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        // The elevated helper must refuse a cleanup store whose parent lets a
        // standard user create entries. The test fixture is usually user-writable;
        // on a protected temp directory the successful path should run instead.
        private static bool ElevatedHandoffParentWritable(string target)
        {
            if (!Elevation.IsElevated()) return false;
            string parent = Path.GetDirectoryName(target);
            return !string.IsNullOrEmpty(parent)
                && Autostart.IsUserWritableInstall(
                    Path.Combine(parent, "pi-web-tray.exe"));
        }

        // A backup is handed to the protected sibling store by an elevated helper,
        // and to the user data store only when the helper has no elevated token.
        private static string FindMovedBackup(string target, string dataDir)
        {
            string[] roots = new string[]
            {
                Path.Combine(dataDir, "update", "backups", Updater.TargetCleanupKey(target)),
                Updater.TargetCleanupRoot(target)
            };
            foreach (string root in roots)
            {
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                string[] moved = Directory.GetDirectories(root, ".pi-web-tray-backup-*");
                if (moved.Length == 1) return moved[0];
            }
            return null;
        }

        private static void LocalizationTests()
        {
            List<string> problems = L.Problems();
            Check("localisation rows complete (" + string.Join("; ", problems.ToArray()) + ")", problems.Count == 0);
            Check("localisation has rows", L.Count > 100);

            L.Use("en");
            string english = L.T("status.running", 1234);
            Check("english formatting", english.Contains("1234") && english.StartsWith("Running", StringComparison.Ordinal));

            L.Use("zh-CN");
            string chinese = L.T("status.running", 1234);
            Check("simplified chinese formatting", chinese.Contains("1234") && chinese != english);

            L.Use("zh-TW");
            string traditional = L.T("status.running", 1234);
            Check("traditional chinese formatting", traditional.Contains("1234")
                && traditional != english && traditional != chinese);
            Check("traditional resolves to zh-Hant", L.Current == "zh-Hant");

            L.Use("auto");
            Check("auto resolves to a known language", L.Current == "en" || L.Current == "zh" || L.Current == "zh-Hant");

            CheckEqual("unknown key is visible", "!no.such.key!", L.T("no.such.key"));
            // Too few arguments must fall back to the raw format instead of throwing
            string rawFormat = L.T("status.installingWith");
            CheckEqual("short format args fall back", rawFormat, L.T("status.installingWith", "only-one"));
            // A null argument array must return the format instead of throwing
            CheckEqual("null format args fall back", rawFormat, L.T("status.installingWith", (object[])null));
            // Extra arguments are harmless
            Check("extra format args are fine", L.T("status.starting", 1, 2).Contains("1"));
        }

        private static void IconEncodingTests()
        {
            int[] sizes = new int[] { 16, 32, 48 };
            byte[] ico = Icons.BuildIco(Icons.RunningColor, sizes);

            Check("ico header reserved", ico[0] == 0 && ico[1] == 0);
            Check("ico type is icon", ico[2] == 1 && ico[3] == 0);
            CheckEqual("ico frame count", (byte)sizes.Length, ico[4]);

            // Offsets in the directory must point at the PNG payloads inside the file
            bool offsetsOk = true;
            for (int i = 0; i < sizes.Length; i++)
            {
                int entry = 6 + i * 16;
                int length = BitConverter.ToInt32(ico, entry + 8);
                int offset = BitConverter.ToInt32(ico, entry + 12);
                if (offset + length > ico.Length) offsetsOk = false;
                if (ico[offset] != 0x89 || ico[offset + 1] != 0x50) offsetsOk = false;
            }
            Check("ico frames point at PNG data", offsetsOk);

            IconCacheTests();
        }

        private static void IconCacheTests()
        {
            // Same colour must return the same instance (icons are cached, never disposed by callers)
            IntPtr first = Icons.Create(Icons.RunningColor).Handle;
            IntPtr second = Icons.Create(Icons.RunningColor).Handle;
            Check("icon cache returns one instance", first == second);

            IntPtr other = Icons.Create(Icons.ErrorColor).Handle;
            Check("different colours differ", other != first);
        }

        private static void InstallArgumentsTests()
        {
            Config config = new Config();
            config.InstallTag = "latest";
            config.NpmRegistry = "";
            // These cases exercise the opt-in path (InstallPi=1); the default is off.
            config.InstallPi = true;

            List<string> web = new List<string>(new string[] { "@agegr/pi-web@latest" });
            List<string> cli = new List<string>(new string[] { "@earendil-works/pi-coding-agent@latest" });
            string path = "C:\\Program Files\\nodejs\\npm-cli.js";

            string webArgs = Installer.BuildArguments(config, path, web, "12.2.1", false, Installer.PiWebScriptPackages);
            Check("npm args quote the cli path", webArgs.StartsWith("\"C:\\Program Files\\nodejs\\npm-cli.js\"", StringComparison.Ordinal));
            Check("npm args install globally", webArgs.Contains(" install -g "));
            Check("npm args keep package", webArgs.Contains("@agegr/pi-web@latest"));
            Check("npm args quiet audit/fund", webArgs.Contains("--no-fund --no-audit"));
            Check("npm args without registry", !webArgs.Contains("--registry"));

            config.NpmRegistry = "https://registry.npmmirror.com";
            string withRegistry = Installer.BuildArguments(config, "npm-cli.js", web, "12.2.1", false, Installer.PiWebScriptPackages);
            Check("npm args never include registry credentials", !withRegistry.Contains("--registry"));
            Dictionary<string, string> registryEnv = new Dictionary<string, string>();
            Installer.ApplyRegistryEnvironment(config, registryEnv);
            CheckEqual("registry uses the npm environment", "https://registry.npmmirror.com",
                registryEnv["npm_config_registry"]);

            Check("pi-web explicitly enables scripts", webArgs.Contains(" --ignore-scripts=false"));
            Check("pi-web never disables scripts", !webArgs.Contains(" --ignore-scripts "));
            Check("npm 12 allows pi-web scripts", webArgs.Contains("--allow-scripts \"@agegr/pi-web,node-pty\""));
            string web11 = Installer.BuildArguments(config, path, web, "11.6.0", false, Installer.PiWebScriptPackages);
            Check("npm 11 still enables scripts", web11.Contains(" --ignore-scripts=false"));
            Check("npm 11 has no allow-scripts flag", !web11.Contains("--allow-scripts"));

            string cliArgs = Installer.BuildArguments(config, path, cli, "12.2.1", true, "");
            Check("pi installs with --ignore-scripts", cliArgs.Contains(" --ignore-scripts"));
            Check("pi never allows scripts", !cliArgs.Contains("--allow-scripts"));

            string forceArgs = Installer.BuildArguments(config, path, web, "12.2.1", false,
                Installer.PiWebScriptPackages, true);
            Check("forced installs use npm --force", forceArgs.Contains(" --force"));
            Check("normal installs do not force", !webArgs.Contains(" --force"));

            CheckEqual("npm major 12", 12, Installer.NpmMajor("12.2.1"));
            CheckEqual("npm major 11", 11, Installer.NpmMajor("11.6.0"));
            CheckEqual("npm major unknown", 0, Installer.NpmMajor(""));
            CheckEqual("allowlist keeps user packages",
                "@google/genai,protobufjs,@agegr/pi-web,node-pty",
                Installer.MergeAllowScripts("@google/genai, protobufjs", Installer.PiWebScriptPackages));
            CheckEqual("allowlist deduplicates",
                "@agegr/pi-web,node-pty",
                Installer.MergeAllowScripts("@agegr/pi-web", Installer.PiWebScriptPackages));
            CheckEqual("allowlist drops unsafe entries",
                "@agegr/pi-web,node-pty",
                Installer.MergeAllowScripts("evil --registry x,\"bad\",@agegr/pi-web,node-pty", Installer.PiWebScriptPackages));

            ProbeResult missing = new ProbeResult();
            List<InstallStep> steps = Installer.StepsToInstall(missing, config, false);
            CheckEqual("missing deps need two npm runs", 2, steps.Count);
            Check("pi-web runs first", steps[0].Packages.Contains("@agegr/pi-web@latest"));
            Check("pi-web step allows scripts", steps[0].AllowScripts && !steps[0].IgnoreScripts);
            Check("pi runs second", steps[1].Packages.Contains("@earendil-works/pi-coding-agent@latest"));
            Check("pi step ignores scripts", steps[1].IgnoreScripts && !steps[1].AllowScripts);
            Check("pi-web step is not the pi step", !Installer.IsPiCliStep(steps[0], config));
            Check("pi step is recognised", Installer.IsPiCliStep(steps[1], config));

            Config webOnlyConfig = new Config();
            webOnlyConfig.InstallPi = false;
            List<InstallStep> webOnly = Installer.StepsToInstall(new ProbeResult(), webOnlyConfig, false);
            CheckEqual("InstallPi=0 skips the pi step", 1, webOnly.Count);
            Check("InstallPi=0 still installs pi-web",
                webOnly[0].Packages.Contains("@agegr/pi-web@latest"));
            CheckEqual("InstallPi=0 force only installs pi-web", 1,
                Installer.PackagesToInstall(new ProbeResult(), webOnlyConfig, true).Count);

            // The new default must behave exactly like an explicit InstallPi=0.
            Config defaultConfig = new Config();
            List<InstallStep> defaultSteps = Installer.StepsToInstall(new ProbeResult(), defaultConfig, false);
            CheckEqual("the default configuration installs pi-web only", 1, defaultSteps.Count);
            Check("the default configuration skips the pi step",
                defaultSteps[0].Packages.Contains("@agegr/pi-web@latest"));
            CheckEqual("the default force install does not add Pi", 1,
                Installer.PackagesToInstall(new ProbeResult(), defaultConfig, true).Count);
            ProbeResult optionalCli = new ProbeResult();
            optionalCli.NodeFound = true;
            optionalCli.NodeRunnable = true;
            optionalCli.NpmFound = true;
            optionalCli.NodeVersion = ProbeResult.NodeMinimum;
            optionalCli.PiWebFound = true;
            optionalCli.PiCliRequired = false;
            Check("missing Pi is optional when installation is disabled",
                !optionalCli.NeedsPiCli && optionalCli.Ready);
            Check("missing Pi still needs installation when enabled",
                new ProbeResult().NeedsPiCli);

            ProbeResult versionMismatch = new ProbeResult();
            versionMismatch.NodeFound = true;
            versionMismatch.NodeRunnable = true;
            versionMismatch.NpmFound = true;
            versionMismatch.NodeVersion = ProbeResult.NodeMinimum;
            versionMismatch.PiWebFound = true;
            versionMismatch.PiWebVersion = "1.2.4";
            versionMismatch.PiCliRequired = false;
            Check("a matching probe starts ready", versionMismatch.Ready);
            versionMismatch.PiWebVersionMismatch = true;
            versionMismatch.PiWebVersionIssue = "configured exact version differs";
            Check("an exact-version mismatch is not ready", !versionMismatch.Ready);
            Check("the version mismatch is visible in the probe summary",
                versionMismatch.Summary().Contains("configured exact version differs"));
            Config exactProbeConfig = new Config();
            exactProbeConfig.InstallTag = "1.2.3";
            ProbeResult detectedMismatch = new ProbeResult();
            detectedMismatch.PiWebFound = true;
            detectedMismatch.PiWebVersion = "1.2.4";
            EnvironmentProbe.ApplyInstallTag(detectedMismatch, exactProbeConfig);
            Check("detected exact-version mismatch marks the probe",
                detectedMismatch.PiWebVersionMismatch);
            Check("detected exact-version mismatch is not ready",
                !detectedMismatch.Ready);
            exactProbeConfig.InstallTag = "latest";
            ProbeResult detectedMatch = new ProbeResult();
            detectedMatch.PiWebFound = true;
            detectedMatch.PiWebVersion = "1.2.4";
            EnvironmentProbe.ApplyInstallTag(detectedMatch, exactProbeConfig);
            Check("a dist-tag probe does not get a version mismatch",
                !detectedMatch.PiWebVersionMismatch);

            Check("exact version tag is recognised", Installer.IsExactVersionTag("1.2.3"));
            Check("leading v is an exact version tag", Installer.IsExactVersionTag("v1.2.3"));
            Check("a two-component version is a range, not exact",
                !Installer.IsExactVersionTag("1.2"));
            Check("a four-component value is not an npm exact version",
                !Installer.IsExactVersionTag("1.2.3.4"));
            Check("latest is not an exact version tag", !Installer.IsExactVersionTag("latest"));
            Check("range is not an exact version tag", !Installer.IsExactVersionTag("^1.2.3"));
            Check("exact version matches installed package",
                Installer.VersionMatchesTag("1.2.3", "1.2.3"));
            Check("leading v matches installed package",
                Installer.VersionMatchesTag("v1.2.3", "1.2.3"));
            Check("different exact version is rejected",
                !Installer.VersionMatchesTag("1.2.2", "1.2.3"));
            Check("pre-release is rejected for an exact stable tag",
                !Installer.VersionMatchesTag("1.2.3-beta", "1.2.3"));
            Check("dist tag cannot be version-verified",
                Installer.VersionMatchesTag("0.9.0", "latest"));
            Check("a two-component range falls back to presence verification",
                Installer.VersionMatchesTag("1.2.7", "1.2"));
            Check("missing installed version is a mismatch for an exact tag",
                !Installer.VersionMatchesTag("", "1.2.3"));
            Check("missing installed version is fine for a dist tag",
                Installer.VersionMatchesTag("", "latest"));
            Check("a prerelease is an exact version tag",
                Installer.IsExactVersionTag("1.2.3-beta.2"));
            Check("a prerelease with build metadata is exact",
                Installer.IsExactVersionTag("v1.2.3-beta+build.5"));
            Check("an empty prerelease is not exact",
                !Installer.IsExactVersionTag("1.2.3-"));
            Check("an empty build is not exact",
                !Installer.IsExactVersionTag("1.2.3+"));
            Check("an empty prerelease identifier is not exact",
                !Installer.IsExactVersionTag("1.2.3-beta..1"));
            Check("matching prereleases match exactly",
                Installer.VersionMatchesTag("1.2.3-beta.2", "1.2.3-beta.2"));
            Check("a different prerelease is rejected",
                !Installer.VersionMatchesTag("1.2.3-beta.2", "1.2.3-beta.10"));
            Check("a prerelease does not satisfy the stable pin",
                !Installer.VersionMatchesTag("1.2.3-beta.2", "1.2.3"));
            Check("a stable package does not satisfy a prerelease pin",
                !Installer.VersionMatchesTag("1.2.3", "1.2.3-beta.2"));
            Check("build metadata does not change semver equality",
                Installer.VersionMatchesTag("1.2.3-beta+build.1", "v1.2.3-beta+build.2"));
            Check("invalid installed text never satisfies an exact tag",
                !Installer.VersionMatchesTag("garbage", "0.0.0"));

            ProbeResult prereleaseProbe = new ProbeResult();
            prereleaseProbe.PiWebFound = true;
            prereleaseProbe.PiWebVersion = "1.2.3-beta.2";
            Config prereleaseConfig = new Config();
            prereleaseConfig.InstallTag = "1.2.3-beta.2";
            Check("a matching prerelease needs no repair",
                !Installer.NeedsPiWebVersionInstall(prereleaseProbe, prereleaseConfig));
            prereleaseProbe.PiWebVersion = "1.2.3-beta.10";
            Check("a different prerelease triggers repair",
                Installer.NeedsPiWebVersionInstall(prereleaseProbe, prereleaseConfig));
            CheckEqual("a prerelease pin keeps the independent Pi on latest", "latest",
                Installer.PiCliTag(prereleaseConfig));

            Config exactConfig = new Config();
            exactConfig.InstallTag = "1.2.3";
            exactConfig.InstallPi = true;
            CheckEqual("exact pi-web tag keeps cli on latest", "latest",
                Installer.PiCliTag(exactConfig));
            List<InstallStep> exactSteps = Installer.StepsToInstall(new ProbeResult(), exactConfig, false);
            Check("exact tag is used for pi-web",
                exactSteps[0].Packages.Contains("@agegr/pi-web@1.2.3"));
            Check("exact tag is not used for pi",
                exactSteps[1].Packages.Contains("@earendil-works/pi-coding-agent@latest"));
            Check("exact tag pi step is recognised",
                Installer.IsPiCliStep(exactSteps[1], exactConfig));

            ProbeResult exactOld = new ProbeResult();
            exactOld.PiWebFound = true;
            exactOld.PiWebScript = "C:\\pi-web\\pi-web.js";
            exactOld.PiWebVersion = "1.2.2";
            exactOld.PiCliFound = true;
            List<InstallStep> repairExact = Installer.StepsToInstall(exactOld, exactConfig, false);
            Check("a different exact version triggers a reinstall",
                repairExact.Count > 0
                && repairExact[0].Packages.Contains("@agegr/pi-web@1.2.3"));
            Check("an exact-version reinstall also refreshes Pi",
                repairExact.Count > 1
                && repairExact[1].Packages.Contains("@earendil-works/pi-coding-agent@latest"));

            exactOld.PiWebVersion = "1.2.3";
            Check("a matching exact version needs no install",
                Installer.StepsToInstall(exactOld, exactConfig, false).Count == 0);

            Config nextConfig = new Config();
            nextConfig.InstallTag = "next";
            ProbeResult nextOld = new ProbeResult();
            nextOld.PiWebFound = true;
            nextOld.PiWebScript = "C:\\pi-web\\pi-web.js";
            nextOld.PiWebVersion = "0.9.0";
            nextOld.PiCliFound = true;
            Check("a dist tag still uses presence-based installation",
                Installer.StepsToInstall(nextOld, nextConfig, false).Count == 0);
            CheckEqual("dist tag is shared with the pi", "next",
                Installer.PiCliTag(nextConfig));

            Config numberedTag = new Config();
            numberedTag.InstallTag = "next-2";
            CheckEqual("numbered dist tags are shared with the pi", "next-2",
                Installer.PiCliTag(numberedTag));

            CheckEqual("npm warning is not the npm version", "12.2.1",
                EnvironmentProbe.LastMeaningfulLine("npm warn deprecated x\n12.2.1\n"));
            CheckEqual("npm errors alone do not provide a version", "",
                EnvironmentProbe.LastMeaningfulLine("npm error network failure\n"));

            ProbeResult webMissingCliPresent = new ProbeResult();
            webMissingCliPresent.PiCliFound = true;
            webMissingCliPresent.PiCliVersion = "1.0.0";
            List<InstallStep> firstRun = Installer.StepsToInstall(webMissingCliPresent, config, false);
            CheckEqual("first-run install updates an existing pi", 2, firstRun.Count);
            Check("first-run install includes the pi",
                firstRun[1].Packages.Contains("@earendil-works/pi-coding-agent@latest"));

            ProbeResult installed = new ProbeResult();
            installed.PiWebFound = true;
            installed.PiCliFound = true;
            CheckEqual("no packages when everything is installed", 0, Installer.PackagesToInstall(installed, config, false).Count);
            CheckEqual("force installs pi-web and pi", 2, Installer.PackagesToInstall(installed, config, true).Count);
            CheckEqual("force always installs both packages", 2, Installer.PackagesToInstall(installed, config, true).Count);
        }

        private static void SafeTagTests()
        {
            CheckEqual("tag latest", "latest", Installer.SafeTag("latest"));
            CheckEqual("tag pinned", "0.13.0", Installer.SafeTag("0.13.0"));
            CheckEqual("tag trims", "1.2.3", Installer.SafeTag("  1.2.3  "));
            CheckEqual("tag empty", "latest", Installer.SafeTag(""));
            CheckEqual("tag null", "latest", Installer.SafeTag(null));
            CheckEqual("tag rejects spaces", null, Installer.SafeTag("latest --registry evil"));
            CheckEqual("tag rejects quotes", null, Installer.SafeTag("x\"y"));
            CheckEqual("tag rejects semicolons", null, Installer.SafeTag("latest;calc"));
            CheckEqual("tag rejects too long", null, Installer.SafeTag(new string('a', 65)));
            CheckEqual("tag allows caret", "1.2.3^", Installer.SafeTag("1.2.3^"));
        }

        private static void UpdateTests()
        {
            Check("newer patch", Updater.IsNewer("v0.1.1", "0.1.0"));
            Check("same version", !Updater.IsNewer("v0.1.0", "0.1.0"));
            Check("older version", !Updater.IsNewer("0.0.9", "0.1.0"));
            Check("dev always updates", Updater.IsNewer("v0.1.0", "dev"));
            CheckEqual("normalize tag", "1.2.3", Updater.NormalizeVersion("v1.2.3"));
            CheckEqual("normalize empty", "", Updater.NormalizeVersion(""));
            Check("windows archive", Updater.IsWindowsArchive("pi-web-tray-0.2.0-win.zip"));
            Check("checksum is not an archive", !Updater.IsWindowsArchive("pi-web-tray-0.2.0-win.zip.sha256"));
            Check("other archive rejected", !Updater.IsWindowsArchive("source.tar.gz"));
            Check("trusted github url", Updater.IsTrustedUrl(
                "https://github.com/Arondight/pi-web-tray/releases/download/v0.2.0/x.zip"));
            Check("trusted objects url", Updater.IsTrustedUrl("https://objects.githubusercontent.com/x"));
            Check("plain http rejected", !Updater.IsTrustedUrl("http://github.com/x"));
            Check("other host rejected", !Updater.IsTrustedUrl("https://example.com/x"));

            string hash = new string('a', 64);
            CheckEqual("checksum parsed", hash, Updater.ParseChecksum(hash + "  pi-web-tray-0.2.0-win.zip\r\n"));
            CheckEqual("checksum selects the requested file", hash,
                Updater.ParseChecksum(hash + "  pi-web-tray-0.2.0-win.zip\r\n",
                    "pi-web-tray-0.2.0-win.zip"));
            CheckEqual("checksum rejects another file", "",
                Updater.ParseChecksum(hash + "  other.zip\r\n",
                    "pi-web-tray-0.2.0-win.zip"));
            CheckEqual("checksum requires a filename when one is requested", "",
                Updater.ParseChecksum(hash + "\r\n", "pi-web-tray-0.2.0-win.zip"));
            CheckEqual("checksum star format", hash, Updater.ParseChecksum(hash + " *file.zip"));
            CheckEqual("checksum rejects short", "", Updater.ParseChecksum("abc  file.zip"));
            CheckEqual("checksum rejects junk", "",
                Updater.ParseChecksum(new string('z', 64) + "  file.zip"));

            string staging;
            string target;
            string logPath;
            string language;
            string dataDir;
            string stagingHash;
            int parentPid;
            int parsedPort;
            ApplyStartMode mode;
            bool originalElevated;
            string parsedZip;
            string parsedChecksum;
            string parsedGate;
            string stagingHashArg = new string('a', 64);
            bool parsed = Updater.TryParseApplyArgs(
                new string[]
                {
                    "--apply-update", "C:\\data\\update\\stage", "C:\\target", "1234",
                    "tray-only", "0", "C:\\data\\update.log", "zh", "C:\\data", stagingHashArg
                },
                out staging, out target, out parentPid, out mode,
                out originalElevated, out logPath, out language, out dataDir, out stagingHash);
            Check("helper args parse", parsed);
            CheckEqual("helper staging", "C:\\data\\update\\stage", staging);
            CheckEqual("helper target", "C:\\target", target);
            CheckEqual("helper parent pid", 1234, parentPid);
            CheckEqual("helper mode", ApplyStartMode.TrayOnly, mode);
            CheckEqual("helper elevated", false, originalElevated);
            CheckEqual("helper log", "C:\\data\\update.log", logPath);
            CheckEqual("helper language", "zh", language);
            CheckEqual("helper data dir", "C:\\data", dataDir);
            CheckEqual("helper staging hash", stagingHashArg, stagingHash);

            bool legacyParsed = Updater.TryParseApplyArgs(
                new string[]
                {
                    "--apply-update", "C:\\data\\update\\stage", "C:\\target", "1234",
                    "tray-only", "0", "C:\\data\\update.log", "zh", "C:\\data"
                },
                out staging, out target, out parentPid, out mode,
                out originalElevated, out logPath, out language, out dataDir, out stagingHash);
            Check("legacy helper without hash is rejected", !legacyParsed);

            bool silentParsed = Updater.TryParseApplyArgs(
                new string[]
                {
                    "--apply-update", "C:/data/update/stage", "C:/target", "1234",
                    "service-silent", "0", "C:/data/update.log", "en", "C:/data", stagingHashArg
                },
                out staging, out target, out parentPid, out mode,
                out originalElevated, out logPath, out language, out dataDir, out stagingHash);
            Check("service-silent mode parsed", silentParsed && mode == ApplyStartMode.ServiceSilent);

            bool portParsed = Updater.TryParseApplyArgs(
                new string[]
                {
                    "--apply-update", "C:\\data\\update\\stage", "C:\\target", "1234",
                    "service-silent", "0", "C:\\data\\update.log", "en", "C:\\data",
                    stagingHashArg, "30141"
                },
                out staging, out target, out parentPid, out mode,
                out originalElevated, out logPath, out language, out dataDir, out stagingHash,
                out parsedPort);
            Check("helper args parse optional port", portParsed && parsedPort == 30141);

            bool noWaitParsed = Updater.TryParseApplyArgs(
                new string[]
                {
                    "--apply-update", "C:\\data\\update\\stage", "C:\\target", "1234",
                    "tray-only", "0", "C:\\data\\update.log", "en", "C:\\data",
                    stagingHashArg, "0"
                },
                out staging, out target, out parentPid, out mode,
                out originalElevated, out logPath, out language, out dataDir, out stagingHash,
                out parsedPort);
            Check("helper args accept zero wait port", noWaitParsed && parsedPort == 0);

            string previousInstance = Environment.GetEnvironmentVariable("PI_WEB_TRAY_INSTANCE");
            Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", "ReviewEnvTest");
            string encodedEnvironment;
            try
            {
                encodedEnvironment = Updater.EncodeRestartEnvironment();
            }
            finally
            {
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", previousInstance);
            }
            Dictionary<string, string> decodedEnvironment =
                Updater.DecodeRestartEnvironment(encodedEnvironment);
            string decodedInstance;
            decodedEnvironment.TryGetValue("PI_WEB_TRAY_INSTANCE", out decodedInstance);
            CheckEqual("restart environment round-trips", "ReviewEnvTest", decodedInstance);

            string builtEnvironmentArgs = Updater.BuildApplyArguments(
                "C:\\data\\update\\stage", "C:\\target", 1234,
                ApplyStartMode.TrayOnly, false, "C:\\data\\update.log", "en",
                "C:\\data", stagingHashArg, 0, "", "", "", encodedEnvironment);
            Check("helper args carry the restart environment",
                builtEnvironmentArgs.Contains("--restart-env"));
            string parsedEnvironment;
            bool environmentParsed = Updater.TryParseApplyArgsCore(
                new string[]
                {
                    "--apply-update", "C:\\data\\update\\stage", "C:\\target", "1234",
                    "tray-only", "0", "C:\\data\\update.log", "en", "C:\\data",
                    stagingHashArg, "0", "--restart-env", encodedEnvironment
                },
                out staging, out target, out parentPid, out mode,
                out originalElevated, out logPath, out language, out dataDir, out stagingHash,
                out parsedPort, out parsedZip, out parsedChecksum, out parsedGate,
                out parsedEnvironment);
            Check("helper parses the restart environment block",
                environmentParsed && parsedEnvironment == encodedEnvironment);

            string gateName = @"C:\data\update\gate-test";
            bool gateParsed = Updater.TryParseApplyArgs(
                new string[]
                {
                    "--apply-update", "C:\\data\\update\\stage", "C:\\target", "1234",
                    "tray-only", "0", "C:\\data\\update.log", "en", "C:\\data",
                    stagingHashArg, "0", gateName
                },
                out staging, out target, out parentPid, out mode,
                out originalElevated, out logPath, out language, out dataDir, out stagingHash,
                out parsedPort, out parsedZip, out parsedChecksum, out parsedGate);
            Check("helper args parse the update gate",
                gateParsed && parsedGate == gateName && parsedZip.Length == 0);
            Check("helper argument builder carries the update gate",
                Updater.BuildApplyArguments("C:\\data\\update\\stage", "C:\\target", 1234,
                    ApplyStartMode.TrayOnly, false, "C:\\data\\update.log", "en",
                    "C:\\data", stagingHashArg, 0, "C:\\data\\update\\x.zip",
                    stagingHashArg, gateName).Contains(gateName));

            Check("helper args reject missing values", !Updater.TryParseApplyArgs(
                new string[] { "--apply-update", "C:\\stage" },
                out staging, out target, out parentPid, out mode,
                out originalElevated, out logPath, out language, out dataDir, out stagingHash));

            Check("helper args reject a log path outside the install/data roots",
                !Updater.TryParseApplyArgs(
                    new string[]
                    {
                        "--apply-update", "C:\\data\\update\\stage", "C:\\target", "1234",
                        "tray-only", "0", "C:\\Windows\\evil.log", "en", "C:\\data", stagingHashArg
                    },
                    out staging, out target, out parentPid, out mode,
                    out originalElevated, out logPath, out language, out dataDir, out stagingHash));

            Check("helper args reject staging outside the install/data roots",
                !Updater.TryParseApplyArgs(
                    new string[]
                    {
                        "--apply-update", "C:\\Windows\\stage", "C:\\target", "1234",
                        "tray-only", "0", "C:\\data\\update.log", "en", "C:\\data", stagingHashArg
                    },
                    out staging, out target, out parentPid, out mode,
                    out originalElevated, out logPath, out language, out dataDir, out stagingHash));

            Check("helper args reject an arbitrary log file name",
                !Updater.TryParseApplyArgs(
                    new string[]
                    {
                        "--apply-update", "C:\\data\\update\\stage", "C:\\target", "1234",
                        "tray-only", "0", "C:\\data\\evil.cmd", "en", "C:\\data", stagingHashArg
                    },
                    out staging, out target, out parentPid, out mode,
                    out originalElevated, out logPath, out language, out dataDir, out stagingHash));

            Check("helper args reject staging outside the update folder",
                !Updater.TryParseApplyArgs(
                    new string[]
                    {
                        "--apply-update", "C:\\data\\staging", "C:\\target", "1234",
                        "tray-only", "0", "C:\\data\\update.log", "en", "C:\\data", stagingHashArg
                    },
                    out staging, out target, out parentPid, out mode,
                    out originalElevated, out logPath, out language, out dataDir, out stagingHash));

            Check("helper args reject a system data directory",
                !Updater.TryParseApplyArgs(
                    new string[]
                    {
                        "--apply-update", "C:\\Windows\\update\\stage", "C:\\target", "1234",
                        "tray-only", "0", "C:\\Windows\\update.log", "en", "C:\\Windows", stagingHashArg
                    },
                    out staging, out target, out parentPid, out mode,
                    out originalElevated, out logPath, out language, out dataDir, out stagingHash));

            string error;
            string json = @"{
  ""tag_name"": ""v0.2.0"",
  ""assets"": [
    { ""name"": ""pi-web-tray-0.2.0-win.zip"",
      ""browser_download_url"": ""https://github.com/Arondight/pi-web-tray/releases/download/v0.2.0/pi-web-tray-0.2.0-win.zip"",
      ""size"": 12345 },
    { ""name"": ""pi-web-tray-0.2.0-win.zip.sha256"",
      ""browser_download_url"": ""https://github.com/Arondight/pi-web-tray/releases/download/v0.2.0/pi-web-tray-0.2.0-win.zip.sha256"",
      ""size"": 100 }
  ]
}";
            ReleaseInfo parsedRelease = Updater.ParseRelease(json, out error);
            Check("release parsed", parsedRelease != null && error.Length == 0);
            if (parsedRelease != null)
            {
                CheckEqual("release tag", "v0.2.0", parsedRelease.Tag);
                CheckEqual("release version", "0.2.0", parsedRelease.Version);
                CheckEqual("release archive", "pi-web-tray-0.2.0-win.zip", parsedRelease.ZipName);
                CheckEqual("release checksum", "pi-web-tray-0.2.0-win.zip.sha256", parsedRelease.ChecksumName);
            }

            ReleaseInfo noAssets = Updater.ParseRelease("{\"tag_name\":\"v0.2.0\",\"assets\":[]}", out error);
            Check("release without assets is rejected", noAssets == null && error.Length > 0);

            string multipleAssetsJson = @"{
  ""tag_name"": ""v0.2.0"",
  ""assets"": [
    { ""name"": ""pi-web-tray-0.1.9-win.zip"",
      ""browser_download_url"": ""https://github.com/Arondight/pi-web-tray/releases/download/v0.2.0/pi-web-tray-0.1.9-win.zip"",
      ""size"": 1 },
    { ""name"": ""pi-web-tray-0.2.0-win.zip"",
      ""browser_download_url"": ""https://github.com/Arondight/pi-web-tray/releases/download/v0.2.0/pi-web-tray-0.2.0-win.zip"",
      ""size"": 2 },
    { ""name"": ""pi-web-tray-0.2.0-win.zip.sha256"",
      ""browser_download_url"": ""https://github.com/Arondight/pi-web-tray/releases/download/v0.2.0/pi-web-tray-0.2.0-win.zip.sha256"",
      ""size"": 3 }
  ]
}";
            ReleaseInfo exactAsset = Updater.ParseRelease(multipleAssetsJson, out error);
            Check("release selects the archive matching its tag",
                exactAsset != null && exactAsset.ZipName == "pi-web-tray-0.2.0-win.zip");

            string wrongAssetJson = multipleAssetsJson.Replace(
                "pi-web-tray-0.2.0-win.zip", "pi-web-tray-9.9.9-win.zip");
            Check("release rejects an archive with the wrong version",
                Updater.ParseRelease(wrongAssetJson, out error) == null);

            string updateLogPath = Path.Combine(Path.GetTempPath(), "pi-web-tray-log-" + Guid.NewGuid().ToString("N") + ".log");
            try
            {
                Updater.AppendLog(updateLogPath, "first line");
                Updater.AppendLog(updateLogPath, "second line");

                byte[] bytes = File.ReadAllBytes(updateLogPath);
                bool bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
                string logText = Encoding.UTF8.GetString(bytes);

                Check("update log has no BOM", !bom);
                Check("update log keeps first line", logText.Contains("first line"));
                Check("update log keeps second line", logText.Contains("second line"));
                Check("update log ends with a newline", logText.EndsWith(Environment.NewLine, StringComparison.Ordinal));

                string firstLine = logText.Split(new string[] { Environment.NewLine }, 2,
                    StringSplitOptions.None)[0];
                DateTime stamp;
                Check("update log starts with a timestamp",
                    firstLine.Length > 19
                    && DateTime.TryParseExact(firstLine.Substring(0, 19), "yyyy-MM-dd HH:mm:ss",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out stamp));
            }
            finally
            {
                try { File.Delete(updateLogPath); } catch (Exception) { }
            }
        }

        private static void InstallServiceStopTests()
        {
            Check("install stops a running service",
                TrayApp.ShouldStopServiceForInstall(Phase.Running, false, false, false));
            Check("install stops a pi-web listener in a stopped state",
                TrayApp.ShouldStopServiceForInstall(Phase.Stopped, true, true, false));
            Check("install stops a tray-owned listener",
                TrayApp.ShouldStopServiceForInstall(Phase.PortConflict, true, false, true));
            Check("install ignores a closed port",
                !TrayApp.ShouldStopServiceForInstall(Phase.Stopped, false, true, true));
            Check("install ignores an unrelated listener",
                !TrayApp.ShouldStopServiceForInstall(Phase.PortConflict, true, false, false));
            Check("install does not stop a foreign owner while the phase is Running",
                !TrayApp.ShouldStopServiceForInstall(Phase.Running, true, false, false));
            Check("install stops this installation while the phase is Running",
                TrayApp.ShouldStopServiceForInstall(Phase.Running, true, true, false));
        }

        private static void RestartArgumentsTests()
        {
            // Both a normal and an elevated replacement use --restart: it waits for
            // the old tray to release the mutex, so the elevated process cannot
            // observe the old service's port as a conflict.
            CheckEqual("restart while running keeps the service silent",
                "--restart --start-no-open", TrayApp.RestartArguments(true));
            CheckEqual("restart while stopped keeps the service stopped",
                "--restart --tray-only", TrayApp.RestartArguments(false));
            Check("a standard helper can start a standard replacement directly",
                Updater.CanStartDirectly(false, false));
            Check("an elevated original tray can start an elevated replacement directly",
                Updater.CanStartDirectly(true, true));
            Check("an elevated helper must not start a standard tray directly",
                !Updater.CanStartDirectly(false, true));
        }

        private static void StartSuppressionTests()
        {
            Check("autostart never opens a browser",
                Program.SuppressBrowserOnStart(true, false));
            Check("silent start never opens a browser",
                Program.SuppressBrowserOnStart(false, true));
            Check("autostart plus silent start stays silent",
                Program.SuppressBrowserOnStart(true, true));
            Check("a normal start may open a browser",
                !Program.SuppressBrowserOnStart(false, false));
        }

        private static void PortChangeTests()
        {
            Check("settings probes an owned listener while stopped",
                TrayApp.NeedsListenerOwnerProbeForPortChange(Phase.Stopped));
            Check("settings probes a missing-dependency listener",
                TrayApp.NeedsListenerOwnerProbeForPortChange(Phase.NeedsDeps));
            Check("settings does not probe a port-conflict phase",
                !TrayApp.NeedsListenerOwnerProbeForPortChange(Phase.PortConflict));
            Check("settings does not probe a running service",
                !TrayApp.NeedsListenerOwnerProbeForPortChange(Phase.Running));

            Check("port change allows a foreign listener while stopped",
                TrayApp.CanApplyPortChange(Phase.Stopped, true, false));
            Check("port change allows a foreign listener in a port conflict",
                TrayApp.CanApplyPortChange(Phase.PortConflict, true, false));
            Check("port change blocks a tracked service on the old port",
                !TrayApp.CanApplyPortChange(Phase.Stopped, true, true));
            Check("port change allows resolving a port conflict with a tracked wrapper",
                TrayApp.CanApplyPortChange(Phase.PortConflict, true, true));
            Check("port change allows a stopped service with a closed port",
                TrayApp.CanApplyPortChange(Phase.Stopped, false, true));
            Check("port change blocks a running service",
                !TrayApp.CanApplyPortChange(Phase.Running, false, false));
            Check("port change blocks an unverified listener",
                !TrayApp.CanApplyPortChange(Phase.RunningUnverified, false, false));
            Check("port change blocks a starting service",
                !TrayApp.CanApplyPortChange(Phase.Starting, false, false));
            Check("port change blocks an environment check",
                !TrayApp.CanApplyPortChange(Phase.Checking, false, false));
            Check("port change blocks an owned external listener while stopped",
                !TrayApp.CanApplyPortChange(Phase.Stopped, true, false, true));
            Check("port change still resolves a foreign conflict with an owned hint",
                TrayApp.CanApplyPortChange(Phase.PortConflict, true, false, true));
        }

        private static void UnexpectedStopTests()
        {
            PortOwnerInfo none = new PortOwnerInfo { Owner = PortOwner.None };
            PortOwnerInfo piweb = new PortOwnerInfo { Owner = PortOwner.PiWeb };
            PortOwnerInfo unreadable = new PortOwnerInfo
            {
                Owner = PortOwner.Unknown,
                ProbeIncomplete = true
            };
            PortOwnerInfo foreign = new PortOwnerInfo { Owner = PortOwner.Unknown };
            PortOwnerInfo failed = new PortOwnerInfo
            {
                Owner = PortOwner.Unknown,
                CheckFailed = true
            };
            PortOwnerInfo failedWithFreePort = new PortOwnerInfo
            {
                Owner = PortOwner.None,
                CheckFailed = true
            };
            Check("a free port after Running is an unexpected stop",
                TrayApp.IsUnexpectedServiceStop(Phase.Running, none));
            Check("a foreign pi-web listener is not an unexpected stop",
                !TrayApp.IsUnexpectedServiceStop(Phase.Running, piweb));
            Check("an unreadable listener is not an unexpected stop",
                !TrayApp.IsUnexpectedServiceStop(Phase.Running, unreadable));
            Check("a confirmed foreign listener is an unexpected stop",
                TrayApp.IsUnexpectedServiceStop(Phase.Running, foreign));
            Check("a failed owner check is not an unexpected stop",
                !TrayApp.IsUnexpectedServiceStop(Phase.Running, failed));
            Check("a failed owner check is not a stop even with a free port",
                !TrayApp.IsUnexpectedServiceStop(Phase.Running, failedWithFreePort));
            Check("a stopped state does not report another stop",
                !TrayApp.IsUnexpectedServiceStop(Phase.Stopped, none));
            Check("a missing owner check is not a stop",
                !TrayApp.IsUnexpectedServiceStop(Phase.Running, null));
        }

        private static void ServiceRestoreTests()
        {
            ProbeResult probe = new ProbeResult();
            probe.NodeFound = true;
            probe.NodeRunnable = true;
            probe.NpmFound = true;
            probe.NodeVersion = ProbeResult.NodeMinimum;
            probe.PiWebFound = true;
            probe.PiWebScript = @"C:\pi-web\pi-web.js";
            // Pi is intentionally missing: pi-web itself can still run.
            probe.PiCliFound = false;

            Check("restore can start pi-web without Pi",
                TrayApp.CanStartServiceFromProbe(probe, delegate (string path) { return true; }));
            Check("restore rejects a missing script",
                !TrayApp.CanStartServiceFromProbe(probe, delegate (string path) { return false; }));
            Check("restore rejects a missing probe",
                !TrayApp.CanStartServiceFromProbe(null, delegate (string path) { return true; }));

            probe.NodeFound = false;
            Check("restore rejects missing Node.js",
                !TrayApp.CanStartServiceFromProbe(probe, delegate (string path) { return true; }));
        }

        private static void UpdateCancellationTests()
        {
            UpdateCancellation cancellation = new UpdateCancellation();
            Check("update cancellation starts active", !cancellation.IsCancelled);
            cancellation.Release(null);
            cancellation.Cancel();
            Check("update cancellation sets flag", cancellation.IsCancelled);
            cancellation.Cancel();
            Check("update cancellation is idempotent", cancellation.IsCancelled);
        }

        private static void UpdateCopyTests()
        {
            string root = Path.Combine(Path.GetTempPath(), "pi-web-tray-update-" + Guid.NewGuid().ToString("N"));
            string target = Path.Combine(root, "target");
            string staging = Path.Combine(root, "staging");
            string logPath = Path.Combine(root, "update.log");

            try
            {
                Directory.CreateDirectory(target);
                Directory.CreateDirectory(Path.Combine(staging, "zh-Hans"));
                Directory.CreateDirectory(Path.Combine(staging, "config"));

                File.WriteAllText(Path.Combine(target, "pi-web-tray.exe"), "old");
                File.WriteAllText(Path.Combine(target, "pi-web-tray.ini"), "user");
                File.WriteAllText(Path.Combine(target, "server.log"), "log");
                Directory.CreateDirectory(Path.Combine(target, "zh-Hant"));
                File.WriteAllText(Path.Combine(target, "zh-Hant", "old.resources.dll"), "old");
                File.WriteAllText(Path.Combine(target, "old.txt"), "old");
                File.WriteAllText(Path.Combine(root, "outside.txt"), "keep");
                File.WriteAllText(Path.Combine(target, Updater.ManifestName),
                    "pi-web-tray.exe" + Environment.NewLine
                    + "./old.txt" + Environment.NewLine
                    + "zh-Hant/old.resources.dll" + Environment.NewLine
                    + "../outside.txt" + Environment.NewLine
                    + "sub/../pi-web-tray.exe" + Environment.NewLine
                    + "server.log" + Environment.NewLine
                    + "pi-web-tray.ini" + Environment.NewLine);

                File.WriteAllText(Path.Combine(staging, "pi-web-tray.exe"), "new");
                File.WriteAllText(Path.Combine(staging, "pi-web-tray.exe.config"), "config");
                File.WriteAllText(Path.Combine(staging, "zh-Hans", "pi-web-tray.resources.dll"), "dll");
                File.WriteAllText(Path.Combine(staging, "config", "pi-web-tray.ini"), "sample");
                File.WriteAllText(Path.Combine(staging, "pi-web-tray.ini"), "should-not-copy");
                File.WriteAllText(Path.Combine(staging, "server.log"), "should-not-copy");

                string stagingHash1 = Updater.ComputeStagingHash(staging);
                string stagingHash2 = Updater.ComputeStagingHash(staging);
                CheckEqual("staging hash stable", stagingHash1, stagingHash2);
                Check("staging hash length", stagingHash1.Length == 64);

                File.WriteAllText(Path.Combine(staging, Updater.ManifestName),
                    "attacker.txt" + Environment.NewLine);
                CheckEqual("staging hash ignores the release manifest",
                    stagingHash1, Updater.ComputeStagingHash(staging));

                File.WriteAllText(Path.Combine(staging, "server.log"), "changed-skip");
                File.WriteAllText(Path.Combine(staging, "pi-web-tray.ini"), "changed-skip");
                CheckEqual("staging hash ignores files that are not copied",
                    stagingHash1, Updater.ComputeStagingHash(staging));

                File.WriteAllText(Path.Combine(staging, "pi-web-tray.exe"), "tampered");
                Check("staging hash detects file changes",
                    stagingHash1 != Updater.ComputeStagingHash(staging));
                File.WriteAllText(Path.Combine(staging, "pi-web-tray.exe"), "new");

                File.WriteAllText(Path.Combine(staging, "extra.txt"), "extra");
                Check("staging hash detects added files",
                    stagingHash1 != Updater.ComputeStagingHash(staging));

                // The helper creates a protected snapshot and re-verifies it. Adding a
                // file after the tray computed the expected hash must abort the apply.
                MethodInfo snapshotMethod = typeof(Updater).GetMethod("SnapshotStaging",
                    BindingFlags.Static | BindingFlags.NonPublic);
                object[] snapshotArgs = new object[]
                {
                    staging, stagingHash1, target, logPath, null
                };
                object snapshotResult = snapshotMethod.Invoke(null, snapshotArgs);
                Check("helper snapshot rejects files added after the hash", snapshotResult == null);
                Check("helper snapshot leaves no staging snapshot",
                    Directory.GetDirectories(target, ".pi-web-tray-stage-*").Length == 0);
                File.Delete(Path.Combine(staging, "extra.txt"));

                UpdateCopyResult copy = Updater.CopyFiles(staging, target, logPath);

                CheckEqual("update replaces exe", "new", File.ReadAllText(Path.Combine(target, "pi-web-tray.exe")));
                CheckEqual("update copies config", "config", File.ReadAllText(Path.Combine(target, "pi-web-tray.exe.config")));
                CheckEqual("update keeps user ini", "user", File.ReadAllText(Path.Combine(target, "pi-web-tray.ini")));
                CheckEqual("update keeps log", "log", File.ReadAllText(Path.Combine(target, "server.log")));
                CheckEqual("update copies culture", "dll",
                    File.ReadAllText(Path.Combine(target, "zh-Hans", "pi-web-tray.resources.dll")));
                CheckEqual("update copies the sample config", "sample",
                    File.ReadAllText(Path.Combine(target, "config", "pi-web-tray.ini")));
                Check("update keeps a backup until restart", Directory.Exists(copy.Backup));
                Check("update backs up old-only files for rollback",
                    File.Exists(Path.Combine(copy.Backup, "old.txt"))
                    && File.Exists(Path.Combine(copy.Backup, "zh-Hant", "old.resources.dll")));
                Check("update leaves old-only files in place until restart",
                    File.Exists(Path.Combine(target, "old.txt")));
                Check("update marks the backup as incomplete until restart",
                    File.Exists(copy.Backup + ".incomplete"));
                Check("update marks a finished backup as complete",
                    File.Exists(copy.Backup + ".complete"));
                Check("update defers stale cleanup",
                    File.Exists(Path.Combine(target, "old.txt")));

                Updater.CleanupStaleFiles(target, copy.Managed, logPath);

                Check("update removes stale file", !File.Exists(Path.Combine(target, "old.txt")));
                Check("stale cleanup keeps the rollback copy",
                    File.Exists(Path.Combine(copy.Backup, "old.txt")));
                Check("stale cleanup never removes a runtime log",
                    File.Exists(Path.Combine(target, "server.log")));
                Check("stale cleanup never removes the user ini",
                    File.Exists(Path.Combine(target, "pi-web-tray.ini")));
                Check("update removes empty stale directory",
                    !Directory.Exists(Path.Combine(target, "zh-Hant")));
                Check("manifest never deletes outside the target",
                    File.Exists(Path.Combine(root, "outside.txt")));
                string manifest = File.ReadAllText(Path.Combine(target, Updater.ManifestName));
                Check("manifest lists new executable", manifest.Contains("pi-web-tray.exe"));
                Check("manifest lists copied config", manifest.Contains("config/pi-web-tray.ini"));
                Check("manifest drops stale file", !manifest.Contains("old.txt"));

                Updater.DeleteBackup(copy.Backup);
                Check("update leaves no backup directory",
                    Directory.GetDirectories(target, ".pi-web-tray-backup-*").Length == 0);
                Check("update removes the incomplete marker",
                    !File.Exists(copy.Backup + ".incomplete"));
                Check("update removes the complete marker",
                    !File.Exists(copy.Backup + ".complete"));
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        private static void UpdateManifestHardlinkTests()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-manifest-link-" + Guid.NewGuid().ToString("N"));
            string target = Path.Combine(root, "target.txt");
            string link = Path.Combine(root, "pi-web-tray.files.txt");
            try
            {
                Directory.CreateDirectory(root);
                File.WriteAllText(target, "original", new UTF8Encoding(false));
                if (!CreateHardLinkW(link, target, IntPtr.Zero))
                {
                    Console.WriteLine("[skip] hard links are unavailable on this temp volume");
                    return;
                }

                List<string> files = new List<string>();
                files.Add("pi-web-tray.exe");
                string error;
                Check("manifest write accepts a hard-linked destination",
                    Updater.WriteManifest(link, files, out error));
                Check("manifest hard-link write leaves its target unchanged",
                    File.ReadAllText(target) == "original");
                Check("manifest write replaces the link entry",
                    File.ReadAllText(link).Contains("pi-web-tray.exe"));
            }
            finally
            {
                try { File.Delete(link); } catch (Exception) { }
                try { File.Delete(target); } catch (Exception) { }
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        private static void UpdateCleanupTests()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-cleanup-" + Guid.NewGuid().ToString("N"));
            string oldWork = Path.Combine(root, "old-work");
            string activeWork = Path.Combine(root, "active-work");
            try
            {
                Directory.CreateDirectory(oldWork);
                Directory.CreateDirectory(activeWork);
                File.WriteAllText(Path.Combine(activeWork, "partial.zip"), "partial");
                File.WriteAllText(Path.Combine(activeWork, "staging-marker"), "partial");
                Directory.SetLastWriteTimeUtc(oldWork, DateTime.UtcNow.AddHours(-2));
                Directory.SetLastWriteTimeUtc(activeWork, DateTime.UtcNow);

                MethodInfo cleanup = typeof(Updater).GetMethod("CleanupOld",
                    BindingFlags.Static | BindingFlags.NonPublic);
                Check("cleanup method is available", cleanup != null);
                if (cleanup != null) cleanup.Invoke(null, new object[] { root });

                Check("old update work is removed", !Directory.Exists(oldWork));
                Check("active update work is kept", Directory.Exists(activeWork)
                    && File.Exists(Path.Combine(activeWork, "partial.zip")));
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        private static void WriteDiagTests()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-diag-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                string path = Path.Combine(root, "diag.txt");
                Program.WriteDiagFile(path, "first");
                Check("diagnostic file is written", File.Exists(path)
                    && File.ReadAllText(path) == "first");
                Program.WriteDiagFile(path, "second");
                Check("diagnostic file is replaced atomically", File.ReadAllText(path) == "second");
                Check("diagnostic replacement leaves no temp files",
                    Directory.GetFiles(root, "diag.txt.*.tmp").Length == 0
                    && Directory.GetFiles(root, "diag.txt.*.bak").Length == 0);
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        private static void UpdateRollbackTests()
        {
            string root = Path.Combine(Path.GetTempPath(), "pi-web-tray-rollback-" + Guid.NewGuid().ToString("N"));
            string target = Path.Combine(root, "target");
            string staging = Path.Combine(root, "staging");
            string logPath = Path.Combine(root, "update.log");
            try
            {
                Directory.CreateDirectory(target);
                Directory.CreateDirectory(staging);
                File.WriteAllText(Path.Combine(target, "pi-web-tray.exe"), "old");
                File.WriteAllText(Path.Combine(target, "keep.txt"), "keep");
                File.WriteAllText(Path.Combine(staging, "pi-web-tray.exe"), "new");
                File.WriteAllText(Path.Combine(staging, "new-only.txt"), "new");

                UpdateCopyResult copy = Updater.CopyFiles(staging, target, logPath);
                CheckEqual("rollback setup replaces exe", "new",
                    File.ReadAllText(Path.Combine(target, "pi-web-tray.exe")));
                Check("rollback setup copies new file",
                    File.Exists(Path.Combine(target, "new-only.txt")));

                Check("rollback completes", Updater.Rollback(copy.Backup, target, copy.Managed, logPath));

                CheckEqual("rollback restores the old executable", "old",
                    File.ReadAllText(Path.Combine(target, "pi-web-tray.exe")));
                Check("rollback removes files new to the release",
                    !File.Exists(Path.Combine(target, "new-only.txt")));
                Check("rollback keeps unmanaged files",
                    File.Exists(Path.Combine(target, "keep.txt")));
                Check("rollback removes the backup", !Directory.Exists(copy.Backup));
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        private static void UpdateLayoutTransitionTests()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-layout-" + Guid.NewGuid().ToString("N"));
            string target = Path.Combine(root, "target");
            string staging = Path.Combine(root, "staging");
            string logPath = Path.Combine(root, "update.log");
            try
            {
                Directory.CreateDirectory(target);
                Directory.CreateDirectory(staging);
                Directory.CreateDirectory(Path.Combine(target, "parent"));
                File.WriteAllText(Path.Combine(target, "old-node.txt"), "old-file");
                File.WriteAllText(Path.Combine(target, "parent", "old.txt"), "old-child");
                File.WriteAllText(Path.Combine(target, Updater.ManifestName),
                    "old-node.txt" + Environment.NewLine
                    + "parent/old.txt" + Environment.NewLine);

                Directory.CreateDirectory(Path.Combine(staging, "old-node.txt"));
                File.WriteAllText(Path.Combine(staging, "old-node.txt", "child.txt"), "new-child");
                File.WriteAllText(Path.Combine(staging, "parent"), "new-file");

                UpdateCopyResult copy = Updater.CopyFiles(staging, target, logPath);
                Check("a file can become a directory during an update",
                    Directory.Exists(Path.Combine(target, "old-node.txt"))
                    && File.Exists(Path.Combine(target, "old-node.txt", "child.txt")));
                Check("a directory can become a file during an update",
                    File.Exists(Path.Combine(target, "parent"))
                    && File.ReadAllText(Path.Combine(target, "parent")) == "new-file");
                Check("layout transition backs up the old file",
                    File.Exists(Path.Combine(copy.Backup, "old-node.txt")));
                Check("layout transition backs up the old child",
                    File.Exists(Path.Combine(copy.Backup, "parent", "old.txt")));

                Check("layout transition rollback succeeds",
                    Updater.Rollback(copy.Backup, target, copy.Managed, logPath));
                Check("rollback restores the old file",
                    File.Exists(Path.Combine(target, "old-node.txt"))
                    && File.ReadAllText(Path.Combine(target, "old-node.txt")) == "old-file");
                Check("rollback restores the old child and directory",
                    File.Exists(Path.Combine(target, "parent", "old.txt"))
                    && File.ReadAllText(Path.Combine(target, "parent", "old.txt")) == "old-child");
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        private static void UpdateSnapshotMoveTests()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-snapshot-move-" + Guid.NewGuid().ToString("N"));
            string target = Path.Combine(root, "target");
            string staging = Path.Combine(target, ".pi-web-tray-stage-test");
            string log = Path.Combine(root, "update.log");
            try
            {
                Directory.CreateDirectory(staging);
                File.WriteAllText(Path.Combine(target, "pi-web-tray.exe"), "old");
                File.WriteAllText(Path.Combine(target, "old.txt"), "old");
                File.WriteAllText(Path.Combine(staging, "pi-web-tray.exe"), "new");
                Directory.CreateDirectory(Path.Combine(staging, "nested"));
                File.WriteAllText(Path.Combine(staging, "nested", "new.txt"), "new");

                UpdateCopyResult copy = Updater.CopyFiles(staging, target, log);
                CheckEqual("snapshot move replaces executable", "new",
                    File.ReadAllText(Path.Combine(target, "pi-web-tray.exe")));
                Check("snapshot source is consumed by the move",
                    !File.Exists(Path.Combine(staging, "pi-web-tray.exe")));
                Check("snapshot move copies nested content", File.Exists(
                    Path.Combine(target, "nested", "new.txt")));
                Check("snapshot backup keeps the old executable",
                    File.Exists(Path.Combine(copy.Backup, "pi-web-tray.exe")));
                Check("rollback from a moved snapshot succeeds",
                    Updater.Rollback(copy.Backup, target, copy.Managed, log));
                CheckEqual("snapshot rollback restores the old executable", "old",
                    File.ReadAllText(Path.Combine(target, "pi-web-tray.exe")));
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        private static void UpdateRunningExecutableTests()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-running-" + Guid.NewGuid().ToString("N"));
            string target = Path.Combine(root, "target");
            string staging = Path.Combine(target, ".pi-web-tray-stage-running");
            string logPath = Path.Combine(root, "update.log");
            Process running = null;
            try
            {
                Directory.CreateDirectory(target);
                Directory.CreateDirectory(staging);
                // Use a real executable image so the loader holds the same kind of
                // mapping as the tray. Copying cmd.exe makes the test independent of
                // the tray's own service/configuration.
                File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    Path.Combine(target, "pi-web-tray.exe"), true);
                File.WriteAllText(Path.Combine(staging, "pi-web-tray.exe"), "new");
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = Path.Combine(target, "pi-web-tray.exe");
                psi.Arguments = "/c ping -n 20 127.0.0.1 >nul";
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                running = Process.Start(psi);
                Thread.Sleep(300);

                UpdateCopyResult copy = Updater.CopyFiles(staging, target, logPath);
                CheckEqual("atomic replacement updates a running executable", "new",
                    File.ReadAllText(Path.Combine(target, "pi-web-tray.exe")));
                Check("atomic replacement keeps the old executable in the backup",
                    File.Exists(Path.Combine(copy.Backup, "pi-web-tray.exe"))
                    && new FileInfo(Path.Combine(copy.Backup, "pi-web-tray.exe")).Length > 0);
                Check("atomic replacement consumes the staged executable",
                    !File.Exists(Path.Combine(staging, "pi-web-tray.exe")));
            }
            finally
            {
                if (running != null)
                {
                    try { if (!running.HasExited) running.Kill(); } catch (Exception) { }
                    try { running.Dispose(); } catch (Exception) { }
                }
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        private static void UpdateTargetTests()
        {
            string root = Path.Combine(Path.GetTempPath(), "pi-web-tray-target-" + Guid.NewGuid().ToString("N"));
            string valid = Path.Combine(root, "valid");
            string invalid = Path.Combine(root, "invalid");
            string missing = Path.Combine(root, "missing");

            try
            {
                Directory.CreateDirectory(valid);
                Directory.CreateDirectory(invalid);
                File.Copy(typeof(Updater).Assembly.Location, Path.Combine(valid, "pi-web-tray.exe"));
                File.WriteAllText(Path.Combine(invalid, "pi-web-tray.exe"), "not an executable");

                string reason;
                Check("recognises a Pi Web Tray installation",
                    Updater.IsPiWebTrayInstallation(valid, out reason));
                Check("rejects a directory without pi-web-tray.exe",
                    !Updater.IsPiWebTrayInstallation(missing, out reason));
                Check("rejects a non-Pi-Web-Tray executable",
                    !Updater.IsPiWebTrayInstallation(invalid, out reason));
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        private static void UnsafeLogFallbackTests()
        {
            Check("non-elevated tray may use the known-unavailable log fallback",
                TrayApp.UseUnsafeLogFallback(false, 0));
            Check("elevated tray never uses the unsafe log fallback",
                !TrayApp.UseUnsafeLogFallback(true, 0));
            Check("unknown log-host state is not treated as unavailable",
                !TrayApp.UseUnsafeLogFallback(false, -1));
            Check("available log host uses the safe writer",
                !TrayApp.UseUnsafeLogFallback(false, 1));
        }

        private static void LogHostTests()
        {
            string root = Path.Combine(Path.GetTempPath(), "pi-web-tray-loghost-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(root, "server.log");
            string originalHome = Environment.GetEnvironmentVariable("PI_WEB_TRAY_HOME");
            string originalInstance = Environment.GetEnvironmentVariable("PI_WEB_TRAY_INSTANCE");
            try
            {
                Directory.CreateDirectory(root);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_HOME", root);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", null);
                Check("log host accepts the configured server.log",
                    LogHost.IsExpectedLogPath(path));
                Check("log host rejects an arbitrary file",
                    !LogHost.IsExpectedLogPath(Path.Combine(root, "evil.cmd")));
                Directory.CreateDirectory(path);
                Check("log host rejects a directory at the server.log path",
                    !LogHost.CanOpenForAppend(path));
                Directory.Delete(path);
                CheckEqual("log host mode rejects an arbitrary file", 2,
                    LogHost.Run(new string[] { "--log-host", Path.Combine(root, "evil.cmd") }));
                CheckEqual("log host mode rejects a missing path", 2,
                    LogHost.Run(new string[] { "--log-host" }));
                CheckEqual("log host mode rejects an invalid size", 2,
                    LogHost.Run(new string[] { "--log-host", path, "1" }));
                using (MemoryStream input = new MemoryStream(Encoding.UTF8.GetBytes(new string('x', 200))))
                {
                    LogHost.Append(input, path, 100);
                }

                string first = File.ReadAllText(path);
                Check("log host writes the first chunk", first.Contains(new string('x', 200)));
                Check("log host timestamps service lines",
                    first.StartsWith(DateTime.Now.ToString("yyyy-MM-dd"), StringComparison.Ordinal));

                using (MemoryStream input = new MemoryStream(Encoding.UTF8.GetBytes("next")))
                {
                    LogHost.Append(input, path, 100);
                }
                Check("log host rotates before crossing the limit",
                    File.Exists(path + ".1") && File.ReadAllText(path + ".1").Contains(new string('x', 200)));
                string appended = File.ReadAllText(path);
                Check("log host appends after rotation",
                    appended.EndsWith(" next" + Environment.NewLine, StringComparison.Ordinal));

                File.Delete(path);
                File.Delete(path + ".1");
                using (MemoryStream input = new MemoryStream(Encoding.UTF8.GetBytes(
                    "https://user:pass@example.test/?token=secret")))
                {
                    LogHost.Append(input, path, 1024 * 1024);
                }
                string redacted = File.ReadAllText(path);
                Check("log host redacts registry credentials",
                    redacted.EndsWith(" https://***@example.test/?token=***" + Environment.NewLine,
                        StringComparison.Ordinal)
                    && !redacted.Contains("user:pass")
                    && !redacted.Contains("token=secret"));
            }
            finally
            {
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_HOME", originalHome);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", originalInstance);
                try { Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        private static void LogViewTests()
        {
            string nl = Environment.NewLine;
            CheckEqual("log view keeps CRLF", "a" + nl + "b",
                LogForm.NormalizeLineEndings("a\r\nb"));
            CheckEqual("log view normalizes LF", "a" + nl + "b",
                LogForm.NormalizeLineEndings("a\nb"));
            CheckEqual("log view normalizes CR", "a" + nl + "b",
                LogForm.NormalizeLineEndings("a\rb"));
            CheckEqual("log view normalizes mixed endings",
                "a" + nl + "b" + nl + "c" + nl + "d",
                LogForm.NormalizeLineEndings("a\r\nb\nc\rd"));
            CheckEqual("log view leaves empty text", "", LogForm.NormalizeLineEndings(""));
            Check("log view recognizes the last line as visible",
                LogForm.IsLastLineVisible(999, 999));
            Check("log view does not treat an earlier visible line as the bottom",
                !LogForm.IsLastLineVisible(998, 999));
        }

        private static void UpdaterRestartMutexTests()
        {
            string original = Environment.GetEnvironmentVariable("PI_WEB_TRAY_INSTANCE");
            try
            {
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE",
                    "RestartMutex" + Guid.NewGuid().ToString("N").Substring(0, 8));
                Check("no tray mutex means no running instance",
                    !Updater.TrayInstanceRunning());
                using (Mutex held = new Mutex(false, Instance.MutexName))
                {
                    bool acquired = false;
                    Thread holder = new Thread(delegate ()
                    {
                        try
                        {
                            held.WaitOne();
                            acquired = true;
                            Thread.Sleep(1500);
                            held.ReleaseMutex();
                        }
                        catch (Exception) { }
                    });
                    holder.IsBackground = true;
                    holder.Start();
                    for (int i = 0; i < 50 && !acquired; i++) Thread.Sleep(20);
                    Check("a held tray mutex means a running instance",
                        acquired && Updater.TrayInstanceRunning());
                    holder.Join(5000);
                }
            }
            finally
            {
                if (original == null)
                    Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", null);
                else
                    Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", original);
            }
        }

        private static void ServiceProbeTests()
        {
            string netstat = string.Join(Environment.NewLine, new string[]
            {
                "  TCP    127.0.0.1:30141        0.0.0.0:0              LISTENING       1234",
                "  TCP    [::1]:30141            [::]:0                 LISTENING       5678",
                "  TCP    127.0.0.1:30142        0.0.0.0:0              LISTENING       9999"
            });
            CheckEqual("port owner pid IPv4", 1234, ServiceProbe.ParseListenerPid(netstat, 30141));
            string ipv6 = string.Join(Environment.NewLine, new string[]
            {
                "  TCP    [::]:30141             [::]:0                 LISTENING       2468",
                "  UDP    0.0.0.0:30141          *:*                                    1357"
            });
            CheckEqual("port owner pid IPv6", 2468, ServiceProbe.ParseListenerPid(ipv6, 30141));
            CheckEqual("port owner pid no match", 0, ServiceProbe.ParseListenerPid(netstat, 30143));
            CheckEqual("port owner pid empty", 0, ServiceProbe.ParseListenerPid("", 30141));
            // A longer port ending in the same digits is a different port.
            string collision = "  TCP    0.0.0.0:130141         0.0.0.0:0              LISTENING       4321";
            CheckEqual("port suffix collision is not a match", 0,
                ServiceProbe.ParseListenerPid(collision, 30141));
            // An established connection is not a listener even on the right port.
            string established = "  TCP    127.0.0.1:30141        127.0.0.1:52310        ESTABLISHED     7777";
            CheckEqual("established connection is not a listener", 0,
                ServiceProbe.ParseListenerPid(established, 30141));
            // netstat state text is localized; the parser must not rely on English.
            string localized = "  TCP    0.0.0.0:30141          0.0.0.0:0              ABH\u00d6REN       8888";
            CheckEqual("localized state text still matches", 8888,
                ServiceProbe.ParseListenerPid(localized, 30141));

            Check("pi-web command line js", ServiceProbe.IsPiWebCommandLine(
                @"""C:\Program Files\nodejs\node.exe"" ""C:\Users\u\AppData\Roaming\npm\node_modules\@agegr\pi-web\bin\pi-web.js"" --no-open -p 30141"));
            Check("pi-web command line package", ServiceProbe.IsPiWebCommandLine(
                "node /usr/lib/node_modules/@agegr/pi-web/bin/pi-web.js"));
            CheckEqual("pi-web script path extraction",
                @"C:\Users\u\AppData\Roaming\npm\node_modules\@agegr\pi-web\bin\pi-web.js",
                ServiceProbe.ExtractScriptPath(
                    @"""C:\Program Files\nodejs\node.exe"" ""C:\Users\u\AppData\Roaming\npm\node_modules\@agegr\pi-web\bin\pi-web.js"" --no-open -p 30141"));
            string customScript = Path.Combine(Path.GetTempPath(), "Pi Web Scripts", "server.js");
            string customLine = "\"C:\\Program Files\\nodejs\\node.exe\" \"" +
                customScript + "\" --no-open -p 30141";
            CheckEqual("custom expected script path extraction",
                customScript, ServiceProbe.ExtractScriptPath(customLine, customScript));
            Check("other node command rejected", !ServiceProbe.IsPiWebCommandLine(
                @"node C:\work\other.js"));
            string decoyExpected = @"C:\Users\u\AppData\Roaming\npm\node_modules\@agegr\pi-web\bin\pi-web.js";
            string decoyLine = "\"C:\\Program Files\\nodejs\\node.exe\" \"C:\\work\\listener.js\" --config \""
                + decoyExpected + "\"";
            Check("a config argument containing pi-web.js is not a script",
                !ServiceProbe.IsPiWebCommandLine(decoyLine));
            string decoyExtracted = ServiceProbe.ExtractScriptPath(decoyLine, decoyExpected);
            Check("script extraction ignores a later config argument",
                !string.Equals(decoyExtracted, decoyExpected, StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrEmpty(decoyExtracted));
            Check("script extraction does not expose an unrelated listener script",
                string.IsNullOrEmpty(ServiceProbe.ExtractScriptPath(decoyLine)));
            Check("a decoy script path does not match the expected pi-web script",
                !ServiceProbe.MatchesExpectedScript(new PortOwnerInfo
                {
                    Owner = PortOwner.PiWeb,
                    ScriptPath = decoyExtracted,
                    ImagePath = typeof(ServiceProbe).Assembly.Location
                }, decoyExpected, typeof(ServiceProbe).Assembly.Location));
            Check("the real pi-web script is still accepted",
                ServiceProbe.IsPiWebCommandLine(
                    "\"C:\\Program Files\\nodejs\\node.exe\" \""
                    + decoyExpected + "\" --no-open -p 30141"));
            Check("empty command rejected", !ServiceProbe.IsPiWebCommandLine(""));

            // The `next start` child owns the listening socket, but its command line
            // carries the dependency binary, not pi-web.js. It must not be reported as
            // the launcher: the parent lookup has to run so the installation is
            // recognised without the tray's own process handle.
            string nextChild = "\"C:\\Program Files\\nodejs\\node.exe\" "
                + "\"C:\\Users\\u\\AppData\\Roaming\\npm\\node_modules\\@agegr\\pi-web\\node_modules\\next\\dist\\bin\\next\" start -p 30141";
            Check("a nested pi-web dependency is still a pi-web process",
                ServiceProbe.IsPiWebCommandLine(nextChild));
            CheckEqual("a nested dependency binary is not the launcher script",
                "", ServiceProbe.ExtractScriptPath(nextChild));
            CheckEqual("a nested dependency binary is not the expected script",
                "", ServiceProbe.ExtractScriptPath(nextChild, decoyExpected));

            // Node options that consume a separate value must not let that value
            // pose as the running script (node --require helper.js app.js).
            string piWebScript = @"C:\Users\u\AppData\Roaming\npm\node_modules\@agegr\pi-web\bin\pi-web.js";
            string nodeExe = "\"C:\\Program Files\\nodejs\\node.exe\"";
            string[] separateValueOptions = new string[]
            {
                "--require", "-r", "--import", "--loader", "--experimental-loader"
            };
            foreach (string option in separateValueOptions)
            {
                string line = nodeExe + " " + option + " helper.js \"" + piWebScript + "\" --no-open -p 30141";
                CheckEqual("option value is skipped (" + option + ")",
                    piWebScript, ServiceProbe.ExtractScriptPath(line));
                Check("script after option value is identified (" + option + ")",
                    ServiceProbe.IsPiWebCommandLine(line));
                // The option value itself is not the script the process runs.
                string decoy = nodeExe + " " + option + " \"" + piWebScript + "\" listener.js";
                Check("option value does not pose as the script (" + option + ")",
                    !ServiceProbe.IsPiWebCommandLine(decoy));
                CheckEqual("option value is not extracted as the script (" + option + ")",
                    "", ServiceProbe.ExtractScriptPath(decoy, piWebScript));
            }
            // The inline form is a single token and needs no separate skip.
            string inline = nodeExe + " --require=helper.js \"" + piWebScript + "\"";
            CheckEqual("inline option form keeps the script", piWebScript,
                ServiceProbe.ExtractScriptPath(inline));
            // After the option terminator the next token is the script.
            string terminated = nodeExe + " -- \"" + piWebScript + "\"";
            CheckEqual("option terminator precedes the script", piWebScript,
                ServiceProbe.ExtractScriptPath(terminated));
            // An option after the script is an application argument, not a script.
            string lateOption = nodeExe + " listener.js --require \"" + piWebScript + "\"";
            Check("a late option value is not the script", !ServiceProbe.IsPiWebCommandLine(lateOption));
            CheckEqual("failed owner probe is reported as unavailable",
                L.T("check.ownerUnavailable"),
                ServiceProbe.OwnerText(new PortOwnerInfo
                {
                    Owner = PortOwner.Unknown,
                    CheckFailed = true
                }));
            CheckEqual("incomplete owner probe is reported as unavailable",
                L.T("check.ownerUnavailable"),
                ServiceProbe.OwnerText(new PortOwnerInfo
                {
                    Owner = PortOwner.Unknown,
                    ProbeIncomplete = true
                }));

            int self = System.Diagnostics.Process.GetCurrentProcess().Id;
            Check("native parent pid", NativeProcess.ParentPid(self) > 0);
            Check("native image path", NativeProcess.ImagePath(self).Length > 0);
            Check("native command line", NativeProcess.CommandLine(self).Length > 0);

            if (Environment.Is64BitOperatingSystem)
            {
                string wow64 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    "SysWOW64", "cmd.exe");
                if (File.Exists(wow64))
                {
                    try
                    {
                        System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo();
                        psi.FileName = wow64;
                        // Long-lived on purpose: a short-lived child let the check silently
                        // skip before, and the child must still be alive while probed.
                        psi.Arguments = "/c ping -n 30 127.0.0.1 >nul";
                        psi.UseShellExecute = false;
                        psi.CreateNoWindow = true;
                        using (System.Diagnostics.Process child = System.Diagnostics.Process.Start(psi))
                        {
                            try
                            {
                                Check("wow64 child alive during probe", !child.HasExited);
                                string wowLine = NativeProcess.CommandLine(child.Id);
                                Check("wow64 command line", wowLine.IndexOf(
                                    "cmd.exe", StringComparison.OrdinalIgnoreCase) >= 0);
                            }
                            finally
                            {
                                try { Sys.KillTree(child.Id); } catch (Exception) { }
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // SysWOW64 is optional in constrained test environments.
                    }
                }
            }
            Check("system tool path is absolute", Path.IsPathRooted(Sys.SystemExecutable("netstat.exe")));
            string fullyQualified;
            Check("a fully qualified path is accepted",
                EnvironmentProbe.TryGetFullyQualifiedPath(@"C:\nodejs", out fullyQualified)
                && Path.IsPathRooted(fullyQualified));
            Check("a relative path is rejected",
                !EnvironmentProbe.TryGetFullyQualifiedPath("nodejs", out fullyQualified));
            Check("a drive-relative path is rejected",
                !EnvironmentProbe.TryGetFullyQualifiedPath("C:nodejs", out fullyQualified));
            Check("a root-relative path is rejected",
                !EnvironmentProbe.TryGetFullyQualifiedPath(@"\nodejs", out fullyQualified));
            Check("a quoted absolute path is accepted",
                EnvironmentProbe.TryGetFullyQualifiedPath("\"C:\\nodejs\"", out fullyQualified)
                && Path.IsPathRooted(fullyQualified));
        }

        private static void StateFileTests()
        {
            string original = Environment.GetEnvironmentVariable("PI_WEB_TRAY_HOME");
            string temp = Path.Combine(Path.GetTempPath(), "pi-web-tray-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_HOME", temp);
                TrayState.Save(0, true, 30141);

                Check("state file created", File.Exists(TrayState.StatePath()));
                Check("session state file created", File.Exists(TrayState.SessionStatePath()));
                Check("session state carries the port",
                    File.ReadAllText(TrayState.SessionStatePath()).Contains("Port=30141"));
                TrayState.ClearServiceStopRequest();
                Check("no service stop marker by default", !TrayState.ServiceStopRequested());
                Check("service stop marker can be written", TrayState.RequestServiceStop());
                Check("service stop marker is persisted", TrayState.ServiceStopRequested());
                CheckEqual("service stop marker content", "1",
                    File.ReadAllText(TrayState.ServiceStopRequestPath()).Trim());
                using (FileStream locked = new FileStream(TrayState.ServiceStopRequestPath(),
                    FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    Check("a locked stop marker reports that it was not cleared",
                        !TrayState.ClearServiceStopRequest());
                }
                Check("service stop marker can be cleared", TrayState.ClearServiceStopRequest());
                Check("cleared service stop marker is gone", !TrayState.ServiceStopRequested());
                string content = File.ReadAllText(TrayState.StatePath());
                Check("state has pid", content.Contains("Pid=0"));
                Check("state has port", content.Contains("Port=30141"));
                Check("state has session", content.Contains("Session="));
                Check("state records the owning image", content.Contains("Exe="));
                int recordedPort;
                Check("recorded port survives a dead tray",
                    TrayState.TryGetRecordedPort(out recordedPort) && recordedPort == 30141);

                // pid 0 is never a real process, so the stale-state guard must answer false
                Check("stale state is not trusted", !TrayState.InstanceIsElevated());

                // A state file owned by another process must not be deleted by this one.
                TrayState.Save(4, true, 30141);
                TrayState.Delete();
                Check("another process's state is kept", File.Exists(TrayState.StatePath()));
                Check("another process's session state is kept",
                    File.Exists(TrayState.SessionStatePath()));
                File.Delete(TrayState.StatePath());
                File.Delete(TrayState.SessionStatePath());

                // our own pid is alive -> trusted
                TrayState.Save(System.Diagnostics.Process.GetCurrentProcess().Id, true, 30141);
                Check("live state is trusted", TrayState.InstanceIsElevated());
                int runningPort;
                Check("live state reports the running port",
                    TrayState.TryGetRunningPort(out runningPort) && runningPort == 30141);

                TrayState.Save(System.Diagnostics.Process.GetCurrentProcess().Id, false, 30222);
                Check("state port can change",
                    TrayState.TryGetRunningPort(out runningPort) && runningPort == 30222);

                // The elevated update helper must read the tray PID through the
                // same verified path the tray uses, not a plain file read.
                int helperPid;
                Check("helper reads the recorded tray pid",
                    Updater.TryReadStatePid(TrayState.SessionStatePath(), out helperPid)
                    && helperPid == System.Diagnostics.Process.GetCurrentProcess().Id);
                Check("helper rejects a missing state file",
                    !Updater.TryReadStatePid(Path.Combine(temp, "missing-state.ini"), out helperPid));

                TrayState.Delete();
                Check("state deleted", !File.Exists(TrayState.StatePath()));
                Check("session state deleted", !File.Exists(TrayState.SessionStatePath()));

                string hardTarget = Path.Combine(temp, "state-hard-target.ini");
                string hardLink = TrayState.StatePath();
                try
                {
                    File.WriteAllText(hardTarget, "Port=39999\n", new UTF8Encoding(false));
                    if (CreateHardLinkW(hardLink, hardTarget, IntPtr.Zero))
                    {
                        int hardPort;
                        Check("a hard-linked state file is not trusted",
                            !TrayState.TryGetRecordedPort(out hardPort));
                        int hardPid;
                        Check("the helper does not follow a hard-linked state file",
                            !Updater.TryReadStatePid(hardLink, out hardPid));
                    }
                }
                finally
                {
                    try { File.Delete(hardLink); } catch (Exception) { }
                    try { File.Delete(hardTarget); } catch (Exception) { }
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_HOME", original);
                try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch (Exception) { }
            }
        }

        private static void HttpProbeTestsSkip()
        {
            // IsHttpOk needs a listening server, so only the cheap negative case is covered here;
            // the positive path is exercised by the manual checklist in README.md.
            Check("closed port reports closed", !Net.IsPortOpen(1, 300));
            Check("closed port has no HTTP", !Net.IsHttpOk("http://127.0.0.1:1/", 500));

            // Regression: some Windows builds report a newly created listener with a
            // bogus state (0 or FIN_WAIT_1). The listener table must still find it and
            // identify the owning process.
            TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            try
            {
                listener.Start();
                int openPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                Check("open port reports open", Net.IsPortOpen(openPort, 500));
                CheckEqual("open port owner is current process",
                    System.Diagnostics.Process.GetCurrentProcess().Id,
                    TcpListenerTable.ListenerPid(openPort));
            }
            finally
            {
                listener.Stop();
            }

            // The listener table has a different row layout for IPv6; make sure the
            // PID lookup stays correct there as well. IPv6 may be disabled on old systems.
            TcpListener listener6 = null;
            try
            {
                listener6 = new TcpListener(IPAddress.IPv6Loopback, 0);
                listener6.Server.SetSocketOption(
                    SocketOptionLevel.IPv6, SocketOptionName.IPv6Only, true);
                listener6.Start();
                int openPort6 = ((IPEndPoint)listener6.LocalEndpoint).Port;
                Check("IPv6 open port reports open", Net.IsPortOpen(openPort6, 500));
                CheckEqual("IPv6 open port owner is current process",
                    System.Diagnostics.Process.GetCurrentProcess().Id,
                    TcpListenerTable.ListenerPid(openPort6));
            }
            catch (SocketException)
            {
                // IPv6 is optional on the systems this tray supports.
            }
            finally
            {
                if (listener6 != null) listener6.Stop();
            }
        }

        // The updater's zip-slip defence had no test before; it is the only security
        // component on the extract path. A crafted archive must be rejected while its
        // harmless entries stay where they belong.
        private static void UpdaterExtractTests()
        {
            string root = Path.Combine(Path.GetTempPath(), "pi-web-tray-extract-" + Guid.NewGuid().ToString("N"));
            string dir = Path.Combine(root, "extract");
            try
            {
                Directory.CreateDirectory(dir);

                // 1. A relative parent escape mixed with a normal entry
                string zip = Path.Combine(root, "update.zip");
                using (FileStream stream = File.Create(zip))
                using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Create))
                {
                    WriteZipEntry(archive, "pi-web-tray.exe", "new exe");
                    WriteZipEntry(archive, "../evil.txt", "escaped");
                }

                bool threw = false;
                try { Updater.Extract(zip, dir); }
                catch (InvalidDataException) { threw = true; }
                Check("zip-slip entry rejected", threw);
                Check("zip-slip wrote nothing outside the target",
                    !File.Exists(Path.Combine(root, "evil.txt")));

                // 2. An absolute path entry
                zip = Path.Combine(root, "absolute.zip");
                using (FileStream stream = File.Create(zip))
                using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Create))
                {
                    WriteZipEntry(archive, Path.GetPathRoot(dir).TrimEnd('\\', '/') + "\\pi-web-tray-evil.txt", "absolute");
                }

                threw = false;
                try { Updater.Extract(zip, dir); }
                catch (InvalidDataException) { threw = true; }
                Check("absolute path entry rejected", threw);

                // 3. A well-formed archive with nested entries extracts normally
                zip = Path.Combine(root, "clean.zip");
                using (FileStream stream = File.Create(zip))
                using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Create))
                {
                    WriteZipEntry(archive, "pi-web-tray.exe", "new exe");
                    WriteZipEntry(archive, "zh-Hans/pi-web-tray.resources.dll", "dll");
                }

                string cleanDir = Path.Combine(root, "clean");
                Directory.CreateDirectory(cleanDir);
                Updater.Extract(zip, cleanDir);
                CheckEqual("clean archive extracts the executable", "new exe",
                    File.ReadAllText(Path.Combine(cleanDir, "pi-web-tray.exe")));
                CheckEqual("clean archive extracts nested entries", "dll",
                    File.ReadAllText(Path.Combine(cleanDir, "zh-Hans", "pi-web-tray.resources.dll")));

                // 4. An archive with too many entries is rejected (zip bomb guard).
                zip = Path.Combine(root, "many.zip");
                using (FileStream stream = File.Create(zip))
                using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Create))
                {
                    for (int i = 0; i <= 10000; i++) WriteZipEntry(archive, "f" + i + ".txt", "x");
                }
                threw = false;
                try { Updater.Extract(zip, Path.Combine(root, "many")); }
                catch (InvalidDataException) { threw = true; }
                Check("archive entry count limit enforced", threw);

                // 5. Explicit directory entries create directories.
                zip = Path.Combine(root, "dirs.zip");
                using (FileStream stream = File.Create(zip))
                using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Create))
                {
                    archive.CreateEntry("sub/");
                    WriteZipEntry(archive, "sub/file.txt", "nested");
                }
                string dirTarget = Path.Combine(root, "dirs");
                Updater.Extract(zip, dirTarget);
                Check("directory entry creates the directory",
                    Directory.Exists(Path.Combine(dirTarget, "sub")));
                CheckEqual("file under a directory entry extracts", "nested",
                    File.ReadAllText(Path.Combine(dirTarget, "sub", "file.txt")));

                // 6. An entry whose destination crosses a junction is rejected and
                // the junction target receives nothing.
                string outside = Path.Combine(root, "outside");
                Directory.CreateDirectory(outside);
                string reparseTarget = Path.Combine(root, "reparse");
                Directory.CreateDirectory(reparseTarget);
                if (CreateJunction(Path.Combine(reparseTarget, "link"), outside))
                {
                    zip = Path.Combine(root, "reparse.zip");
                    using (FileStream stream = File.Create(zip))
                    using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Create))
                    {
                        WriteZipEntry(archive, "link/evil.txt", "escaped");
                    }
                    threw = false;
                    try { Updater.Extract(zip, reparseTarget); }
                    catch (InvalidDataException) { threw = true; }
                    Check("entry through a junction is rejected", threw);
                    Check("junction target received nothing",
                        !File.Exists(Path.Combine(outside, "evil.txt")));
                }
            }
            finally
            {
                try { PathSafety.DeleteTreeSafe(root); } catch (Exception) { }
            }
        }

        // Trust decisions must reject lookalike hosts, not just unrelated ones.
        private static void UpdaterTrustTests()
        {
            Check("lookalike github host rejected",
                !Updater.IsTrustedUrl("https://github.com.evil.example/x"));
            Check("prefix-lookalike host rejected",
                !Updater.IsTrustedUrl("https://evilgithub.com/x"));
            Check("lookalike objects host rejected",
                !Updater.IsTrustedUrl("https://githubusercontent.com.evil.example/x"));
            Check("lookalike assets host rejected",
                !Updater.IsTrustedUrl("https://githubassets.com.evil.example/x"));
            Check("a real github subdomain is accepted",
                Updater.IsTrustedUrl("https://codeload.github.com/x"));
            Check("userinfo cannot disguise the host",
                !Updater.IsTrustedUrl("https://github.com@evil.example/x"));
            Check("a non-https scheme is rejected",
                !Updater.IsTrustedUrl("file://github.com/x"));

            string hash = new string('a', 64);
            CheckEqual("uppercase checksum is lowercased", hash,
                Updater.ParseChecksum(new string('A', 64) + "  file.zip"));
            string multi = new string('b', 64) + "  other.zip\r\n"
                + hash + "  pi-web-tray-0.2.0-win.zip\r\n";
            CheckEqual("checksum picks the matching line from several", hash,
                Updater.ParseChecksum(multi, "pi-web-tray-0.2.0-win.zip"));

            Check("stable is newer than its pre-release", Updater.IsNewer("1.0.0", "1.0.0-beta"));
            Check("pre-release is not newer than stable", !Updater.IsNewer("1.0.0-beta", "1.0.0"));
            Check("a pre-release does not satisfy the stable minimum",
                !VersionUtil.AtLeast("1.0.0-beta", "1.0.0"));
            Check("stable satisfies a pre-release minimum",
                VersionUtil.AtLeast("1.0.0", "1.0.0-beta"));
        }

        // The helper decodes a restart-environment block from its command line;
        // malformed or injected content must never become environment variables.
        private static void RestartEnvironmentSafetyTests()
        {
            string block = "PI_WEB_TRAY_INSTANCE=dev\nPI_WEB_TRAY_PORT=30198\n";
            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(block));
            Dictionary<string, string> decoded = Updater.DecodeRestartEnvironment(encoded);
            CheckEqual("restart env instance round-trips", "dev", decoded["PI_WEB_TRAY_INSTANCE"]);
            CheckEqual("restart env port round-trips", "30198", decoded["PI_WEB_TRAY_PORT"]);

            string injected = Convert.ToBase64String(Encoding.UTF8.GetBytes(
                "PI_WEB_TRAY_INSTANCE=dev\r\nEVIL=1\n"));
            Check("restart env rejects CRLF-smuggled values",
                Updater.DecodeRestartEnvironment(injected).Count == 0);

            string unknown = Convert.ToBase64String(Encoding.UTF8.GetBytes(
                "EVIL_NAME=x\nPI_WEB_TRAY_LANG=zh\n"));
            Dictionary<string, string> filtered = Updater.DecodeRestartEnvironment(unknown);
            Check("restart env filters unknown names",
                !filtered.ContainsKey("EVIL_NAME") && filtered["PI_WEB_TRAY_LANG"] == "zh");

            string junk = Convert.ToBase64String(Encoding.UTF8.GetBytes(
                "noseparator\n=novalue\nPI_WEB_TRAY_LANG=en\n"));
            Dictionary<string, string> junkDecoded = Updater.DecodeRestartEnvironment(junk);
            Check("restart env ignores malformed lines",
                junkDecoded.Count == 1 && junkDecoded["PI_WEB_TRAY_LANG"] == "en");

            Check("malformed base64 restart env is ignored",
                Updater.DecodeRestartEnvironment("!!!not-base64!!!").Count == 0);
            Check("empty restart env is ignored",
                Updater.DecodeRestartEnvironment("").Count == 0);
            string oversized = Convert.ToBase64String(Encoding.UTF8.GetBytes(
                "PI_WEB_TRAY_INSTANCE=" + new string('x', 40000) + "\n"));
            Check("oversized restart env is ignored",
                Updater.DecodeRestartEnvironment(oversized).Count == 0);
        }

        private static void UpdaterSourceIdentityTests()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-source-id-" + Guid.NewGuid().ToString("N"));
            string staging = Path.Combine(root, "staging");
            string target = Path.Combine(root, "target");
            string outside = Path.Combine(root, "outside");
            string log = Path.Combine(root, "update.log");
            try
            {
                Directory.CreateDirectory(staging);
                Directory.CreateDirectory(target);
                Directory.CreateDirectory(outside);
                string outsideFile = Path.Combine(outside, "payload.txt");
                File.WriteAllText(outsideFile, "protected payload");
                string stagingFile = Path.Combine(staging, "payload.txt");
                if (!CreateHardLinkW(stagingFile, outsideFile, IntPtr.Zero))
                {
                    Console.WriteLine("[skip] hard links are unavailable on this temp volume");
                    return;
                }

                string stagingHash = Updater.ComputeStagingHash(staging);
                MethodInfo snapshotStaging = typeof(Updater).GetMethod("SnapshotStaging",
                    BindingFlags.Static | BindingFlags.NonPublic);
                Check("staging snapshot method is available", snapshotStaging != null);
                if (snapshotStaging != null)
                {
                    object result = snapshotStaging.Invoke(null, new object[]
                    {
                        staging, stagingHash, target, log, null
                    });
                    Check("staging hard-link source is rejected", result == null);
                }

                string zip = Path.Combine(root, "release.zip");
                using (FileStream stream = File.Create(zip))
                using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Create))
                {
                    ZipArchiveEntry entry = archive.CreateEntry("pi-web-tray.exe");
                    using (Stream entryStream = entry.Open())
                    using (StreamWriter writer = new StreamWriter(entryStream, new UTF8Encoding(false)))
                        writer.Write("new exe");
                }

                string zipLink = Path.Combine(root, "release-hard.zip");
                if (CreateHardLinkW(zipLink, zip, IntPtr.Zero))
                {
                    string zipHash = Updater.ComputeSha256(zipLink);
                    MethodInfo snapshotZip = typeof(Updater).GetMethod("SnapshotFromZip",
                        BindingFlags.Static | BindingFlags.NonPublic);
                    Check("zip snapshot method is available", snapshotZip != null);
                    if (snapshotZip != null)
                    {
                        object result = snapshotZip.Invoke(null, new object[]
                        {
                            zipLink, zipHash, target, log, null
                        });
                        Check("zip hard-link source is rejected", result == null);
                    }
                }

                Check("rejected update sources leave no staging snapshot",
                    Directory.GetDirectories(target, ".pi-web-tray-stage-*").Length == 0);
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        private static void WriteZipEntry(ZipArchive archive, string name, string content)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using (Stream stream = entry.Open())
            using (StreamWriter writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(content);
            }
        }

        // The documented defaults were never asserted against the code before; the ini is
        // the contract users read (README table) and Config.WriteDefaultIni writes.
        private static void ConfigDefaultTests()
        {
            string originalHome = Environment.GetEnvironmentVariable("PI_WEB_TRAY_HOME");
            string originalInstance = Environment.GetEnvironmentVariable("PI_WEB_TRAY_INSTANCE");
            string originalPort = Environment.GetEnvironmentVariable("PI_WEB_TRAY_PORT");
            string originalLang = Environment.GetEnvironmentVariable("PI_WEB_TRAY_LANG");
            string originalPortable = Environment.GetEnvironmentVariable("PI_WEB_TRAY_PORTABLE");
            string temp = Path.Combine(Path.GetTempPath(), "pi-web-tray-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_HOME", temp);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", null);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_PORT", null);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_LANG", null);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_PORTABLE", null);

                Config config = Config.Load(true);

                // Field defaults (used when a key is absent from the ini) are part of the
                // documented contract too; the ini value covering them is not enough.
                Config fresh = new Config();
                CheckEqual("field default port", 30141, fresh.Port);
                Check("field default auto install", fresh.AutoInstall);
                Check("field default install Pi is off", !fresh.InstallPi);
                Check("field default auto restart is off", !fresh.AutoRestart);
                Check("field default auto update check is off", !fresh.AutoCheckUpdates);
                CheckEqual("field default install tag", "latest", fresh.InstallTag);
                CheckEqual("field default registry is empty", "", fresh.NpmRegistry);
                CheckEqual("field default proxy is empty", "", fresh.Proxy);
                Check("field default network access is off", !fresh.NetworkAccess);
                CheckEqual("field default language", "auto", fresh.Language);
                Check("field default admin autostart is off", !fresh.AutostartAdmin);

                string ini = Path.Combine(temp, "pi-web-tray.ini");
                Check("default ini is written on first run", File.Exists(ini));

                CheckEqual("default port", 30141, config.Port);
                Check("default auto install is on", config.AutoInstall);
                Check("default install Pi is off", !config.InstallPi);
                Check("default auto restart is off", !config.AutoRestart);
                Check("default auto update check is off", !config.AutoCheckUpdates);
                CheckEqual("default install tag", "latest", config.InstallTag);
                CheckEqual("default registry is empty", "", config.NpmRegistry);
                CheckEqual("default proxy is empty", "", config.Proxy);
                Check("default network access is off", !config.NetworkAccess);
                CheckEqual("default language", "auto", config.Language);
                Check("default admin autostart is off", !config.AutostartAdmin);
                CheckEqual("default node path is empty", "", config.NodePath ?? "");

                string content = File.ReadAllText(ini);
                Check("ini documents the port", content.Contains("Port=30141"));
                Check("ini documents auto install", content.Contains("AutoInstall=1"));
                Check("ini documents install Pi", content.Contains("InstallPi=0"));
                Check("ini documents auto restart", content.Contains("AutoRestart=0"));
                Check("ini documents update checks", content.Contains("AutoCheckUpdates=0"));
                Check("ini documents the install tag", content.Contains("InstallTag=latest"));
                Check("ini documents npm registry", content.Contains("NpmRegistry="));
                Check("ini documents proxy", content.Contains("Proxy="));
                Check("ini documents network access", content.Contains("NetworkAccess=0"));
                Check("ini documents node path", content.Contains("NodePath="));
                Check("ini documents the admin autostart", content.Contains("AutostartAdmin=0"));
                Check("ini documents the language", content.Contains("Language=auto"));
                CheckEqual("ini documents exactly the 12 documented keys", 12, CountIniKeys(content));
            }
            finally
            {
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_HOME", originalHome);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", originalInstance);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_PORT", originalPort);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_LANG", originalLang);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_PORTABLE", originalPortable);
                try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch (Exception) { }
            }
        }

        private static int CountIniKeys(string content)
        {
            int count = 0;
            foreach (string rawLine in content.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line[0] == ';' || line[0] == '#') continue;
                if (line.IndexOf('=') > 0) count++;
            }
            return count;
        }
    }
}
