// Pi Web Tray — exit, cleanup and log rotation
//
// Partial of TrayApp. Kept separate so the tray state machine stays readable.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace PiWebTray
{
    internal sealed partial class TrayApp
    {
        private void ExitApp()
        {
            ExitApp(false);
        }

        private bool ExitApp(bool restart)
        {
            if (_exiting || _exitPromptOpen) return false;

            // An exit requested while a dialog is open (for example --quit from a
            // console) must not stack a confirmation on it: that would leave the
            // earlier window unclickable. Close the tray's own dialogs first.
            if (_modalDepth > 0 && !_exitForUpdateApply) CloseModalWindows();

            // The updater's own ExitApp call is the only exit allowed while the helper
            // is replacing files. A menu/CLI exit at that point would abandon the
            // helper or leave the service and the installation in an inconsistent state.
            if (UpdateBusy() && _updateStage == UpdateStage.Applying && !_exitForUpdateApply)
            {
                // Do not show a modal dialog here: --quit may be running without an
                // interactive user, and the menu exit action is disabled in this stage.
                NotifyWarning(L.T("update.busyTitle"), L.T("update.exitDuringApplyBody"));
                return false;
            }

            // A CLI install or external update helper owns UpdateName while it
            // rewrites the package tree. Do not let Exit abandon that operation; the
            // update helper's own exit is exempt because it must release its gate.
            if (ForeignUpdateBusy() && !_exitForUpdateApply)
            {
                NotifyWarning(L.T("notify.updateBusyTitle"),
                    L.T("notify.updateBusyBody"));
                return false;
            }

            // Do not abandon an autostart task operation or ACL repair process. The
            // update helper's own exit is exempt because it must release its gate.
            if (AutostartOperationBusy() && !_exitForUpdateApply)
            {
                NotifyWarning(L.T("notify.autostartTitle"),
                    L.T("notify.autostartBusyBody"));
                return false;
            }

            // A firewall/UAC operation owns the installation lock and may be midway
            // through updating the network rule and the ini. Refuse to exit under it.
            if (NetworkOperationBusy() && !_exitForUpdateApply)
            {
                NotifyWarning(L.T("notify.networkBusyTitle"),
                    L.T("notify.networkBusyBody"));
                return false;
            }

            // The updater calls ExitApp only after its helper has been started. Any other
            // update stage can still be abandoned, but the user should confirm it.
            if (UpdateBusy() && _updateStage != UpdateStage.Applying)
            {
                DialogResult updateAnswer;
                _exitPromptOpen = true;
                BeginModal();
                try
                {
                    updateAnswer = MessageBox.Show(
                        L.T("update.busyBody"),
                        L.T("update.busyTitle"),
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning,
                        MessageBoxDefaultButton.Button2);
                }
                finally
                {
                    EndModal();
                    _exitPromptOpen = false;
                }
                if (updateAnswer != DialogResult.Yes)
                {
                    if (restart)
                        Notify(L.T("notify.restartCanceled"), L.T("notify.restartCanceledBody"));
                    return false;
                }
            }

            // Aborting midway leaves a half-installed global package: ask first, and kill npm if confirmed
            if (_phase == Phase.Installing)
            {
                DialogResult answer;
                _exitPromptOpen = true;
                BeginModal();
                try
                {
                    answer = MessageBox.Show(
                        L.T("exit.installingBody"),
                        L.T("exit.installingTitle"),
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning,
                        MessageBoxDefaultButton.Button2);
                }
                finally
                {
                    EndModal();
                    _exitPromptOpen = false;
                }
                if (answer != DialogResult.Yes)
                {
                    if (restart)
                        Notify(L.T("notify.restartCanceled"), L.T("notify.restartCanceledBody"));
                    return false;
                }
                Installer.Abort();
                CloseInstallForm();
            }

            // Decide whether the replacement should restore the service. A listener
            // started by an older tray can be ours even when this tray has no tracked
            // wrapper, so probe it before launching the replacement (its arguments are
            // fixed at launch). The stop path below still re-probes at the moment of
            // stopping; if a late listener appears after a tray-only replacement was
            // started, it is left running for the new tray to adopt.
            bool restartService = false;
            if (restart)
            {
                restartService = _phase == Phase.Running
                    || _phase == Phase.RunningUnverified
                    || TrackedServerAlive();
                if (!restartService)
                {
                    try { restartService = ProbeServiceRunningForRestart(_port); }
                    catch (Exception) { restartService = true; }
                }
            }

            // Start the replacement only after every exit guard succeeded and the
            // service-restore decision is fixed, but before hiding the tray or stopping
            // the service. An elevated restart may wait on a UAC prompt: the old tray
            // and its service must stay usable until the user approves the launch and
            // the new process passes verification. The replacement waits on this
            // tray's mutex, so the old tray still owns the service and UI meanwhile.
            // On failure nothing was stopped or hidden, so no recovery is needed.
            if (restart)
            {
                string restartErrorTitle;
                string restartErrorBody;
                if (!StartRestartProcess(restartService,
                        out restartErrorTitle, out restartErrorBody))
                {
                    NotifyError(restartErrorTitle, restartErrorBody);
                    return false;
                }
            }

            BeginExitUi();

            UpdateCancellation updateCancellation;
            lock (_updateLock) updateCancellation = _updateCancellation;
            if (updateCancellation != null) updateCancellation.Cancel();

            try
            {
                // Exiting right after starting: kill the tree instead of waiting for it to come up
                if (_phase == Phase.Starting && _server != null)
                {
                    try { if (!_server.HasExited) Sys.KillTree(_server.Id, Sys.ProcessStartTime(_server), _server); } catch (Exception) { }
                }

                if (Net.IsPortOpen(_port, 200))
                {
                    // Synchronous on purpose: this is the exit path, correctness of the
                    // stop/kill decision beats responsiveness, and a frozen window that
                    // is already closing is not user-visible.
                    ServiceProbe.Invalidate();
                    PortOwnerInfo owner = ServiceProbe.Inspect(_port, ExpectedPiWebScript());
                    bool ownedByTray = TrayOwnsPort(owner);
                    bool ourPiWeb = IsOurPiWeb(owner);
                    bool leaveLateServiceForTrayOnly = false;
                    if (restart)
                    {
                        // Match ServiceRunningForRestart's conservative rules using
                        // the owner probe we already have, without another port/process
                        // probe. A tracked/starting service or an inconclusive owner
                        // must be restored by the replacement; a proven foreign
                        // listener must not.
                        bool ownerUncertain = owner == null || owner.CheckFailed
                            || owner.ProbeIncomplete;
                        bool listenerBelongsToService = ownerUncertain || ourPiWeb
                            || ownedByTray
                            || _phase == Phase.Checking || _phase == Phase.Starting;
                        if (listenerBelongsToService && !restartService)
                        {
                            // The replacement was already started with --tray-only
                            // before this listener appeared (for example while a UAC
                            // prompt was open). Stopping it here would leave the new
                            // tray with nothing to manage; let the new tray adopt it.
                            leaveLateServiceForTrayOnly = true;
                        }
                    }
                    if (leaveLateServiceForTrayOnly)
                    {
                        Updater.AppendLog(_config.UpdateLogFile,
                            "exit: late pi-web listener left running for tray-only replacement");
                    }
                    else if ((owner.IsUnknown || owner.Owner == PortOwner.None
                        || (owner.IsPiWeb && !ourPiWeb)) && !ownedByTray)
                    {
                        // Another program owns the port. Leave it alone and keep the
                        // exit fast instead of waiting for a service that is not ours.
                        Updater.AppendLog(_config.UpdateLogFile,
                            "exit: port " + _port + " is used by another program; not stopped");
                    }
                    else
                    {
                        // ExitApp stops the timer before this point, so StopServer's
                        // asynchronous owner-check continuation would never run. Use the
                        // synchronous owner result we already have and start the stop worker
                        // directly; otherwise the update helper could restart a new tray
                        // while the old pi-web still owns the port.
                        ContinueStopServer(owner);
                        // Wait until it is really stopped, keeping the message loop alive
                        // meanwhile. Use a wall-clock deadline: the probe itself takes time,
                        // so counting only the sleep intervals could double the 8 s budget.
                        DateTime stopWaitDeadline = DateTime.UtcNow.AddMilliseconds(8000);
                        while (Net.IsPortOpen(_port, 200) && DateTime.UtcNow < stopWaitDeadline)
                        {
                            Thread.Sleep(120);
                            Application.DoEvents();
                        }
                        if (Net.IsPortOpen(_port, 200))
                        {
                            ServiceProbe.Invalidate();
                            owner = ServiceProbe.Inspect(_port, ExpectedPiWebScript());
                            if (IsOurPiWeb(owner) || TrayOwnsPort(owner))
                            {
                                if (owner.Pid > 4) Sys.KillTree(owner.Pid, owner.StartTime);
                            }
                            else
                            {
                                Updater.AppendLog(_config.UpdateLogFile,
                                    "exit: port " + _port + " changed owner; not killed");
                            }
                        }
                        Net.WaitPortClosed(_port, 2000);
                    }
                }
            }
            catch (Exception)
            {
                // An inconclusive probe used to be treated as "possibly ours" by
                // ServiceRunningForRestart. Preserve that conservative behaviour when
                // the restarting replacement must decide whether to start the service.
                if (restart) restartService = true;
            }

            // Let a running `pi-web stop` worker release the package directory before
            // the process exits. ProcessRunner allows the stop child up to 20 seconds
            // plus its kill/flush grace, so the wait must cover the whole worker.
            WaitForStopWorker(45000);

            // Normal exit means "stop the service". If the wrapper is still alive
            // while the port is already closed (a hung start or a detached child),
            // kill it here so it cannot become an orphan holding the npm package
            // directory or a port. Wait only on the final exit path.
            KillTrackedServer(true);

            // The helper waits for this process to exit and, when a gate is present,
            // for this explicit confirmation. Signal it only after all exit guards
            // and the service stop have succeeded. A blocked ExitApp never reaches
            // this point, so a later normal exit cannot apply the cancelled update.
            if (_exitForUpdateApply && !SignalUpdateHelperGate())
            {
                // The update helper is already waiting. Do not leave it with a
                // missing confirmation while this tray silently exits: restore the
                // old tray state, cancel the helper's apply attempt and let the
                // normal update error path run. The helper will time out or observe
                // the removed gate instead of replacing files behind our back.
                _exitForUpdateApply = false;
                CancelExitUi();
                // Best effort: tell the waiting helper to give up even though the
                // confirmation gate could not be written. Otherwise it holds the
                // update lock for the full 120 s timeout and blocks service recovery.
                CancelUpdateHelperGate();
                try
                {
                    Updater.AppendLog(_config.UpdateLogFile,
                        "update gate could not be written; tray exit cancelled");
                }
                catch (Exception)
                {
                }
                bool restoreUpdateService = !_serviceStoppedByUser
                    && (_updateStartedWithServiceRunning || _restartAfterUpdate);
                _updateExitGateFailureHandled = true;
                // The service is restored explicitly just below; suppress the
                // automatic-restart path so it cannot arm a second recovery timer
                // or show a duplicate auto-restart notification.
                EndUpdate(true);
                NotifyWarning(L.T("update.applyFailedTitle"),
                    L.T("update.error.notConfirmed"));
                if (restoreUpdateService) RestoreServiceAfterInstall();
                return false;
            }

            TrayState.Delete();
            Cleanup();
            ExitThread();
            return true;
        }

        // First start without Node.js: leave any other pi-web instance alone and just
        // shut down the tray that never managed to start its own service.
        private void ExitWithoutStoppingService(bool stopTrackedService)
        {
            if (_exiting) return;
            // An elevated --tray-only takeover is not allowed to abandon a running
            // update helper. ExitApp has the same guard; this path previously bypassed
            // it and could leave the helper waiting for a gate that never arrives.
            if (UpdateBusy() && _updateStage == UpdateStage.Applying)
            {
                NotifyWarning(L.T("update.busyTitle"), L.T("update.exitDuringApplyBody"));
                return;
            }
            if (ForeignUpdateBusy())
            {
                NotifyWarning(L.T("notify.updateBusyTitle"),
                    L.T("notify.updateBusyBody"));
                return;
            }
            if (AutostartOperationBusy())
            {
                NotifyWarning(L.T("notify.autostartTitle"),
                    L.T("notify.autostartBusyBody"));
                return;
            }
            if (NetworkOperationBusy())
            {
                NotifyWarning(L.T("notify.networkBusyTitle"),
                    L.T("notify.networkBusyBody"));
                return;
            }
            BeginExitUi();

            // Keep an external/older service alive, but never leave a service that
            // this tray started behind a prompt. The elevated --tray-only takeover
            // passes false so the previous tray's service is preserved.
            if (stopTrackedService) KillTrackedServer();

            // Keep the service alive, but do not orphan an npm install or an update
            // download when another process takes over the tray (for example an
            // elevated --tray-only instance).
            if (_phase == Phase.Installing || _installForm != null)
            {
                Installer.Abort();
                CloseInstallForm();
            }
            UpdateCancellation cancellation;
            lock (_updateLock) cancellation = _updateCancellation;
            if (cancellation != null) cancellation.Cancel();

            WaitForStopWorker(45000);
            TrayState.Delete();
            Cleanup();
            ExitThread();
        }

        // Both exit paths pump messages while the service stops (up to 45 s). Tray
        // windows must not stay interactive against a state machine that is leaving:
        // saving settings or starting an action there would act on a dying instance.
        private void CloseTrayWindows()
        {
            SettingsForm settings = _settingsForm;
            _settingsForm = null;
            if (settings != null) { try { settings.Close(); } catch (Exception) { } }

            AboutForm about = _aboutForm;
            _aboutForm = null;
            if (about != null) { try { about.Close(); } catch (Exception) { } }

            CheckForm check = _checkForm;
            _checkForm = null;
            if (check != null) { try { check.Close(); } catch (Exception) { } }

            AdminAutostartWarningForm warning = _adminWarningForm;
            _adminWarningForm = null;
            if (warning != null) { try { warning.Close(); } catch (Exception) { } }

            LogForm[] logs = _logForms.ToArray();
            _logForms.Clear();
            foreach (LogForm log in logs)
            {
                try { log.Close(); } catch (Exception) { }
            }

            // A progress window must not stay clickable while the exit is waiting
            // for the service/stop worker. Install/update state is cleared in Cleanup.
            CloseUpdateForm();
        }

        // Both exit paths pump messages while they wait. Hide the tray and disable
        // the menu before that wait so a queued click cannot start an action against
        // a process that is already leaving.
        private void BeginExitUi()
        {
            _exiting = true;
            try { _timer.Stop(); } catch (Exception) { }
            try { _tray.Visible = false; } catch (Exception) { }
            try { _menu.Enabled = false; } catch (Exception) { }
            try { CloseTrayWindows(); } catch (Exception) { }
        }

        // Undo BeginExitUi when the final update handoff could not be confirmed.
        // The service may already be stopped; the caller decides whether to restore.
        private void CancelExitUi()
        {
            _exiting = false;
            try { _tray.Visible = true; } catch (Exception) { }
            try { _menu.Enabled = true; } catch (Exception) { }
            try { _timer.Start(); } catch (Exception) { }
        }

        private void WaitForStopWorker(int timeoutMs)
        {
            // Monotonic deadline: a wall-clock step (NTP, manual change) must not
            // stretch or cut the bounded exit wait. Same budget and pump as before.
            Stopwatch deadline = Stopwatch.StartNew();
            while (_stopWorkerRunning && deadline.ElapsedMilliseconds < timeoutMs)
            {
                Thread.Sleep(100);
                try { Application.DoEvents(); } catch (Exception) { }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Cleanup();
                // Keep the single-instance mutex until the message loop has really
                // exited. Releasing it in Cleanup() let a --restart child acquire
                // the mutex while the old process was still finishing ExitThread.
                ReleaseMutexHandle();
            }
            base.Dispose(disposing);
        }

        private void ReleaseMutexHandle()
        {
            if (_mutex == null) return;
            try { _mutex.ReleaseMutex(); } catch (Exception) { }
            try { _mutex.Close(); } catch (Exception) { }
        }

        private void Cleanup()
        {
            if (_cleaned) return;
            _cleaned = true;

            // The watcher is a background thread and is never joined here: joining could
            // block the UI while it is finishing a registry or filesystem read.
            StopNodePresenceMonitor();
            try { _timer.Stop(); _timer.Dispose(); } catch (Exception) { }
            _notifications.Clear();
            _currentNotification = null;
            CloseInstallForm();
            CloseUpdateForm();
            ReleaseUpdateHelperGate();
            // Keep UpdateName until this process exits when the npm worker is still
            // winding down; otherwise another CLI/update helper can start replacing
            // files while the aborted worker is still probing or running npm.
            if (!_installWorkerRunning) ReleaseInstallUpdateLock();
            // The autostart worker stores its shared update lock until the UI poll
            // consumes it. Exiting before that poll must release it explicitly.
            ReleaseAutostartUpdateLock();
            // The network operation likewise holds UpdateName until its result is
            // consumed. Release it on exit so a later process is not blocked.
            ReleaseNetworkUpdateLock();
            // A still-running stop worker owns StopName. Closing it here would let a
            // waiting CLI install start npm before the `pi-web stop` child has
            // released the package directory. The worker releases the lock itself.
            if (!_stopWorkerRunning) ReleaseStopWorkerLock();
            try { _tray.Visible = false; _tray.Dispose(); } catch (Exception) { }
            try { _menu.Dispose(); } catch (Exception) { }
            try { if (_checkboxCheckedImage != null) _checkboxCheckedImage.Dispose(); } catch (Exception) { }
            try { if (_checkboxUncheckedImage != null) _checkboxUncheckedImage.Dispose(); } catch (Exception) { }
            try { if (_logsPlaceholderImage != null) _logsPlaceholderImage.Dispose(); } catch (Exception) { }
            try { _openSignal.Close(); } catch (Exception) { }
            try { _startSignal.Close(); } catch (Exception) { }
            try { _stopSignal.Close(); } catch (Exception) { }
            try { _installStopSignal.Close(); } catch (Exception) { }
            try { _quitSignal.Close(); } catch (Exception) { }
            try { _quitKeepServiceSignal.Close(); } catch (Exception) { }
            try { Icons.DisposeCache(); } catch (Exception) { }
            try { if (_server != null) _server.Dispose(); } catch (Exception) { }
        }

        private void CleanupStaleUpdateBackups()
        {
            string target = _config.BaseDir;
            Thread worker = new Thread(delegate ()
            {
                bool success = false;
                try
                {
                    // Never delete a backup while an update helper owns the installation.
                    using (OperationLock updateLock = OperationLock.TryAcquire(
                        OperationLock.UpdateName(target)))
                    {
                        if (updateLock == null) return;
                        Updater.DeleteStaleBackups(target, TimeSpan.FromSeconds(30));
                        Updater.DeleteStaleStagingSnapshots(target, TimeSpan.FromSeconds(30));
                        // The helper moves the retained backup out of a protected
                        // installation into this target-specific data directory and
                        // grants Users delete access explicitly. Never scan a shared
                        // data directory broadly: another installation may have a
                        // rollback copy there. An elevated helper normally uses the
                        // protected sibling store instead; non-elevated helpers and
                        // older releases may use this one.
                        string dataBackupStore = Path.Combine(_config.DataDir, "update",
                            "backups", Updater.TargetCleanupKey(target));
                        Updater.DeleteStaleBackups(dataBackupStore, TimeSpan.FromSeconds(30));
                        // The elevated helper uses a target-specific sibling directory
                        // on the installation's volume, with an explicit read/delete
                        // DACL for this cleanup. A cross-volume data directory also
                        // falls back here.
                        string siblingBackupStore = Updater.TargetCleanupRoot(target);
                        if (!string.IsNullOrEmpty(siblingBackupStore))
                            Updater.DeleteStaleBackups(siblingBackupStore,
                                TimeSpan.FromSeconds(30));
                        success = true;
                    }
                }
                catch (Exception) { }
                finally
                {
                    _updateBackupCleanupRunning = false;
                    if (success) _updateBackupCleanupAt = DateTime.MinValue;
                    else _updateBackupCleanupAt = DateTime.Now.AddSeconds(30);
                }
            });
            worker.IsBackground = true;
            worker.Name = "pi-web-tray backup cleanup";
            try { worker.Start(); }
            catch (Exception)
            {
                _updateBackupCleanupRunning = false;
                _updateBackupCleanupAt = DateTime.Now.AddSeconds(30);
            }
        }

        private void RotateLog()
        {
            try
            {
                FileInfo info = new FileInfo(_config.LogFile);
                if (info.Exists && info.Length > MaxLogBytes)
                {
                    // Delegate to the handle-bound rotation shared with the log host
                    // and LogWriter. ReplaceIfExists replaces the stale backup through
                    // the verified parent handle; a path-based File.Delete/File.Move
                    // here could race a directory swap and redirect the backup.
                    LogHost.Rotate(_config.LogFile);
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
