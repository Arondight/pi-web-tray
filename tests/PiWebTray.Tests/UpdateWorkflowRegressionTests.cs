// Pi Web Tray - update workflow regression tests
//
// L12: the production update gate must be created as a pending sentinel before
// the helper launches and held with a read/write stream that lets the helper
// read but denies other writers/delete; confirmed/cancelled signals go through
// that owned stream. L13: a newly created scheduled task whose XML cannot be
// parsed must not be accepted on the first observation; existence-only
// acceptance requires several consecutive present/enabled cycles.
//
// Deterministic: no real scheduled tasks, firewall rules, helper processes or
// tray UI are touched. The tray gate methods are exercised on an uninitialized
// TrayApp instance because they only use the gate fields and the update log.

using System;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PiWebTray
{
    [TestClass]
    public sealed class UpdateWorkflowRegressionTests
    {
        // ---------- shared helpers ----------

        private static string CreateTempRoot(string prefix)
        {
            string root = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-" + prefix + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            return root;
        }

        private static void DeleteTempRoot(string root)
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); }
            catch (Exception) { }
        }

        // Read the gate the way the helper does (Updater.GateHasText): read
        // access shared with read/write/delete so a held tray handle stays
        // compatible. File.ReadAllText would share only read and conflict with
        // the tray's write access.
        private static string ReadGateText(string path)
        {
            using (FileStream stream = new FileStream(path, FileMode.Open,
                FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (StreamReader reader = new StreamReader(stream, Encoding.UTF8, true))
            {
                return reader.ReadToEnd();
            }
        }

        private static void SetGateField(TrayApp app, string name, object value)
        {
            FieldInfo field = typeof(TrayApp).GetField(name,
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field, "TrayApp field missing: " + name);
            field.SetValue(app, value);
        }

        // The gate methods touch only the gate fields and _config.UpdateLogFile;
        // skipping the constructor avoids the tray UI, timers and mutexes.
        private static TrayApp CreateGateOwner(string gatePath, FileStream stream,
            string root)
        {
            TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(
                typeof(TrayApp));
            SetGateField(app, "_updateHelperGatePath", gatePath);
            SetGateField(app, "_updateHelperGateStream", stream);
            Config config = new Config();
            config.UpdateLogFile = Path.Combine(root, "update.log");
            SetGateField(app, "_config", config);
            return app;
        }

        // ---------- L12: production gate ownership ----------

        [TestMethod]
        public void PendingGateStartsPendingAndIsNeitherSignal()
        {
            string root = CreateTempRoot("gate-pending");
            string gate = Path.Combine(root, "gate");
            FileStream stream = null;
            try
            {
                stream = TrayApp.CreatePendingUpdateHelperGate(gate);
                Assert.IsNotNull(stream, "The pending sentinel was not created.");
                Assert.AreEqual("pending", ReadGateText(gate));
                Assert.IsFalse(Updater.GateConfirmed(gate),
                    "A pending gate must not confirm the update.");
                Assert.IsFalse(Updater.GateCancelled(gate),
                    "A pending gate must not cancel the update.");
            }
            finally
            {
                if (stream != null) stream.Dispose();
                DeleteTempRoot(root);
            }
        }

        [TestMethod]
        public void PrePlantedGateFailsCreateNewAndIsLeftUntouched()
        {
            string root = CreateTempRoot("gate-planted");
            try
            {
                // A planted "confirmed" is the attack: the helper would apply the
                // update after the parent exits without any exit guard running.
                // CreateNew must refuse it so the apply aborts before launch.
                foreach (string planted in new[] { "confirmed", "cancelled", "wrong" })
                {
                    string gate = Path.Combine(root, "gate-" + planted);
                    File.WriteAllText(gate, planted, new UTF8Encoding(false));
                    FileStream stream = TrayApp.CreatePendingUpdateHelperGate(gate);
                    Assert.IsNull(stream,
                        "A pre-planted gate must fail CreateNew: " + planted);
                    Assert.AreEqual(planted, File.ReadAllText(gate),
                        "The refused create must not touch the planted file.");
                }
            }
            finally
            {
                DeleteTempRoot(root);
            }
        }

        [TestMethod]
        public void HeldGateDeniesOtherWritersDeleteAndReplace()
        {
            string root = CreateTempRoot("gate-held");
            string gate = Path.Combine(root, "gate");
            FileStream stream = null;
            try
            {
                stream = TrayApp.CreatePendingUpdateHelperGate(gate);
                Assert.IsNotNull(stream);

                Assert.ThrowsExactly<IOException>(
                    () => File.WriteAllText(gate, "confirmed"),
                    "Another writer must not overwrite the held gate.");
                Assert.ThrowsExactly<IOException>(
                    () => new FileStream(gate, FileMode.Open, FileAccess.Write,
                        FileShare.Read),
                    "A second write handle must be denied.");
                Assert.ThrowsExactly<IOException>(
                    () => File.Delete(gate),
                    "The held gate must not be deletable.");
                Assert.ThrowsExactly<IOException>(
                    () => File.Move(gate, Path.Combine(root, "moved")),
                    "The held gate must not be renameable.");

                // The tray itself still writes through its owned handle.
                TrayApp.WriteUpdateHelperGateText(stream, "confirmed");
                Assert.AreEqual("confirmed", ReadGateText(gate));
            }
            finally
            {
                if (stream != null) stream.Dispose();
                DeleteTempRoot(root);
            }
        }

        [TestMethod]
        public void HelperReadsConfirmedAndCancelledThroughHeldGate()
        {
            string root = CreateTempRoot("gate-signals");
            string gate = Path.Combine(root, "gate");
            FileStream stream = null;
            try
            {
                stream = TrayApp.CreatePendingUpdateHelperGate(gate);
                Assert.IsNotNull(stream);

                // The real helper probe must see the signal without the tray
                // dropping the handle that keeps other writers out.
                TrayApp.WriteUpdateHelperGateText(stream, "confirmed");
                Assert.IsTrue(Updater.GateConfirmed(gate),
                    "The helper could not read the confirmation through the held gate.");
                Assert.IsFalse(Updater.GateCancelled(gate));

                TrayApp.WriteUpdateHelperGateText(stream, "cancelled");
                Assert.IsTrue(Updater.GateCancelled(gate),
                    "The helper could not read the cancellation through the held gate.");
                Assert.IsFalse(Updater.GateConfirmed(gate),
                    "A cancelled gate must never confirm.");
                Assert.AreEqual("cancelled", ReadGateText(gate));

                // Overwriting must truncate: no trailing bytes of the previous
                // signal may survive a shorter write.
                TrayApp.WriteUpdateHelperGateText(stream, "no");
                Assert.AreEqual("no", ReadGateText(gate));
            }
            finally
            {
                if (stream != null) stream.Dispose();
                DeleteTempRoot(root);
            }
        }

        [TestMethod]
        public void SignalRoutesThroughOwnedStreamAndReleaseKeepsSignaledGate()
        {
            string root = CreateTempRoot("gate-signal");
            string gate = Path.Combine(root, "gate");
            FileStream stream = null;
            try
            {
                stream = TrayApp.CreatePendingUpdateHelperGate(gate);
                Assert.IsNotNull(stream);
                TrayApp app = CreateGateOwner(gate, stream, root);

                Assert.IsTrue(app.SignalUpdateHelperGate());
                Assert.IsTrue(Updater.GateConfirmed(gate));
                Assert.IsTrue(stream.CanRead,
                    "The confirmation must not drop the owned handle.");

                // While the tray keeps running, a signaled gate stays owned so
                // the signal cannot be replaced before the helper consumes it.
                app.ReleaseUpdateHelperGate();
                Assert.IsTrue(File.Exists(gate),
                    "A signaled gate must persist for the helper.");
                Assert.IsTrue(stream.CanRead,
                    "A signaled gate must stay owned while the tray runs.");

                // A new update releases the old handle but leaves the signal for its helper.
                app.ReleaseUpdateHelperGate(true);
                Assert.IsTrue(File.Exists(gate));
                Assert.IsFalse(stream.CanRead);
            }
            finally
            {
                if (stream != null) stream.Dispose();
                DeleteTempRoot(root);
            }
        }

        [TestMethod]
        public void CancelRoutesThroughOwnedStreamAndSurvivesRelease()
        {
            string root = CreateTempRoot("gate-cancel");
            string gate = Path.Combine(root, "gate");
            FileStream stream = null;
            try
            {
                stream = TrayApp.CreatePendingUpdateHelperGate(gate);
                Assert.IsNotNull(stream);
                TrayApp app = CreateGateOwner(gate, stream, root);

                Assert.IsTrue(app.CancelUpdateHelperGate());
                Assert.IsTrue(Updater.GateCancelled(gate));
                Assert.IsFalse(Updater.GateConfirmed(gate));

                app.ReleaseUpdateHelperGate();
                Assert.IsTrue(File.Exists(gate),
                    "The cancel gate must persist for the waiting helper.");
                Assert.IsTrue(stream.CanRead,
                    "The cancel signal must stay owned while the tray runs.");

                app.ReleaseUpdateHelperGate(true);
                Assert.IsTrue(File.Exists(gate),
                    "Force release must not remove a cancel signal the helper still needs.");
                Assert.IsFalse(stream.CanRead);
            }
            finally
            {
                if (stream != null) stream.Dispose();
                DeleteTempRoot(root);
            }
        }

        [TestMethod]
        public void CancelFromHelperWorkerThreadUsesOwnedGateStream()
        {
            string root = CreateTempRoot("gate-cancel-worker");
            string gate = Path.Combine(root, "gate");
            FileStream stream = null;
            try
            {
                stream = TrayApp.CreatePendingUpdateHelperGate(gate);
                Assert.IsNotNull(stream);
                TrayApp app = CreateGateOwner(gate, stream, root);

                bool cancelled = false;
                Exception failure = null;
                Thread worker = new Thread(delegate ()
                {
                    try { cancelled = app.CancelUpdateHelperGate(); }
                    catch (Exception ex) { failure = ex; }
                });
                worker.IsBackground = true;
                worker.Start();
                Assert.IsTrue(worker.Join(5000), "The helper worker cancel did not finish.");
                Assert.IsNull(failure, failure == null ? "" : failure.ToString());
                Assert.IsTrue(cancelled,
                    "The helper timeout cancel must write through the owned gate stream.");
                Assert.IsTrue(Updater.GateCancelled(gate));
                Assert.IsTrue(stream.CanRead,
                    "Cancelling from the worker must keep the owned gate handle.");

                app.ReleaseUpdateHelperGate(true);
                Assert.IsFalse(stream.CanRead);
            }
            finally
            {
                if (stream != null) stream.Dispose();
                DeleteTempRoot(root);
            }
        }

        [TestMethod]
        public void UnsignaledReleaseDeletesPendingGateAndDisposesHandle()
        {
            string root = CreateTempRoot("gate-release");
            string gate = Path.Combine(root, "gate");
            FileStream stream = null;
            try
            {
                stream = TrayApp.CreatePendingUpdateHelperGate(gate);
                Assert.IsNotNull(stream);
                TrayApp app = CreateGateOwner(gate, stream, root);

                app.ReleaseUpdateHelperGate();
                Assert.IsFalse(File.Exists(gate),
                    "An unsignaled pending gate must be removed on release.");
                Assert.IsFalse(stream.CanRead);
            }
            finally
            {
                if (stream != null) stream.Dispose();
                DeleteTempRoot(root);
            }
        }

        [TestMethod]
        public void SignalWithoutOwnedHandleFailsAndCancelOverwritesPlantedGate()
        {
            string root = CreateTempRoot("gate-fallback");
            string gate = Path.Combine(root, "gate");
            try
            {
                TrayApp app = CreateGateOwner(gate, null, root);
                Assert.IsFalse(app.SignalUpdateHelperGate(),
                    "Without the owned handle there is nothing to confirm.");
                Assert.IsFalse(File.Exists(gate),
                    "A failed signal must not create a gate file.");

                // Degraded recovery: a confirmation write failed and dropped the
                // handle; an attacker planted a confirmation in the meantime.
                // The cancel fallback must overwrite it with the fail-safe signal.
                File.WriteAllText(gate, "confirmed", new UTF8Encoding(false));
                Assert.IsTrue(app.CancelUpdateHelperGate());
                Assert.IsTrue(Updater.GateCancelled(gate),
                    "The cancel fallback must overwrite a planted confirmation.");
                Assert.IsFalse(Updater.GateConfirmed(gate));

                app.ReleaseUpdateHelperGate();
                Assert.IsTrue(File.Exists(gate),
                    "The written cancel gate must persist for the helper.");
            }
            finally
            {
                DeleteTempRoot(root);
            }
        }

        [TestMethod]
        public void PendingGateRejectsJunctionPath()
        {
            string root = CreateTempRoot("gate-junction");
            string real = Path.Combine(root, "real");
            string link = Path.Combine(root, "link");
            Directory.CreateDirectory(real);
            try
            {
                if (!SelfTest.CreateJunction(link, real))
                    Assert.Inconclusive("Junction creation is unavailable.");
                string gate = Path.Combine(link, "gate");
                FileStream stream = TrayApp.CreatePendingUpdateHelperGate(gate);
                Assert.IsNull(stream,
                    "A gate reached through a junction must be rejected.");
                Assert.IsFalse(File.Exists(Path.Combine(real, "gate")),
                    "Rejecting a junction gate must not create the linked target.");
            }
            finally
            {
                try { if (Directory.Exists(link)) Directory.Delete(link, false); }
                catch (Exception) { }
                DeleteTempRoot(root);
            }
        }

        // ---------- L13: task creation verification ----------

        [TestMethod]
        public void FirstUnparseableObservationDoesNotAcceptNewTask()
        {
            Autostart.TaskCreationVerifier verifier =
                new Autostart.TaskCreationVerifier(false);
            // Present and enabled, but the XML could not be parsed: the old
            // code accepted this first sighting immediately.
            Assert.AreEqual(Autostart.TaskCreationVerdict.Wait,
                verifier.Advance(true, true, true, false, false),
                "A single unparseable observation must not accept a new task.");
        }

        [TestMethod]
        public void ExistenceOnlyAcceptanceRequiresConsecutivePresentEnabledCycles()
        {
            Autostart.TaskCreationVerifier verifier =
                new Autostart.TaskCreationVerifier(false);
            for (int i = 1; i < Autostart.TaskCreationVerifier.RequiredUnparseableCycles; i++)
            {
                Assert.AreEqual(Autostart.TaskCreationVerdict.Wait,
                    verifier.Advance(true, true, true, false, false),
                    "Cycle " + i + " must not accept yet.");
            }
            Assert.AreEqual(Autostart.TaskCreationVerdict.Accept,
                verifier.Advance(true, true, true, false, false),
                "The consecutive-cycle threshold must accept the new task.");
        }

        [TestMethod]
        public void FullXmlMatchAcceptsImmediately()
        {
            foreach (bool existedBefore in new[] { false, true })
            {
                Autostart.TaskCreationVerifier verifier =
                    new Autostart.TaskCreationVerifier(existedBefore);
                Assert.AreEqual(Autostart.TaskCreationVerdict.Accept,
                    verifier.Advance(true, true, true, true, true),
                    "A fully matching parsed task must be accepted at once.");
            }
        }

        [TestMethod]
        public void TaskDisappearingAfterObservationFails()
        {
            Autostart.TaskCreationVerifier verifier =
                new Autostart.TaskCreationVerifier(false);
            Assert.AreEqual(Autostart.TaskCreationVerdict.Wait,
                verifier.Advance(true, true, true, false, false));
            Assert.AreEqual(Autostart.TaskCreationVerdict.Fail,
                verifier.Advance(false, false, false, false, false),
                "A task that vanishes after being observed must fail creation.");
        }

        [TestMethod]
        public void MissingBeforeFirstObservationKeepsWaiting()
        {
            Autostart.TaskCreationVerifier verifier =
                new Autostart.TaskCreationVerifier(false);
            Assert.AreEqual(Autostart.TaskCreationVerdict.Wait,
                verifier.Advance(false, false, false, false, false),
                "Before the task appears the loop must keep waiting.");
            for (int i = 1; i < Autostart.TaskCreationVerifier.RequiredUnparseableCycles; i++)
            {
                Assert.AreEqual(Autostart.TaskCreationVerdict.Wait,
                    verifier.Advance(true, true, true, false, false));
            }
            Assert.AreEqual(Autostart.TaskCreationVerdict.Accept,
                verifier.Advance(true, true, true, false, false));
        }

        [TestMethod]
        public void ParsedButInvalidXmlFails()
        {
            foreach (bool existedBefore in new[] { false, true })
            {
                Autostart.TaskCreationVerifier verifier =
                    new Autostart.TaskCreationVerifier(existedBefore);
                for (int cycle = 1; cycle <= Autostart.TaskCreationVerifier.MaxPresentCycles; cycle++)
                    Assert.AreEqual(cycle < Autostart.TaskCreationVerifier.MaxPresentCycles
                        ? Autostart.TaskCreationVerdict.Wait : Autostart.TaskCreationVerdict.Fail,
                        verifier.Advance(true, true, true, true, false));
            }
        }

        [TestMethod]
        public void NonEnabledCycleResetsTheConsecutiveStreak()
        {
            Autostart.TaskCreationVerifier verifier =
                new Autostart.TaskCreationVerifier(false);
            Assert.AreEqual(Autostart.TaskCreationVerdict.Wait,
                verifier.Advance(true, true, true, false, false));
            // Present but not enabled (or not queryable as enabled): the streak
            // of present/enabled unparseable cycles is broken.
            Assert.AreEqual(Autostart.TaskCreationVerdict.Wait,
                verifier.Advance(true, true, false, false, false));
            for (int i = 1; i < Autostart.TaskCreationVerifier.RequiredUnparseableCycles; i++)
            {
                Assert.AreEqual(Autostart.TaskCreationVerdict.Wait,
                    verifier.Advance(true, true, true, false, false),
                    "The streak must restart after a non-enabled cycle.");
            }
            Assert.AreEqual(Autostart.TaskCreationVerdict.Accept,
                verifier.Advance(true, true, true, false, false));
        }

        [TestMethod]
        public void StaleTaskIsNeverAcceptedExistenceOnly()
        {
            Autostart.TaskCreationVerifier verifier =
                new Autostart.TaskCreationVerifier(true);
            for (int i = 0; i < 10; i++)
            {
                Assert.AreEqual(Autostart.TaskCreationVerdict.Wait,
                    verifier.Advance(true, true, true, false, false),
                    "A task that existed before must never pass the fallback.");
            }
        }

        [TestMethod]
        public void FailedDetailsQueryDoesNotCountTowardFallback()
        {
            Autostart.TaskCreationVerifier verifier =
                new Autostart.TaskCreationVerifier(false);
            // Present, but the definition probes failed entirely: this is not a
            // present/enabled verification cycle.
            Assert.AreEqual(Autostart.TaskCreationVerdict.Wait,
                verifier.Advance(true, false, false, false, false));
            for (int i = 1; i < Autostart.TaskCreationVerifier.RequiredUnparseableCycles; i++)
            {
                Assert.AreEqual(Autostart.TaskCreationVerdict.Wait,
                    verifier.Advance(true, true, true, false, false));
            }
            Assert.AreEqual(Autostart.TaskCreationVerdict.Accept,
                verifier.Advance(true, true, true, false, false));
        }
    }
}
