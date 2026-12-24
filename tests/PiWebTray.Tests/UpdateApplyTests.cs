using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PiWebTray
{

    [TestClass]
    public sealed class UpdateApplyTests
    {
        [TestMethod]
        public void ProcessSnapshotSurvivesWrapperDisposal()
        {
            string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var psi = new ProcessStartInfo
            {
                FileName = cmd,
                Arguments = "/c ping -n 30 127.0.0.1 >nul",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using (Process child = Process.Start(psi))
            {
                bool alive;
                int pid;
                TrayApp.CaptureTrackedServer(child, out alive, out pid);
                Assert.IsTrue(alive);
                Assert.AreEqual(child.Id, pid);
                Assert.IsTrue(TrayApp.TrackedServiceOwnsListener(
                    new PortOwnerInfo { Pid = pid }, alive, pid));

                try { child.Kill(); } catch (Exception) { }
                child.WaitForExit(5000);
                child.Dispose();
                Assert.IsTrue(TrayApp.TrackedServiceOwnsListener(
                    new PortOwnerInfo { Pid = pid }, alive, pid),
                    "The apply decision must use only the immutable snapshot.");

                TrayApp.CaptureTrackedServer(child, out alive, out pid);
                Assert.IsFalse(alive);
                Assert.AreEqual(0, pid);
            }
            TrayApp.CaptureTrackedServer(null, out bool nullAlive, out int nullPid);
            Assert.IsFalse(nullAlive);
            Assert.AreEqual(0, nullPid);
        }

        [TestMethod]
        public void TrackedListenerRequiresCompleteIdentity()
        {
            Assert.IsFalse(TrayApp.TrackedServiceOwnsListener(
                new PortOwnerInfo { Pid = 1234 }, false, 100));
            Assert.IsFalse(TrayApp.TrackedServiceOwnsListener(
                new PortOwnerInfo { Pid = 0 }, true, 100));
            Assert.IsFalse(TrayApp.TrackedServiceOwnsListener(
                new PortOwnerInfo { Pid = 1234 }, true, 0));
            Assert.IsFalse(TrayApp.TrackedServiceOwnsListener(null, true, 100));
        }

        [TestMethod]
        public void ContinueStartServerDoesNotRunDuringUpdateApply()
        {
            var tray = (TrayApp)FormatterServices.GetUninitializedObject(typeof(TrayApp));
            Process sentinel = Process.GetCurrentProcess();
            typeof(TrayApp).GetField("_updateStage", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(tray, UpdateStage.Applying);
            typeof(TrayApp).GetField("_server", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(tray, sentinel);

            typeof(TrayApp).GetMethod("ContinueStartServer", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(tray, new object[] { null, false });

            Assert.AreSame(sentinel, typeof(TrayApp).GetField("_server",
                BindingFlags.Instance | BindingFlags.NonPublic).GetValue(tray));
        }
    }
}
