using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PiWebTray
{
    [TestClass]
    public sealed class ServiceRegistryTests
    {
        [TestMethod]
        public void NormalizeNpmRegistryAcceptsHttpUrlsAndNormalisesScheme()
        {
            Assert.AreEqual("https://registry.npmjs.org/",
                EnvironmentProbe.NormalizeNpmRegistry("https://registry.npmjs.org/"));
            Assert.AreEqual("http://mirror.example/",
                EnvironmentProbe.NormalizeNpmRegistry(" HTTP://mirror.example/ "));
            Assert.AreEqual("", EnvironmentProbe.NormalizeNpmRegistry(null));
            Assert.AreEqual("", EnvironmentProbe.NormalizeNpmRegistry(""));
            Assert.AreEqual("", EnvironmentProbe.NormalizeNpmRegistry("registry.example.com"));
            Assert.AreEqual("", EnvironmentProbe.NormalizeNpmRegistry("ftp://registry.example.com"));
            Assert.AreEqual("", EnvironmentProbe.NormalizeNpmRegistry("https://"));
        }

        [TestMethod]
        public void ServiceNpmRegistryPrefersConfigThenProbeAndSkipsModernWindows()
        {
            Config config = new Config();
            config.NpmRegistry = "HTTPS://configured.example/";
            ProbeResult probe = new ProbeResult();
            probe.EffectiveNpmRegistry = "https://resolved.example/";

            Assert.AreEqual("https://configured.example/",
                Installer.ServiceNpmRegistry(config, probe, new Version(6, 1)));
            Assert.AreEqual("https://configured.example/",
                Installer.ServiceNpmRegistry(config, probe, new Version(6, 3)));

            config.NpmRegistry = "";
            Assert.AreEqual("https://resolved.example/",
                Installer.ServiceNpmRegistry(config, probe, new Version(6, 1)));

            probe.EffectiveNpmRegistry = "";
            Assert.AreEqual("https://registry.npmjs.org/",
                Installer.ServiceNpmRegistry(config, probe, new Version(6, 1)));

            Assert.AreEqual("",
                Installer.ServiceNpmRegistry(config, probe, new Version(10, 0)));
        }
    }
}
