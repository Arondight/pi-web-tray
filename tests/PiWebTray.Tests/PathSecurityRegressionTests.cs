// Pi Web Tray — path-security regression tests (findings M4, M7, M8)
//
// These cover the handle-relative log rotation (M4), the handle-relative recursive
// delete (M7) and the remote/device autostart-audit guards (M8). Every substitution
// test uses a deterministic callback or share scenario (no timing races, sleeps or
// network calls) and a protected outside target that must survive. The substitution
// tests fail on the previous path-based implementations, which re-resolved a path at
// operation time and could be redirected into the protected target.
//
// Output is English on purpose: it is developer-facing, not part of the localised UI.

using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PiWebTray
{
    [TestClass]
    public sealed class PathSecurityRegressionTests
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateHardLinkW(string link, string target, IntPtr sa);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool DefineDosDeviceW(uint flags, string device, string target);

        private const uint DddRemoveDefinition = 0x00000002;
        private const uint DddExactMatchOnRemove = 0x00000004;

        private static string FreshRoot(string tag)
        {
            string dir = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-pathsec-" + tag + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void Cleanup(string root)
        {
            try { PathSafety.DeleteTreeSafe(root); } catch (Exception) { }
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
        }

        private static char FreeDriveLetter()
        {
            for (char c = 'Z'; c >= 'D'; c--)
            {
                try { if (!Directory.Exists(c + ":\\")) return c; }
                catch (Exception) { }
            }
            return '\0';
        }

        // ---------------------------------------------------------------- M4

        [TestMethod]
        public void RotateReplacesStaleBackupThroughParentHandle()
        {
            string root = FreshRoot("m4-replace");
            try
            {
                string log = Path.Combine(root, "server.log");
                File.WriteAllText(log, "new-content");
                File.WriteAllText(log + ".1", "stale-backup");
                Assert.IsTrue(LogHost.Rotate(log), "rotation must succeed");
                Assert.IsFalse(File.Exists(log), "source must be renamed away");
                Assert.AreEqual("new-content", File.ReadAllText(log + ".1"),
                    "ReplaceIfExists must replace the stale backup with the source content");
            }
            finally { Cleanup(root); }
        }

        [TestMethod]
        public void RotateRefusesHardLinkedSource()
        {
            string root = FreshRoot("m4-hardlink");
            try
            {
                string target = Path.Combine(root, "target.log");
                File.WriteAllText(target, "protected");
                string link = Path.Combine(root, "link.log");
                if (!CreateHardLinkW(link, target, IntPtr.Zero))
                    Assert.Inconclusive("Hard links are unavailable on this volume.");
                Assert.IsFalse(LogHost.Rotate(link), "a hard-linked source must be refused");
                Assert.IsFalse(File.Exists(link + ".1"), "no backup may be created");
                Assert.AreEqual("protected", File.ReadAllText(target),
                    "the hard-link target must be untouched");
            }
            finally { Cleanup(root); }
        }

        [TestMethod]
        public void RotateRefusesJunctionSource()
        {
            string root = FreshRoot("m4-junction");
            try
            {
                string target = Path.Combine(root, "target");
                Directory.CreateDirectory(target);
                string log = Path.Combine(target, "reparse.log");
                File.WriteAllText(log, "protected");
                string junction = Path.Combine(root, "junction");
                if (!SelfTest.CreateJunction(junction, target))
                    Assert.Inconclusive("Junctions are unavailable on this volume.");
                try
                {
                    Assert.IsFalse(LogHost.Rotate(Path.Combine(junction, "reparse.log")),
                        "a source reached through a junction must be refused");
                    Assert.IsFalse(File.Exists(log + ".1"), "no backup may be created in the target");
                    Assert.AreEqual("protected", File.ReadAllText(log),
                        "the junction target must be untouched");
                }
                finally { try { Directory.Delete(junction, false); } catch (Exception) { } }
            }
            finally { Cleanup(root); }
        }

        // The previous implementation passed an absolute \??\ destination to
        // NtSetInformationFile, so the kernel re-resolved the parent spelling at rename
        // time. Redefining the subst drive the log is opened through redirected the
        // backup into the protected target. The handle-relative destination stays bound
        // to the verified parent, so the backup lands in the original directory.
        [TestMethod]
        public void RotateParentSpellingSubstitutionCannotRedirectBackup()
        {
            char letter = FreeDriveLetter();
            if (letter == '\0') Assert.Inconclusive("No free drive letter for the subst test.");
            string root = FreshRoot("m4-swap");
            string device = letter + ":";
            bool mapped = false;
            try
            {
                string real = Path.Combine(root, "real");
                string logs = Path.Combine(real, "logs");
                Directory.CreateDirectory(logs);
                string log = Path.Combine(logs, "server.log");
                File.WriteAllText(log, "rotate-me");
                string protectedLogs = Path.Combine(root, "protected", "logs");
                Directory.CreateDirectory(protectedLogs);

                mapped = DefineDosDeviceW(0, device, real);
                Assert.IsTrue(mapped, "the subst mapping must be created");
                string aliasLog = Path.Combine(letter + ":\\", "logs", "server.log");

                bool ok = LogHost.Rotate(aliasLog, delegate
                {
                    // Replace the parent spelling after verification, before the rename.
                    DefineDosDeviceW(0, device, Path.Combine(root, "protected"));
                });

                Assert.IsTrue(ok, "rotation must still succeed through the verified parent handle");
                string realBackup = Path.Combine(logs, "server.log.1");
                Assert.IsTrue(File.Exists(realBackup), "the backup must land in the original directory");
                Assert.AreEqual("rotate-me", File.ReadAllText(realBackup));
                Assert.IsFalse(File.Exists(Path.Combine(protectedLogs, "server.log.1")),
                    "the protected target must not receive the redirected backup");
                Assert.IsFalse(File.Exists(log), "the source must be renamed away");
            }
            finally
            {
                if (mapped) DefineDosDeviceW(DddRemoveDefinition | DddExactMatchOnRemove, device, null);
                Cleanup(root);
            }
        }

        // ---------------------------------------------------------------- M7

        [TestMethod]
        public void DeleteTreeSafeRemovesPlainTree()
        {
            string root = FreshRoot("m7-plain");
            try
            {
                string tree = Path.Combine(root, "tree");
                Directory.CreateDirectory(Path.Combine(tree, "sub"));
                File.WriteAllText(Path.Combine(tree, "a.txt"), "a");
                File.WriteAllText(Path.Combine(tree, "sub", "b.txt"), "b");
                Assert.IsTrue(PathSafety.DeleteTreeSafe(tree));
                Assert.IsFalse(Directory.Exists(tree));
            }
            finally { Cleanup(root); }
        }

        [TestMethod]
        public void DeleteTreeSafeMissingFailsClosed()
        {
            string root = FreshRoot("m7-missing");
            try
            {
                Assert.IsFalse(PathSafety.DeleteTreeSafe(Path.Combine(root, "does-not-exist")));
            }
            finally { Cleanup(root); }
        }

        [TestMethod]
        public void DeleteTreeSafeRemoteRootRejectedWithoutQuery()
        {
            // A remote/device root must be rejected before any filesystem query, so this
            // never contacts a server or opens a device namespace.
            Assert.IsFalse(PathSafety.DeleteTreeSafe(@"\\server\share\pi-web-tray"));
            Assert.IsFalse(PathSafety.DeleteTreeSafe(@"\\.\C:\pi-web-tray"));
            Assert.IsFalse(PathSafety.DeleteTreeSafe(@"\\?\GLOBALROOT\Device\pi-web-tray"));
        }

        [TestMethod]
        public void DeleteTreeSafeChildJunctionTargetSurvives()
        {
            string root = FreshRoot("m7-childjunction");
            try
            {
                string target = Path.Combine(root, "target");
                Directory.CreateDirectory(target);
                string precious = Path.Combine(target, "precious.txt");
                File.WriteAllText(precious, "keep");
                string tree = Path.Combine(root, "tree");
                Directory.CreateDirectory(Path.Combine(tree, "sub"));
                File.WriteAllText(Path.Combine(tree, "sub", "c.txt"), "c");
                string junction = Path.Combine(tree, "link");
                if (!SelfTest.CreateJunction(junction, target))
                    Assert.Inconclusive("Junctions are unavailable on this volume.");
                Assert.IsTrue(PathSafety.DeleteTreeSafe(tree));
                Assert.IsFalse(Directory.Exists(tree));
                Assert.IsTrue(File.Exists(precious), "the junction target must survive");
            }
            finally { Cleanup(root); }
        }

        [TestMethod]
        public void DeleteTreeSafeDanglingJunctionRemoved()
        {
            string root = FreshRoot("m7-dangling");
            try
            {
                string tree = Path.Combine(root, "tree");
                Directory.CreateDirectory(tree);
                if (!SelfTest.CreateJunction(Path.Combine(tree, "dlink"),
                    Path.Combine(root, "missing-target")))
                    Assert.Inconclusive("Junctions are unavailable on this volume.");
                Assert.IsTrue(PathSafety.DeleteTreeSafe(tree));
                Assert.IsFalse(Directory.Exists(tree));
            }
            finally { Cleanup(root); }
        }

        [TestMethod]
        public void DeleteTreeSafeRootJunctionTargetSurvives()
        {
            string root = FreshRoot("m7-rootjunction");
            try
            {
                string target = Path.Combine(root, "target");
                Directory.CreateDirectory(target);
                string precious = Path.Combine(target, "precious.txt");
                File.WriteAllText(precious, "keep");
                string link = Path.Combine(root, "rootlink");
                if (!SelfTest.CreateJunction(link, target))
                    Assert.Inconclusive("Junctions are unavailable on this volume.");
                Assert.IsTrue(PathSafety.DeleteTreeSafe(link));
                Assert.IsFalse(Directory.Exists(link), "only the link entry is removed");
                Assert.IsTrue(File.Exists(precious), "the junction target must survive");
            }
            finally { Cleanup(root); }
        }

        [TestMethod]
        public void DeleteTreeSafeUnicodeDeepTree()
        {
            string root = FreshRoot("m7-deep");
            try
            {
                // Iterative post-order must handle a deep Unicode tree without recursion
                // overflow. Names stay within MAX_PATH so the test setup itself is valid.
                string cur = Path.Combine(root, "deep");
                string[] parts = { "\u03b1", "\u65e5", "\u00e9", "d" };
                for (int i = 0; i < 70; i++)
                {
                    cur = Path.Combine(cur, parts[i % parts.Length]);
                    Directory.CreateDirectory(cur);
                }
                File.WriteAllText(Path.Combine(cur, "leaf.txt"), "deep");
                string deep = Path.Combine(root, "deep");
                Assert.IsTrue(PathSafety.DeleteTreeSafe(deep));
                Assert.IsFalse(Directory.Exists(deep));
            }
            finally { Cleanup(root); }
        }

        [TestMethod]
        public void DeleteTreeSafeLockedEntryFailsThenRetries()
        {
            string root = FreshRoot("m7-locked");
            try
            {
                string tree = Path.Combine(root, "tree");
                Directory.CreateDirectory(tree);
                string held = Path.Combine(tree, "held.txt");
                File.WriteAllText(held, "held");
                using (FileStream lockStream = new FileStream(held, FileMode.Open,
                    FileAccess.Read, FileShare.None))
                {
                    Assert.IsFalse(PathSafety.DeleteTreeSafe(tree),
                        "a locked entry must make the pass fail closed");
                    Assert.IsTrue(File.Exists(held), "the locked file must remain");
                }
                Assert.IsTrue(PathSafety.DeleteTreeSafe(tree), "the retry after unlock must succeed");
                Assert.IsFalse(Directory.Exists(tree));
            }
            finally { Cleanup(root); }
        }

        // The previous implementation enumerated and deleted by path, re-resolving the
        // root spelling on every step. Substituting the root for a junction after the
        // root handle is opened made it delete inside the protected target. The walker
        // opens the root once and does everything through that handle, so the protected
        // target survives.
        [TestMethod]
        public void DeleteTreeSafeParentSubstitutionCannotDeleteReplacement()
        {
            string root = FreshRoot("m7-parentswap");
            try
            {
                string tree = Path.Combine(root, "tree");
                Directory.CreateDirectory(tree);
                File.WriteAllText(Path.Combine(tree, "inside.txt"), "inside");
                string protectedDir = Path.Combine(root, "protected");
                Directory.CreateDirectory(protectedDir);
                string precious = Path.Combine(protectedDir, "precious.txt");
                File.WriteAllText(precious, "protected");
                string real = tree + "-real";

                bool ok = PathSafety.DeleteTreeSafe(tree, delegate (string path)
                {
                    if (string.Equals(path, tree, StringComparison.OrdinalIgnoreCase))
                    {
                        Directory.Move(tree, real);
                        SelfTest.CreateJunction(tree, protectedDir);
                    }
                });

                Assert.IsTrue(ok, "the original tree must still be deleted through its handle");
                Assert.IsTrue(File.Exists(precious), "the protected replacement target must survive");
                Assert.IsFalse(Directory.Exists(real), "the original tree must be gone");
                Assert.IsTrue(Directory.Exists(tree), "the planted junction remains (outside the tree)");
                try { Directory.Delete(tree, false); } catch (Exception) { }
            }
            finally { Cleanup(root); }
        }

        // A child directory substituted for a junction after its handle is opened must
        // not redirect the deletion of its contents into the protected target.
        [TestMethod]
        public void DeleteTreeSafeChildSubstitutionCannotDeleteReplacement()
        {
            string root = FreshRoot("m7-childswap");
            try
            {
                string tree = Path.Combine(root, "tree");
                string child = Path.Combine(tree, "sub");
                Directory.CreateDirectory(child);
                File.WriteAllText(Path.Combine(child, "inside.txt"), "inside");
                string protectedDir = Path.Combine(root, "protected");
                Directory.CreateDirectory(protectedDir);
                string precious = Path.Combine(protectedDir, "precious.txt");
                File.WriteAllText(precious, "protected");
                string real = child + "-real";

                bool ok = PathSafety.DeleteTreeSafe(tree, delegate (string path)
                {
                    if (string.Equals(path, child, StringComparison.OrdinalIgnoreCase))
                    {
                        Directory.Move(child, real);
                        SelfTest.CreateJunction(child, protectedDir);
                    }
                });

                Assert.IsTrue(File.Exists(precious), "the protected replacement target must survive");
                Assert.IsFalse(Directory.Exists(real), "the original child must be deleted via its handle");
                Assert.IsFalse(ok, "the junction left in the root makes the pass fail closed");
                try { Directory.Delete(child, false); } catch (Exception) { }
            }
            finally { Cleanup(root); }
        }

        // ---------------------------------------------------------------- M8

        [TestMethod]
        public void ContainsReparsePointRemoteDeviceTrueBeforeAttributes()
        {
            // Remote/device input must be classified unsafe before any file-attribute
            // call, so no UNC share or device namespace is ever queried.
            Assert.IsTrue(PathSafety.ContainsReparsePoint(@"\\server\share\pi-web-tray.exe"));
            Assert.IsTrue(PathSafety.ContainsReparsePoint(@"\\.\C:\pi-web-tray.exe"));
            Assert.IsTrue(PathSafety.ContainsReparsePoint(@"\\?\GLOBALROOT\Device\x"));
            Assert.IsTrue(PathSafety.IsRemoteOrDevice(@"\\server\share\x"));
            Assert.IsTrue(PathSafety.IsRemoteOrDevice(@"\\.\C:\x"));
        }

        [TestMethod]
        public void IsUserWritableInstallRemoteDeviceTrue()
        {
            // The writable check must fail closed for remote/device before Directory.Exists
            // or any ACL query.
            Assert.IsTrue(Autostart.IsUserWritableInstall(@"\\server\share\pi-web-tray.exe"));
            Assert.IsTrue(Autostart.IsUserWritableInstall(@"\\.\C:\pi-web-tray.exe"));
        }

        [TestMethod]
        public void ShouldRepairEmptyRemoteDeviceFalse()
        {
            Assert.IsFalse(Autostart.ShouldRepair(null));
            Assert.IsFalse(Autostart.ShouldRepair(""));
            Assert.IsFalse(Autostart.ShouldRepair(@"\\server\share\pi-web-tray.exe"));
            Assert.IsFalse(Autostart.ShouldRepair(@"\\.\C:\pi-web-tray.exe"));
            Assert.IsFalse(Autostart.ShouldRepair(@"\\?\GLOBALROOT\Device\x"));
        }

        // The audit regression: a remote/device task target is reported user-writable by
        // IsUserWritableInstall (fail closed), but it must never trigger an ACL repair
        // prompt. ShouldRepair is the audit gate that returns false for remote/device.
        [TestMethod]
        public void ShouldRepairRemoteFalseEvenThoughWritableTrue()
        {
            const string remote = @"\\server\share\pi-web-tray.exe";
            Assert.IsTrue(Autostart.IsUserWritableInstall(remote),
                "the writable check fails closed for a remote target");
            Assert.IsFalse(Autostart.ShouldRepair(remote),
                "a remote target must not trigger an ACL repair prompt");
        }

        [TestMethod]
        public void ShouldRepairLocalDelegatesToWritableCheck()
        {
            string root = FreshRoot("m8-local");
            try
            {
                string exe = Path.Combine(root, "pi-web-tray.exe");
                File.WriteAllText(exe, "stub");
                // For a local path ShouldRepair is exactly IsUserWritableInstall, whatever
                // the ACL verdict on this machine (elevated or not).
                Assert.AreEqual(Autostart.IsUserWritableInstall(exe), Autostart.ShouldRepair(exe));
            }
            finally { Cleanup(root); }
        }
    }
}
