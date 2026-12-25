using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PiWebTray
{
    [TestClass]
    public sealed class LifecycleIdentityEdgeTests
    {
        [TestMethod]
        public void DirectTrackedRootRejectsLivePidReuse()
        {
            Process root = StartSleepingChild();
            try
            {
                bool alive;
                int trackedPid;
                TrayApp.CaptureTrackedServer(root, out alive, out trackedPid);
                Assert.IsTrue(alive);
                DateTime rootStart = Sys.ProcessStartTime(trackedPid);
                Assert.IsTrue(rootStart != DateTime.MinValue);

                Assert.IsTrue(TrayApp.TrackedServiceOwnsListener(
                    new PortOwnerInfo { Pid = trackedPid, StartTime = rootStart }, alive, trackedPid),
                    "The live tracked root itself remains valid.");
                Assert.IsFalse(TrayApp.TrackedServiceOwnsListener(
                    new PortOwnerInfo { Pid = trackedPid, StartTime = rootStart.AddHours(-1) },
                    alive, trackedPid),
                    "A live direct root created after the listener is a reused PID.");
            }
            finally
            {
                KillTreeQuietly(root);
            }
        }

        [TestMethod]
        public void StopWorkerWithUnknownLiveChildIdentityKeepsItsLock()
        {
            string original = Environment.GetEnvironmentVariable("PI_WEB_TRAY_INSTANCE");
            OperationLock stopLock = null;
            try
            {
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE",
                    "lowedge" + Guid.NewGuid().ToString("N").Substring(0, 10));
                stopLock = OperationLock.TryAcquireCrossThread(OperationLock.StopName);
                Assert.IsNotNull(stopLock);
                TrayApp tray = (TrayApp)FormatterServices.GetUninitializedObject(typeof(TrayApp));
                SetTrayField(tray, "_stopWorkerRunning", true);
                SetTrayField(tray, "_stopWorkerGeneration", 1);
                SetTrayField(tray, "_stopWorkerLock", stopLock);

                InvokeTray(tray, "FinishStopWorker", 1, stopLock,
                    new ProcessResult { Started = true, ChildAlive = true });

                Assert.IsTrue((bool)GetTrayField(tray, "_stopWorkerRunning"),
                    "An unreadable live child must not complete the stop worker.");
                Assert.AreSame(stopLock, GetTrayField(tray, "_stopWorkerLock"));
                Assert.IsFalse(OperationLock.IsAvailable(OperationLock.StopName),
                    "An unknown live child identity must not release StopName.");
            }
            finally
            {
                if (stopLock != null) stopLock.Dispose();
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", original);
            }
        }

        private static Process StartSleepingChild()
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            psi.Arguments = "/c ping -n 30 127.0.0.1 >nul";
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            return Process.Start(psi);
        }

        private static void KillTreeQuietly(Process root)
        {
            if (root == null) return;
            try { Sys.KillTree(root.Id, Sys.ProcessStartTime(root), root); } catch (Exception) { }
            try { if (!root.HasExited) root.Kill(); } catch (Exception) { }
            try { root.WaitForExit(5000); } catch (Exception) { }
            try { root.Dispose(); } catch (Exception) { }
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

        private static void InvokeTray(TrayApp tray, string name, params object[] args)
        {
            typeof(TrayApp).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(tray, args);
        }
    }
}
