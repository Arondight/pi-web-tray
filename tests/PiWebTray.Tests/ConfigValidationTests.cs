using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PiWebTray
{

    [TestClass]
    public sealed class ConfigValidationTests
    {
        private sealed class EnvironmentScope : IDisposable
        {
            private readonly Dictionary<string, string> originals = new Dictionary<string, string>();

            internal EnvironmentScope(string home)
            {
                foreach (string key in new[]
                {
                "PI_WEB_TRAY_HOME", "PI_WEB_TRAY_INSTANCE", "PI_WEB_TRAY_PORT",
                "PI_WEB_TRAY_LANG", "PI_WEB_TRAY_PORTABLE"
            })
                {
                    originals[key] = Environment.GetEnvironmentVariable(key);
                }
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_HOME", home);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", null);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_PORT", null);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_LANG", "en");
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_PORTABLE", null);
            }

            internal void Set(string key, string value)
            {
                Environment.SetEnvironmentVariable(key, value);
            }

            public void Dispose()
            {
                foreach (var pair in originals)
                    Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            }
        }

        private static string TempDir(string name)
        {
            string dir = Path.Combine(Path.GetTempPath(), "PiWebTrayTests", name + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void DeleteTree(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        private static ProbeResult CompleteProbe()
        {
            return new ProbeResult
            {
                NodeFound = true,
                NodeRunnable = true,
                NodeVersion = ProbeResult.NodeMinimum,
                NpmFound = true,
                PiWebFound = true,
                PiCliFound = true,
                PiCliRequired = false,
                PiWebVersion = "1.2.3-beta.2"
            };
        }

        [TestMethod]
        public void InvalidValuesAreVisibleAndBlockReadyAndInstall()
        {
            string dir = TempDir("config-invalid");
            try
            {
                using (var env = new EnvironmentScope(dir))
                {
                    env.Set("PI_WEB_TRAY_PORT", "30141junk");
                    env.Set("PI_WEB_TRAY_PORTABLE", "perhaps");
                    File.WriteAllText(Path.Combine(dir, "pi-web-tray.ini"),
                        "Port=65536\nAutoInstall=maybe\nInstallPi=2\nAutoRestart=on\n" +
                        "AutoCheckUpdates=perhaps\nInstallTag=1.2.3 --force\n" +
                        "NetworkAccess=maybe\nAutostartAdmin=maybe\n");
                    Config config = Config.Load(true);
                    Assert.AreEqual(10, config.Issues.Count, string.Join("; ", config.Issues));
                    Assert.AreEqual(30141, config.Port);
                    Assert.IsFalse(config.PortFromEnvironment);
                    Assert.IsFalse(config.AutoInstall);
                    Assert.IsFalse(config.InstallPi);
                    Assert.IsFalse(config.AutoRestart);
                    Assert.IsFalse(config.AutoCheckUpdates);
                    Assert.IsFalse(config.NetworkAccess);
                    Assert.IsFalse(config.AutostartAdmin);
                    Assert.AreEqual(config.DataDir, config.OutputDir,
                        "Invalid portable input must fail closed to the per-user data directory.");
                    Assert.AreEqual("1.2.3 --force", config.InstallTag);
                    StringAssert.Contains(config.ValidationSummary(), "InstallTag=1.2.3 --force");
                    StringAssert.Contains(config.ValidationSummary(), "PI_WEB_TRAY_PORT=30141junk");

                    ProbeResult probe = CompleteProbe();
                    EnvironmentProbe.ApplyInstallTag(probe, config);
                    Assert.IsFalse(probe.Ready);
                    Assert.IsTrue(probe.NeedsDeps);
                    Assert.IsFalse(probe.PiWebVersionMismatch);
                    StringAssert.Contains(probe.Summary(), "InstallTag");
                    Assert.IsFalse(Installer.NeedsPiWebVersionInstall(probe, config));

                    var error = Assert.ThrowsExactly<InvalidOperationException>(
                        () => Installer.StepsToInstall(probe, config, false));
                    StringAssert.Contains(error.Message, "InstallTag");
                    Assert.IsFalse(error.Message.IndexOf("@agegr/pi-web@latest", StringComparison.Ordinal) >= 0);

                    InstallResult result = Installer.Install(config, probe, false, null);
                    Assert.IsFalse(result.Success);
                    StringAssert.Contains(result.Message, "InstallTag");
                    Assert.IsFalse(File.Exists(Installer.PendingMarker(config)),
                        "Invalid configuration must not create install.pending.");
                }
            }
            finally { DeleteTree(dir); }
        }

        [TestMethod]
        public void LaterValidDuplicateKeysClearEarlierIssues()
        {
            string dir = TempDir("config-valid-duplicate");
            try
            {
                using (var env = new EnvironmentScope(dir))
                {
                    env.Set("PI_WEB_TRAY_PORT", "31001");
                    File.WriteAllText(Path.Combine(dir, "pi-web-tray.ini"),
                        "Port=0\nPort=31000\nAutoInstall=maybe\nAutoInstall=yes\n" +
                        "InstallPi=2\nInstallPi=0\nAutoRestart=on\nAutoRestart=no\n" +
                        "AutoCheckUpdates=perhaps\nAutoCheckUpdates=false\n" +
                        "InstallTag=bad;tag\nInstallTag=1.2.3-beta.2\n" +
                        "NetworkAccess=maybe\nNetworkAccess=no\nAutostartAdmin=maybe\nAutostartAdmin=0\n");
                    Config config = Config.Load(true);
                    Assert.AreEqual(0, config.Issues.Count, config.ValidationSummary());
                    Assert.AreEqual(31000, config.ConfiguredPort);
                    Assert.AreEqual(31001, config.Port);
                    Assert.IsTrue(config.PortFromEnvironment);
                    Assert.IsTrue(config.AutoInstall);
                    Assert.IsFalse(config.InstallPi);
                    Assert.IsFalse(config.AutoRestart);
                    Assert.IsFalse(config.AutoCheckUpdates);
                    Assert.IsFalse(config.NetworkAccess);
                    Assert.IsFalse(config.AutostartAdmin);
                    Assert.AreEqual("1.2.3-beta.2", config.InstallTag);

                    ProbeResult probe = CompleteProbe();
                    EnvironmentProbe.ApplyInstallTag(probe, config);
                    Assert.IsTrue(probe.Ready, probe.Summary());
                    Assert.IsFalse(probe.NeedsDeps);
                    Assert.AreEqual(0, Installer.StepsToInstall(probe, config, false).Count);
                }
            }
            finally { DeleteTree(dir); }
        }

        [TestMethod]
        public void SetValueClearsInvalidIniIssueAndUnblocksConfiguration()
        {
            string dir = TempDir("config-setvalue-issue");
            try
            {
                using (var env = new EnvironmentScope(dir))
                {
                    File.WriteAllText(Path.Combine(dir, "pi-web-tray.ini"),
                        "NetworkAccess=maybe\nAutostartAdmin=maybe\n");
                    Config config = Config.Load(true);
                    Assert.AreEqual(2, config.Issues.Count, config.ValidationSummary());
                    StringAssert.Contains(Installer.ConfigurationIssue(config), "NetworkAccess");
                    ProbeResult probe = CompleteProbe();
                    EnvironmentProbe.ApplyInstallTag(probe, config);
                    Assert.IsFalse(probe.Ready);
                    StringAssert.Contains(probe.ConfigurationIssue, "NetworkAccess");

                    Assert.IsTrue(config.SetValue("NetworkAccess", "1"));
                    config.NetworkAccess = true;
                    Assert.IsTrue(config.NetworkAccess);
                    Assert.IsFalse(Installer.ConfigurationIssue(config).Contains("NetworkAccess"));
                    StringAssert.Contains(Installer.ConfigurationIssue(config), "AutostartAdmin");

                    Assert.IsTrue(config.SetValue("AutostartAdmin", "0"));
                    Assert.AreEqual(0, config.Issues.Count, config.ValidationSummary());
                    Assert.AreEqual("", Installer.ConfigurationIssue(config));
                    probe.PiCliRequired = config.InstallPi;
                    EnvironmentProbe.ApplyInstallTag(probe, config);
                    Assert.IsTrue(probe.Ready, probe.Summary());
                    Assert.AreEqual("", probe.ConfigurationIssue);

                    // Re-loading the saved ini must also see clean values.
                    Config reloaded = Config.Load(true);
                    Assert.AreEqual(0, reloaded.Issues.Count, reloaded.ValidationSummary());
                    Assert.IsTrue(reloaded.NetworkAccess);
                    Assert.IsFalse(reloaded.AutostartAdmin);
                }
            }
            finally { DeleteTree(dir); }
        }

        [TestMethod]
        public void ManuallyConstructedInvalidTagCannotResolveToLatest()
        {
            Assert.IsNull(Installer.SafeTag("1.2.3 --force"));
            var config = new Config { InstallTag = "1.2.3 --force", Port = 30141 };
            ProbeResult probe = CompleteProbe();
            var error = Assert.ThrowsExactly<InvalidOperationException>(
                () => Installer.StepsToInstall(probe, config, false));
            StringAssert.Contains(error.Message, "InstallTag");
            Assert.IsFalse(error.Message.IndexOf("@agegr/pi-web@latest", StringComparison.Ordinal) >= 0);
        }
    }
}
