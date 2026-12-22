using System;
using System.Diagnostics;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PiWebTray
{
    [TestClass]
    public sealed class ProcessAliveTests
    {
        [TestMethod]
        public void ProcessAliveTracksLiveAndExitedChildren()
        {
            Assert.IsTrue(Sys.ProcessAlive(Sys.CurrentProcessId));
            Assert.IsFalse(Sys.ProcessAlive(0));
            Assert.IsFalse(Sys.ProcessAlive(-1));
            Assert.IsFalse(Sys.ProcessAlive(int.MaxValue));

            string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            Assert.IsTrue(File.Exists(cmd), "cmd.exe must exist for the process check test.");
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
                    Assert.IsTrue(Sys.ProcessAlive(child.Id));
                    try { child.Kill(); } catch (Exception) { }
                    Assert.IsTrue(child.WaitForExit(5000), "The test child must exit after Kill.");
                    Assert.IsFalse(Sys.ProcessAlive(child.Id));
                }
                finally
                {
                    try { if (!child.HasExited) child.Kill(); } catch (Exception) { }
                }
            }
        }
    }
}
