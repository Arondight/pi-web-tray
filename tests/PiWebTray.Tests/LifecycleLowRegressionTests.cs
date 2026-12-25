// Pi Web Tray — low-level lifecycle regression tests (L5, L6, L8)
//
// L5: the bounded stop/exit waits keep their budget under a monotonic deadline.
// L6: tracked-listener ancestry validates creation times at every live hop,
//     including the tracked root, while dead/missing parents keep the snapshot's
//     orphan verdict.
// L8: the stop worker keeps _stopWorkerRunning and StopName until its stop child
//     really exits, even when ProcessRunner's bounded kill attempts failed.
//
// Deterministic by construction: every wait is condition-based with a bounded
// budget. Timing assertions only check the mechanism's guaranteed lower bound
// (a deadline loop cannot exit before its budget while the condition holds) plus
// a generous scheduling upper bound; no assertion depends on a race being won.
// Instance-scoped names are isolated through PI_WEB_TRAY_INSTANCE so a real tray
// on the machine cannot influence the lock/mutex verdicts.

using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PiWebTray
{
    [TestClass]
    public sealed class LifecycleLowRegressionTests
    {
        // ---------- helpers ----------

        private static string IsolateInstance()
        {
            string original = Environment.GetEnvironmentVariable("PI_WEB_TRAY_INSTANCE");
            Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE",
                "lowreg" + Guid.NewGuid().ToString("N").Substring(0, 10));
            return original;
        }

        private static void RestoreInstance(string original)
        {
            Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", original);
        }

        // cmd.exe waits on a ~30 s loopback ping, so the child (and its ping
        // subprocess) stay alive until the test kills them. No external network.
        private static Process StartSleepingChild()
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            psi.Arguments = "/c ping -n 30 127.0.0.1 >nul";
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            return Process.Start(psi);
        }

        private static void KillQuietly(Process process)
        {
            if (process == null) return;
            try { if (!process.HasExited) process.Kill(); } catch (Exception) { }
            try { process.WaitForExit(5000); } catch (Exception) { }
            try { process.Dispose(); } catch (Exception) { }
        }

        private static void KillPid(int pid)
        {
            if (pid <= 0) return;
            try
            {
                using (Process process = Process.GetProcessById(pid))
                {
                    if (!process.HasExited) process.Kill();
                    process.WaitForExit(5000);
                }
            }
            catch (Exception) { }
        }

        private static void KillTreeQuietly(Process root)
        {
            if (root == null) return;
            try { Sys.KillTree(root.Id, Sys.ProcessStartTime(root), root); }
            catch (Exception) { }
            KillQuietly(root);
        }

        // Poll for the exact observable state (a child with the recorded parent),
        // bounded so a failure is reported instead of hanging.
        private static int WaitForChildPid(int parentPid, string imageName, int timeoutMs)
        {
            Stopwatch deadline = Stopwatch.StartNew();
            while (deadline.ElapsedMilliseconds < timeoutMs)
            {
                Process[] candidates = Process.GetProcessesByName(imageName);
                foreach (Process candidate in candidates)
                {
                    int pid = candidate.Id;
                    candidate.Dispose();
                    if (NativeProcess.ParentPid(pid) == parentPid) return pid;
                }
                Thread.Sleep(50);
            }
            return 0;
        }

        private static bool WaitUntil(Func<bool> condition, int timeoutMs)
        {
            Stopwatch deadline = Stopwatch.StartNew();
            while (deadline.ElapsedMilliseconds < timeoutMs)
            {
                if (condition()) return true;
                Thread.Sleep(50);
            }
            return condition();
        }

        private static TrayApp UninitializedTray()
        {
            return (TrayApp)FormatterServices.GetUninitializedObject(typeof(TrayApp));
        }

        private static void SetTrayField(TrayApp tray, string name, object value)
        {
            typeof(TrayApp).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(tray, value);
        }

        private static object GetTrayField(TrayApp tray, string name)
        {
            return typeof(TrayApp).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(tray);
        }

        private static object InvokeTray(TrayApp tray, string name, params object[] args)
        {
            return typeof(TrayApp).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(tray, args);
        }

        private static bool InvokeProgramWait(string name, int timeoutMs)
        {
            return (bool)typeof(Program).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, new object[] { timeoutMs });
        }

        // ---------- L5: monotonic bounded waits ----------

        [TestMethod]
        public void TrayStopWorkerWaitUsesItsFullBudgetWhileTheWorkerRuns()
        {
            TrayApp tray = UninitializedTray();
            SetTrayField(tray, "_stopWorkerRunning", true);
            Stopwatch elapsed = Stopwatch.StartNew();
            InvokeTray(tray, "WaitForStopWorker", 250);
            elapsed.Stop();
            Assert.IsTrue(elapsed.ElapsedMilliseconds >= 250,
                "The wait must not exit before its deadline while the worker runs.");
            Assert.IsTrue(elapsed.ElapsedMilliseconds < 10000,
                "The bounded wait must not stretch far beyond its budget.");

            SetTrayField(tray, "_stopWorkerRunning", false);
            elapsed = Stopwatch.StartNew();
            InvokeTray(tray, "WaitForStopWorker", 30000);
            elapsed.Stop();
            Assert.IsTrue(elapsed.ElapsedMilliseconds < 5000,
                "A finished worker must end the wait immediately.");
        }

        [TestMethod]
        public void ProgramStopWorkerWaitReturnsImmediatelyWhenTheLockIsFree()
        {
            string original = IsolateInstance();
            try
            {
                Assert.IsTrue(OperationLock.IsAvailable(OperationLock.StopName),
                    "The isolated instance must start with a free stop lock.");
                Stopwatch elapsed = Stopwatch.StartNew();
                bool ok = InvokeProgramWait("WaitForStopWorker", 10000);
                elapsed.Stop();
                Assert.IsTrue(ok, "A free stop lock means there is no worker to wait for.");
                Assert.IsTrue(elapsed.ElapsedMilliseconds < 5000,
                    "The free-lock path must not sleep through the budget.");
            }
            finally
            {
                RestoreInstance(original);
            }
        }

        [TestMethod]
        public void ProgramStopWorkerWaitTimesOutWhileTheLockIsHeld()
        {
            string original = IsolateInstance();
            try
            {
                using (OperationLock held = OperationLock.TryAcquire(OperationLock.StopName))
                {
                    Assert.IsNotNull(held, "The test could not acquire the isolated stop lock.");
                    Stopwatch elapsed = Stopwatch.StartNew();
                    bool ok = InvokeProgramWait("WaitForStopWorker", 300);
                    elapsed.Stop();
                    Assert.IsFalse(ok, "A held stop lock must keep the wait running.");
                    Assert.IsTrue(elapsed.ElapsedMilliseconds >= 300,
                        "The wait must use its full budget while the lock is held.");
                    Assert.IsTrue(elapsed.ElapsedMilliseconds < 10000,
                        "The bounded wait must not stretch far beyond its budget.");
                }
                Assert.IsTrue(InvokeProgramWait("WaitForStopWorker", 10000),
                    "Releasing the lock must end the wait.");
            }
            finally
            {
                RestoreInstance(original);
            }
        }

        [TestMethod]
        public void ProgramTrayExitWaitTimesOutWhileTheInstanceMutexIsHeld()
        {
            string original = IsolateInstance();
            try
            {
                // The mutex must be held by another thread: ownership is recursive
                // for the holding thread, and the wait probes from this thread.
                using (OperationLock held =
                    OperationLock.TryAcquireCrossThread(Instance.MutexName))
                {
                    Assert.IsNotNull(held, "The isolated instance mutex must be acquirable.");
                    Stopwatch elapsed = Stopwatch.StartNew();
                    bool ok = InvokeProgramWait("WaitForTrayExit", 300);
                    elapsed.Stop();
                    Assert.IsFalse(ok, "A held instance mutex means the tray has not exited.");
                    Assert.IsTrue(elapsed.ElapsedMilliseconds >= 300,
                        "The wait must use its full budget while the mutex is held.");
                    Assert.IsTrue(elapsed.ElapsedMilliseconds < 10000,
                        "The bounded wait must not stretch far beyond its budget.");
                }
                Assert.IsTrue(InvokeProgramWait("WaitForTrayExit", 10000),
                    "A free instance mutex means the tray exited.");
            }
            finally
            {
                RestoreInstance(original);
            }
        }

        // ---------- L6: creation-time validation at every live ancestry hop ----------

        [TestMethod]
        public void TrackedListenerAcceptsALiveDescendantChain()
        {
            Process root = StartSleepingChild();
            int listenerPid = 0;
            try
            {
                listenerPid = WaitForChildPid(root.Id, "ping", 10000);
                Assert.IsTrue(listenerPid > 0, "The tracked child did not spawn its listener.");
                bool alive;
                int trackedPid;
                TrayApp.CaptureTrackedServer(root, out alive, out trackedPid);
                Assert.IsTrue(alive);
                PortOwnerInfo owner = new PortOwnerInfo
                {
                    Pid = listenerPid,
                    StartTime = Sys.ProcessStartTime(listenerPid)
                };
                Assert.IsTrue(TrayApp.TrackedServiceOwnsListener(owner, alive, trackedPid),
                    "A live parent chain to the tracked root must be accepted.");
            }
            finally
            {
                KillTreeQuietly(root);
            }
        }

        [TestMethod]
        public void TrackedListenerRejectsAnAncestorNewerThanTheListener()
        {
            Process root = StartSleepingChild();
            int listenerPid = 0;
            try
            {
                listenerPid = WaitForChildPid(root.Id, "ping", 10000);
                Assert.IsTrue(listenerPid > 0, "The tracked child did not spawn its listener.");
                bool alive;
                int trackedPid;
                TrayApp.CaptureTrackedServer(root, out alive, out trackedPid);
                DateTime rootStart = Sys.ProcessStartTime(root.Id);
                Assert.IsTrue(rootStart != DateTime.MinValue);

                // PID-reuse signature: the recorded parent slot is occupied by a
                // process created after the listener. The real parent here is older
                // than the real listener, so an older listener start time turns the
                // live root into "newer than the listener" without any race.
                PortOwnerInfo reused = new PortOwnerInfo
                {
                    Pid = listenerPid,
                    StartTime = rootStart.AddHours(-1)
                };
                Assert.IsFalse(TrayApp.TrackedServiceOwnsListener(reused, alive, trackedPid),
                    "A live ancestor newer than the listener must break the chain.");

                PortOwnerInfo genuine = new PortOwnerInfo
                {
                    Pid = listenerPid,
                    StartTime = Sys.ProcessStartTime(listenerPid)
                };
                Assert.IsTrue(TrayApp.TrackedServiceOwnsListener(genuine, alive, trackedPid),
                    "The genuine chain must still be accepted (control).");
            }
            finally
            {
                KillTreeQuietly(root);
            }
        }

        [TestMethod]
        public void TrackedListenerFailsClosedWhenListenerStartIsUnknown()
        {
            Process root = StartSleepingChild();
            int listenerPid = 0;
            try
            {
                listenerPid = WaitForChildPid(root.Id, "ping", 10000);
                Assert.IsTrue(listenerPid > 0, "The tracked child did not spawn its listener.");
                bool alive;
                int trackedPid;
                TrayApp.CaptureTrackedServer(root, out alive, out trackedPid);

                PortOwnerInfo unknown = new PortOwnerInfo { Pid = listenerPid };
                Assert.IsFalse(TrayApp.TrackedServiceOwnsListener(unknown, alive, trackedPid),
                    "An unknown listener creation time cannot validate live ancestors.");

                // The direct snapshot match stays snapshot-only: it never required
                // a live start-time read, before or after this fix.
                Assert.IsTrue(TrayApp.TrackedServiceOwnsListener(
                    new PortOwnerInfo { Pid = trackedPid }, alive, trackedPid));
            }
            finally
            {
                KillTreeQuietly(root);
            }
        }

        [TestMethod]
        public void TrackedListenerKeepsTheOrphanVerdictWhenTheRootDied()
        {
            Process root = StartSleepingChild();
            int listenerPid = 0;
            try
            {
                listenerPid = WaitForChildPid(root.Id, "ping", 10000);
                Assert.IsTrue(listenerPid > 0, "The tracked child did not spawn its listener.");
                bool alive;
                int trackedPid;
                TrayApp.CaptureTrackedServer(root, out alive, out trackedPid);
                DateTime listenerStart = Sys.ProcessStartTime(listenerPid);
                PortOwnerInfo owner = new PortOwnerInfo
                {
                    Pid = listenerPid,
                    StartTime = listenerStart
                };
                Assert.IsTrue(TrayApp.TrackedServiceOwnsListener(owner, alive, trackedPid));

                // Kill only the wrapper; the ping listener keeps running, orphaned.
                try { if (!root.HasExited) root.Kill(); } catch (Exception) { }
                Assert.IsTrue(root.WaitForExit(5000), "The wrapper did not exit.");
                Assert.IsTrue(Sys.ProcessAlive(listenerPid),
                    "The orphaned listener must still run for this test.");

                bool verdict = TrayApp.TrackedServiceOwnsListener(owner, alive, trackedPid);
                if (Sys.ProcessAlive(trackedPid))
                {
                    // The freed PID was reused. Any new occupant was created after
                    // the root died, hence after the listener started, so it is
                    // newer than the listener and must be rejected.
                    Assert.IsFalse(verdict,
                        "A reused root PID must not inherit the snapshot's verdict.");
                }
                else
                {
                    Assert.IsTrue(verdict,
                        "A dead root keeps the snapshot's orphan verdict.");
                }
            }
            finally
            {
                KillPid(listenerPid);
                KillTreeQuietly(root);
            }
        }

        [TestMethod]
        public void TrackedListenerDirectMatchUsesOnlyTheSnapshot()
        {
            Process child = StartSleepingChild();
            try
            {
                bool alive;
                int pid;
                TrayApp.CaptureTrackedServer(child, out alive, out pid);
                Assert.IsTrue(alive);
                DateTime start = Sys.ProcessStartTime(pid);
                KillTreeQuietly(child);

                Assert.IsTrue(TrayApp.TrackedServiceOwnsListener(
                    new PortOwnerInfo { Pid = pid, StartTime = start }, alive, pid),
                    "The direct snapshot match must survive the wrapper's death.");
                Assert.IsTrue(TrayApp.TrackedServiceOwnsListener(
                    new PortOwnerInfo { Pid = pid }, alive, pid),
                    "The direct snapshot match must not require a live start-time read.");
                Assert.IsFalse(TrayApp.TrackedServiceOwnsListener(
                    new PortOwnerInfo { Pid = pid, StartTime = start }, false, pid),
                    "An untracked snapshot must not own anything.");
                Assert.IsFalse(TrayApp.TrackedServiceOwnsListener(
                    new PortOwnerInfo { Pid = pid, StartTime = start }, alive, 0),
                    "A missing tracked PID must not own anything.");
                Assert.IsFalse(TrayApp.TrackedServiceOwnsListener(null, alive, pid),
                    "A missing owner must not own anything.");
            }
            finally
            {
                KillQuietly(child);
            }
        }

        [TestMethod]
        public void LiveAncestorValidationCoversDeadLiveAndReusedIdentity()
        {
            Process child = StartSleepingChild();
            try
            {
                int pid = child.Id;
                DateTime start = Sys.ProcessStartTime(pid);
                Assert.IsTrue(start != DateTime.MinValue);
                Assert.IsTrue(TrayApp.LiveAncestorNotNewerThanListener(pid, start),
                    "Equal creation times are the same process.");
                Assert.IsTrue(TrayApp.LiveAncestorNotNewerThanListener(pid, start.AddSeconds(5)),
                    "An ancestor older than the listener is valid.");
                Assert.IsFalse(TrayApp.LiveAncestorNotNewerThanListener(pid, start.AddSeconds(-5)),
                    "A live ancestor newer than the listener is a reused PID.");
                Assert.IsFalse(TrayApp.LiveAncestorNotNewerThanListener(pid, DateTime.MinValue),
                    "An unknown listener creation time fails closed for a live ancestor.");

                KillTreeQuietly(child);
                Assert.IsTrue(TrayApp.LiveAncestorNotNewerThanListener(pid, DateTime.MinValue),
                    "A dead ancestor has no live identity to contradict the snapshot.");
            }
            finally
            {
                KillQuietly(child);
            }
        }

        // ---------- L8: stop-worker completion gated on the child's exit ----------

        [TestMethod]
        public void ProcessRunnerReportsAChildThatExitedNormally()
        {
            string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            ProcessResult result = ProcessRunner.Run(cmd, "/c exit 0", null, 15000, null, null);
            Assert.IsTrue(result.Started);
            Assert.IsFalse(result.TimedOut);
            Assert.IsFalse(result.ChildAlive, "A normally exited child is not alive.");
            Assert.AreEqual(0, result.ExitCode);
            Assert.IsTrue(result.Pid > 0);
            Assert.IsTrue(result.StartTime != DateTime.MinValue,
                "The runner must capture the child's creation time for identity-safe waits.");
        }

        [TestMethod]
        public void ProcessRunnerReportsTheChildDeadAfterItsBoundedTimeoutKill()
        {
            string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            ProcessResult result = ProcessRunner.Run(cmd, "/c ping -n 30 127.0.0.1 >nul",
                null, 300, null, null);
            Assert.IsTrue(result.Started);
            Assert.IsTrue(result.TimedOut);
            Assert.IsFalse(result.ChildAlive,
                "The bounded kill terminates the runner's own child; the worker may complete.");
        }

        [TestMethod]
        public void StopChildAliveRequiresTheCapturedCreationIdentity()
        {
            Process child = StartSleepingChild();
            try
            {
                int pid = child.Id;
                DateTime start = Sys.ProcessStartTime(pid);
                Assert.IsTrue(start != DateTime.MinValue);
                Assert.IsTrue(TrayApp.StopChildAlive(pid, start));
                Assert.IsFalse(TrayApp.StopChildAlive(pid, start.AddHours(-1)),
                    "A different creation time means the original child is gone (PID reuse).");
                Assert.IsFalse(TrayApp.StopChildAlive(pid, start.AddHours(1)),
                    "A different creation time means the original child is gone (PID reuse).");
                Assert.IsTrue(TrayApp.StopChildAlive(pid, DateTime.MinValue),
                    "Without a captured identity a live PID fails closed.");
                Assert.IsFalse(TrayApp.StopChildAlive(0, start));

                KillTreeQuietly(child);
                Assert.IsFalse(TrayApp.StopChildAlive(pid, start),
                    "An exited child is gone even before its PID is reused.");
            }
            finally
            {
                KillQuietly(child);
            }
        }

        [TestMethod]
        public void StopWorkerKeepsTheLockWhileTheChildIsAliveAndCompletesOnExit()
        {
            string original = IsolateInstance();
            Process child = StartSleepingChild();
            OperationLock stopLock = null;
            try
            {
                stopLock = OperationLock.TryAcquireCrossThread(OperationLock.StopName);
                Assert.IsNotNull(stopLock, "The isolated stop lock must be acquirable.");
                TrayApp tray = UninitializedTray();
                SetTrayField(tray, "_stopWorkerRunning", true);
                SetTrayField(tray, "_stopWorkerGeneration", 1);
                SetTrayField(tray, "_stopWorkerLock", stopLock);

                int pid = child.Id;
                DateTime start = Sys.ProcessStartTime(pid);
                ProcessResult aliveResult = new ProcessResult
                {
                    Started = true,
                    TimedOut = true,
                    ChildAlive = true,
                    Pid = pid,
                    StartTime = start
                };
                InvokeTray(tray, "FinishStopWorker", 1, stopLock, aliveResult);

                Assert.IsTrue((bool)GetTrayField(tray, "_stopWorkerRunning"),
                    "A live stop child must keep the worker flag set.");
                Assert.IsFalse(OperationLock.IsAvailable(OperationLock.StopName),
                    "A live stop child must keep StopName held.");
                Assert.AreSame(stopLock, GetTrayField(tray, "_stopWorkerLock"),
                    "The worker's lock must stay published while the child lives.");

                KillTreeQuietly(child);
                Assert.IsTrue(WaitUntil(delegate ()
                    {
                        return !(bool)GetTrayField(tray, "_stopWorkerRunning");
                    }, 10000),
                    "The watcher must complete the worker once the child exits.");
                Assert.IsTrue(OperationLock.IsAvailable(OperationLock.StopName),
                    "The watcher must release StopName after the child's exit.");
                Assert.IsNull(GetTrayField(tray, "_stopWorkerLock"));
            }
            finally
            {
                KillQuietly(child);
                if (stopLock != null) stopLock.Dispose();
                RestoreInstance(original);
            }
        }

        [TestMethod]
        public void StopWorkerCompletesImmediatelyWhenTheChildAlreadyExited()
        {
            string original = IsolateInstance();
            OperationLock stopLock = null;
            try
            {
                stopLock = OperationLock.TryAcquireCrossThread(OperationLock.StopName);
                Assert.IsNotNull(stopLock);
                TrayApp tray = UninitializedTray();
                SetTrayField(tray, "_stopWorkerRunning", true);
                SetTrayField(tray, "_stopWorkerGeneration", 7);
                SetTrayField(tray, "_stopWorkerLock", stopLock);

                InvokeTray(tray, "FinishStopWorker", 7, stopLock,
                    new ProcessResult { Started = true, ChildAlive = false });
                Assert.IsFalse((bool)GetTrayField(tray, "_stopWorkerRunning"),
                    "A dead child must complete the worker without a watcher.");
                Assert.IsNull(GetTrayField(tray, "_stopWorkerLock"));
                Assert.IsTrue(OperationLock.IsAvailable(OperationLock.StopName));
            }
            finally
            {
                if (stopLock != null) stopLock.Dispose();
                RestoreInstance(original);
            }
        }

        [TestMethod]
        public void StopWorkerCompletesWhenTheCliNeverRan()
        {
            string original = IsolateInstance();
            OperationLock stopLock = null;
            try
            {
                stopLock = OperationLock.TryAcquireCrossThread(OperationLock.StopName);
                Assert.IsNotNull(stopLock);
                TrayApp tray = UninitializedTray();
                SetTrayField(tray, "_stopWorkerRunning", true);
                SetTrayField(tray, "_stopWorkerGeneration", 3);
                SetTrayField(tray, "_stopWorkerLock", stopLock);

                // StopWithCli returns null when the CLI could not even be attempted.
                InvokeTray(tray, "FinishStopWorker", 3, stopLock, null);
                Assert.IsFalse((bool)GetTrayField(tray, "_stopWorkerRunning"));
                Assert.IsNull(GetTrayField(tray, "_stopWorkerLock"));
                Assert.IsTrue(OperationLock.IsAvailable(OperationLock.StopName));
            }
            finally
            {
                if (stopLock != null) stopLock.Dispose();
                RestoreInstance(original);
            }
        }

        [TestMethod]
        public void StaleStopWorkerCompletionCannotClearTheCurrentWorker()
        {
            string original = IsolateInstance();
            OperationLock staleLock = null;
            OperationLock currentLock = null;
            try
            {
                staleLock = OperationLock.TryAcquireCrossThread(
                    OperationLock.StopName + ".stale");
                currentLock = OperationLock.TryAcquireCrossThread(OperationLock.StopName);
                Assert.IsNotNull(staleLock);
                Assert.IsNotNull(currentLock);
                TrayApp tray = UninitializedTray();
                SetTrayField(tray, "_stopWorkerRunning", true);
                SetTrayField(tray, "_stopWorkerGeneration", 5);
                SetTrayField(tray, "_stopWorkerLock", currentLock);

                InvokeTray(tray, "CompleteStopWorker", 4, staleLock);
                Assert.IsTrue((bool)GetTrayField(tray, "_stopWorkerRunning"),
                    "A stale generation must not clear the current worker's flag.");
                Assert.AreSame(currentLock, GetTrayField(tray, "_stopWorkerLock"),
                    "A stale completion must not drop the current worker's lock.");
                Assert.IsFalse(OperationLock.IsAvailable(OperationLock.StopName),
                    "The current worker's StopName must stay held.");

                InvokeTray(tray, "CompleteStopWorker", 5, currentLock);
                Assert.IsFalse((bool)GetTrayField(tray, "_stopWorkerRunning"));
                Assert.IsNull(GetTrayField(tray, "_stopWorkerLock"));
                Assert.IsTrue(OperationLock.IsAvailable(OperationLock.StopName));
            }
            finally
            {
                if (staleLock != null) staleLock.Dispose();
                if (currentLock != null) currentLock.Dispose();
                RestoreInstance(original);
            }
        }
    }
}
