// Pi Web Tray — probe regression tests (findings L3, L10)
//
// L3: a failed Node.js observation must stay unknown (null) and never feed the
// missing-sample debounce; only genuinely completed empty scans confirm removal,
// over the existing two samples. L10: the package.json version reader must be a
// structure-aware scan of the root object's string properties, ignoring nested
// objects/arrays, escaped string contents, malformed JSON and missing files.
// Every case is deterministic (no timing races, sleeps or network calls) and the
// file-based cases use a fresh temp directory that is removed afterwards.
//
// Output is English on purpose: it is developer-facing, not part of the localised UI.

using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PiWebTray
{
    [TestClass]
    public sealed class ProbeRegressionTests
    {
        private static string FreshRoot(string tag)
        {
            string dir = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-probe-" + tag + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void Cleanup(string root)
        {
            try { Directory.Delete(root, true); } catch (Exception) { }
        }

        // ---------------------------------------------------------------- L3

        [TestMethod]
        public void NullObservationNeverEstablishesBaseline()
        {
            NodePresenceState state = new NodePresenceState();
            Assert.IsFalse(state.Update(null), "a failed observation must be a no-op");
            Assert.IsFalse(state.Known, "failed observations must not establish a baseline");
            Assert.IsFalse(state.Present);
            Assert.IsFalse(state.Update(null));
            Assert.IsFalse(state.Known);
        }

        [TestMethod]
        public void NullObservationsNeverConfirmMissingNode()
        {
            NodePresenceState state = new NodePresenceState();
            Assert.IsFalse(state.Update("node|1|2"));
            Assert.IsTrue(state.Present);
            for (int i = 0; i < 5; i++)
            {
                Assert.IsFalse(state.Update(null), "a failed observation must not raise a change event");
                Assert.IsTrue(state.Present, "failed observations must never confirm Node missing");
                Assert.IsTrue(state.Known);
            }
        }

        [TestMethod]
        public void FailedObservationDoesNotCountTowardMissingDebounce()
        {
            NodePresenceState state = new NodePresenceState();
            state.Update("node|1|2");
            Assert.IsFalse(state.Update(""), "the first completed empty scan is only a debounce step");
            Assert.IsFalse(state.Update(null), "a failed observation between scans is a no-op");
            Assert.IsTrue(state.Present);
            Assert.IsTrue(state.Update(""), "two genuine empty scans still confirm removal");
            Assert.IsFalse(state.Present);
        }

        [TestMethod]
        public void CompletedEmptyScansKeepTwoSampleRemovalDebounce()
        {
            NodePresenceState state = new NodePresenceState();
            Assert.IsFalse(state.Update("node|1|2"), "the first sample establishes the baseline silently");
            Assert.IsFalse(state.Update(""), "one empty scan must not confirm removal");
            Assert.IsTrue(state.Present);
            Assert.IsTrue(state.Update(""), "the second consecutive empty scan confirms removal");
            Assert.IsFalse(state.Present);
            Assert.IsFalse(state.Update(""), "staying missing is quiet");
            Assert.IsTrue(state.Update("node|9|9"), "recovery is an event");
            Assert.IsTrue(state.Present);
        }

        [TestMethod]
        public void RecoveryBeforeSecondEmptyScanResetsDebounce()
        {
            NodePresenceState state = new NodePresenceState();
            state.Update("node|1|2");
            Assert.IsFalse(state.Update(""));
            Assert.IsFalse(state.Update("node|1|2"), "returning before confirmation is quiet");
            Assert.IsFalse(state.Update(""), "the debounce restarts after a present scan");
            Assert.IsTrue(state.Present);
            Assert.IsTrue(state.Update(""));
        }

        [TestMethod]
        public void FirstCompletedEmptyScanIsASilentMissingBaseline()
        {
            NodePresenceState state = new NodePresenceState();
            Assert.IsFalse(state.Update(""));
            Assert.IsTrue(state.Known);
            Assert.IsFalse(state.Present);
            Assert.IsFalse(state.Update(null), "a failed observation must not change the baseline");
            Assert.IsFalse(state.Present);
            Assert.IsTrue(state.Update("node|1|2"));
        }

        [TestMethod]
        public void NullObservationAfterConfirmedMissingStaysQuiet()
        {
            NodePresenceState state = new NodePresenceState();
            state.Update("node|1|2");
            state.Update("");
            Assert.IsTrue(state.Update(""));
            Assert.IsFalse(state.Present);
            Assert.IsFalse(state.Update(null), "a failed observation must not resurrect or re-report");
            Assert.IsFalse(state.Present);
            Assert.IsFalse(state.Update(""));
            Assert.IsTrue(state.Update("node|1|2"));
            Assert.IsTrue(state.Present);
        }

        [TestMethod]
        public void CompletedScanWithMissingConfiguredNodeIsNotNull()
        {
            string root = FreshRoot("l3-scan");
            try
            {
                string node = Path.Combine(root, "node.exe");
                Config config = new Config();
                config.NodePath = node;
                string missing = EnvironmentProbe.NodePresenceSignature(config);
                Assert.IsNotNull(missing,
                    "a completed scan with an absent configured candidate must return a string, not null");

                File.WriteAllBytes(node, new byte[] { 0x4D, 0x5A });
                string installed = EnvironmentProbe.NodePresenceSignature(config);
                Assert.IsNotNull(installed);
                Assert.IsTrue(installed.IndexOf(node, StringComparison.OrdinalIgnoreCase) >= 0,
                    "an existing candidate must still be fingerprinted");
            }
            finally { Cleanup(root); }
        }

        // ---------------------------------------------------------------- L10

        [TestMethod]
        public void RootVersionIsReadFromPackageJsonFile()
        {
            string root = FreshRoot("l10-root");
            try
            {
                string path = Path.Combine(root, "package.json");
                File.WriteAllText(path,
                    "{\n  \"name\": \"@agegr/pi-web\",\n  \"version\": \"0.5.6\"\n}\n");
                Assert.AreEqual("0.5.6", EnvironmentProbe.ReadPackageVersion(path));
            }
            finally { Cleanup(root); }
        }

        [TestMethod]
        public void MissingPackageJsonFileYieldsEmptyVersion()
        {
            string root = FreshRoot("l10-missing");
            try
            {
                Assert.AreEqual("",
                    EnvironmentProbe.ReadPackageVersion(Path.Combine(root, "absent.json")));
                Assert.AreEqual("", EnvironmentProbe.ReadPackageVersion(null));
            }
            finally { Cleanup(root); }
        }

        [TestMethod]
        public void MalformedPackageJsonFileYieldsEmptyVersion()
        {
            string root = FreshRoot("l10-malformed");
            try
            {
                string path = Path.Combine(root, "package.json");
                File.WriteAllText(path, "{\"version\": \"1.0.0\"");
                Assert.AreEqual("", EnvironmentProbe.ReadPackageVersion(path),
                    "a truncated package.json must not produce a version");
            }
            finally { Cleanup(root); }
        }

        [TestMethod]
        public void NestedVersionBeforeRootVersionIsIgnored()
        {
            string root = FreshRoot("l10-nested");
            try
            {
                string path = Path.Combine(root, "package.json");
                File.WriteAllText(path,
                    "{\"dependencies\":{\"left-pad\":{\"version\":\"9.9.9\"}},\"version\":\"1.2.3\"}");
                Assert.AreEqual("1.2.3", EnvironmentProbe.ReadPackageVersion(path),
                    "a nested version must not impersonate the root version");
                Assert.AreEqual("1.2.3", EnvironmentProbe.ParseTopLevelVersion(
                    "{\"workspaces\":[{\"version\":\"9.9.9\"}],\"version\":\"1.2.3\"}"),
                    "a version inside a nested array object must be ignored too");
            }
            finally { Cleanup(root); }
        }

        [TestMethod]
        public void NestedVersionWithoutRootVersionYieldsEmpty()
        {
            Assert.AreEqual("", EnvironmentProbe.ParseTopLevelVersion(
                "{\"dependencies\":{\"pkg\":{\"version\":\"9.9.9\"}}}"));
        }

        [TestMethod]
        public void EscapedVersionLikeTextInsideStringIsIgnored()
        {
            Assert.AreEqual("1.2.3", EnvironmentProbe.ParseTopLevelVersion(
                "{\"description\":\"fake \\\"version\\\": \\\"9.9.9\\\"\",\"version\":\"1.2.3\"}"),
                "escaped version-like text inside a string value is content, not a property");
            Assert.AreEqual("", EnvironmentProbe.ParseTopLevelVersion(
                "{\"description\":\"fake \\\"version\\\": \\\"9.9.9\\\"\"}"),
                "escaped version-like text alone must not produce a version");
        }

        [TestMethod]
        public void EscapesInsideRootVersionAreDecoded()
        {
            Assert.AreEqual("1.0\"beta", EnvironmentProbe.ParseTopLevelVersion(
                "{\"version\":\"1.0\\\"beta\"}"),
                "an escaped quote inside the version must be decoded, not truncate the value");
            Assert.AreEqual("1.0.0", EnvironmentProbe.ParseTopLevelVersion(
                "{\"version\":\"1.0.\\u0030\"}"),
                "unicode escapes in the version must be decoded");
        }

        [TestMethod]
        public void BracesInsideNestedStringsDoNotBreakScanning()
        {
            Assert.AreEqual("1.2.3", EnvironmentProbe.ParseTopLevelVersion(
                "{\"meta\":{\"note\":\"} { \\\"version\\\": \\\"9.9.9\\\"\"},\"version\":\"1.2.3\"}"));
        }

        [TestMethod]
        public void MissingRootVersionYieldsEmpty()
        {
            Assert.AreEqual("", EnvironmentProbe.ParseTopLevelVersion("{\"name\":\"x\"}"));
            Assert.AreEqual("", EnvironmentProbe.ParseTopLevelVersion("{}"));
        }

        [TestMethod]
        public void MalformedJsonYieldsEmpty()
        {
            string[] cases = new string[]
            {
                null,
                "",
                "not json",
                "{\"version\":\"1.0.0\"",
                "{\"version\":}",
                "{\"version\":\"1.0.0\",}",
                "{\"version\":\"1.0.0\",\"broken\":}",
                "{\"version\":\"unterminated}",
                "{\"version\":\"1.0.0\" \"x\":\"y\"}",
                "[{\"version\":\"1.0.0\"}]",
                "{\"version\":123}",
                "{\"version\":\"bad\\qescape\"}",
                "{\"meta\":{\"a\":[1,2},\"version\":\"1.0.0\"}"
            };
            foreach (string text in cases)
            {
                Assert.AreEqual("", EnvironmentProbe.ParseTopLevelVersion(text),
                    "malformed input must yield no version: " + (text ?? "<null>"));
            }
        }
    }
}
