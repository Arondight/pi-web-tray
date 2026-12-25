using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PiWebTray
{
    [TestClass]
    public sealed class NpmWorkingDirectoryRegressionTests
    {
        [TestMethod]
        public void NpmProbeDoesNotCreateLegacyDataNpmDirectory()
        {
            string temp = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-npm-data-" + Guid.NewGuid().ToString("N"));
            string originalHome = Environment.GetEnvironmentVariable("PI_WEB_TRAY_HOME");
            string originalInstance = Environment.GetEnvironmentVariable("PI_WEB_TRAY_INSTANCE");
            try
            {
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_HOME", temp);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE",
                    "Npm" + Guid.NewGuid().ToString("N").Substring(0, 8));
                string legacy = Path.Combine(TrayState.Folder, "npm");

                EnvironmentProbe.NpmWorkingDirectory();

                Assert.IsFalse(Directory.Exists(legacy),
                    "The npm probe must not recreate the legacy data-directory npm folder.");
            }
            finally
            {
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_HOME", originalHome);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", originalInstance);
                try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch (Exception) { }
            }
        }
    }
}
