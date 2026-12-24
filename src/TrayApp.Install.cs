// Pi Web Tray — dependency installation and progress UI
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
        private void FlushPendingInstallAfterAutostart()
        {
            if (!_installAfterAutostart || AutostartBusy()
                || Autostart.RepairRunning || _exiting) return;
            bool force = _installAfterAutostartForce;
            bool start = _installAfterAutostartStart;
            bool open = _installAfterAutostartOpen;
            _installAfterAutostart = false;
            _installAfterAutostartForce = false;
            _installAfterAutostartStart = false;
            _installAfterAutostartOpen = false;
            BeginInstall(force, start, open);
        }

        private void ClearPendingInstallAfterStopWorker()
        {
            _installAfterStopWorker = false;
            _installAfterStopWorkerForce = false;
            _installAfterStopWorkerStart = false;
            _installAfterStopWorkerOpen = false;
        }

        internal static bool CanStartInstallAfterStopWorker(Phase phase,
            bool stopWorkerRunning, bool installAfterStop)
        {
            if (stopWorkerRunning || installAfterStop) return false;
            return phase != Phase.Stopping && phase != Phase.Starting
                && phase != Phase.Installing && phase != Phase.Checking;
        }

        private void FlushPendingInstallAfterStopWorker()
        {
            if (!_installAfterStopWorker || _exiting
                || AutostartBusy() || Autostart.RepairRunning)
                return;
            if (!CanStartInstallAfterStopWorker(_phase, _stopWorkerRunning,
                    _installAfterStop))
                return;

            bool force = _installAfterStopWorkerForce;
            bool start = _installAfterStopWorkerStart;
            bool open = _installAfterStopWorkerOpen;
            _installAfterStopWorker = false;
            _installAfterStopWorkerForce = false;
            _installAfterStopWorkerStart = false;
            _installAfterStopWorkerOpen = false;
            BeginInstall(force, start, open);
        }

        // thenStart/thenOpen describe what to do after a successful install. A menu-driven
        // dependency update must not start a service the user had stopped; a startup install
        // or an icon click passes its own intent instead of reusing _autoStartService.
        // userRequested marks an explicit menu/icon click, so a deferred install can
        // bring its progress window to the front when it finally starts.
        private void BeginInstall(bool force, bool thenStart, bool thenOpen,
            bool userRequested = false)
        {
            if (userRequested) _installUserRequested = true;
            if (_exiting) return;
            if (BlockForConfigurationIssue(_probe)) return;
            // A new request must not interfere with an install worker that already
            // owns the update lock. PollInstall will consume its result.
            if (_phase == Phase.Installing || _installWorkerRunning)
            {
                ClearPendingInstallAfterStopWorker();
                // The click is already satisfied by the running worker. Resurface its
                // window instead of doing nothing, which looks like a lost click.
                if (_installForm != null)
                {
                    try { ShowInstallForm(); } catch (Exception) { }
                }
                _installUserRequested = false;
                return;
            }
            if (_stopWorkerRunning)
            {
                bool alreadyQueued = _installAfterStopWorker;
                _installAfterStopWorker = true;
                _installAfterStopWorkerForce = _installAfterStopWorkerForce || force;
                _installAfterStopWorkerStart = _installAfterStopWorkerStart || thenStart;
                _installAfterStopWorkerOpen = _installAfterStopWorkerOpen || thenOpen;
                // Waiting for a `pi-web stop` child can take tens of seconds. Say so
                // once instead of leaving the menu click looking inert.
                if (!alreadyQueued)
                    Notify(L.T("install.stepTitle"), L.T("install.stopFirst"));
                UpdateUi();
                return;
            }
            // This request is starting now; a previously queued stop-worker replay
            // must not run again after this install finishes.
            ClearPendingInstallAfterStopWorker();
            if (ElevatedInstallUnsafe())
            {
                // This can happen when BeginInstall is re-entered from
                // ContinueInstallAfterStop: the update lock was acquired before
                // the service was stopped. Release it before returning, otherwise
                // every later CLI install/update/update-helper attempt sees a busy
                // installation until this process exits.
                ReleaseInstallUpdateLock();
                _installUserRequested = false;
                _installAfterStop = false;
                _installAfterStopForce = false;
                _installRestartService = false;
                _installStartAfter = false;
                _installOpenAfter = false;
                try
                {
                    Updater.AppendLog(_config.UpdateLogFile,
                        "dependency update aborted: elevated installation directory became writable");
                }
                catch (Exception)
                {
                }
                NotifyWarningOnce("elevated-writable-install",
                    L.T("notify.elevatedWritableTitle"),
                    L.T("notify.elevatedWritableBody"));
                _phase = Phase.Failed;
                UpdateUi();
                return;
            }
            // npm and the update helper both touch the global package tree. The
            // update helper is the only operation allowed to stop/replace files;
            // do not start an npm install while a check/download/apply is active.
            if (UpdateBusy())
            {
                if (_phase == Phase.Installing) return;
                // A probe may have completed while an update check/download was
                // active. Do not leave the tray stuck in Checking after declining
                // the install; expose the stable dependency state instead.
                if (_phase == Phase.Checking) _phase = Phase.NeedsDeps;
                bool restore = _installRestartService;
                _installRestartService = false;
                _installStartAfter = false;
                _installOpenAfter = false;
                ReleaseInstallUpdateLock();
                _installUserRequested = false;
                UpdateUi();
                NotifyWarning(L.T("notify.updateBusyTitle"), L.T("notify.updateBusyBody"));
                if (restore && _updateStage != UpdateStage.Applying)
                    RestoreServiceAfterInstall();
                return;
            }
            bool autostartPending;
            lock (_autoLock)
            {
                autostartPending = _autostartUpdateLock != null || _autoDone;
            }
            if (AutostartBusy() || Autostart.RepairRunning || autostartPending)
            {
                // Do not leave the tray in Checking when an automatic install is
                // requested while the autostart worker/ACL repair owns the busy gate.
                // Preserve the install intent and replay it when that worker finishes.
                _installAfterAutostart = true;
                _installAfterAutostartForce = _installAfterAutostartForce || force;
                _installAfterAutostartStart = _installAfterAutostartStart || thenStart;
                _installAfterAutostartOpen = _installAfterAutostartOpen || thenOpen;
                if (_phase == Phase.Checking)
                {
                    _phase = _probe == null ? Phase.NeedsDeps
                        : _probe.NeedsNode ? Phase.NeedsNode
                        : (_probe.NeedsPiWeb || _probe.NeedsPiCli) ? Phase.NeedsDeps
                        : Phase.Stopped;
                }
                UpdateUi();
                return;
            }
            // Any non-deferred install supersedes a replay queued behind an
            // autostart operation (for example a second install click after the
            // worker finished but before the next UI tick).
            _installAfterAutostart = false;
            _installAfterAutostartForce = false;
            _installAfterAutostartStart = false;
            _installAfterAutostartOpen = false;
            // A newer explicit action owns the phase now; do not let a stale phase-resolve
            // or start continuation overwrite it later.
            ClearPendingOwnerActions(false);

            // A previous npm run may have been interrupted. Force a clean reinstall so a
            // partial package directory is not mistaken for a working dependency.
            if (Installer.HasPending(_config)) force = true;

            if (_installAfterStop)
            {
                _installAfterStopForce = _installAfterStopForce || force;
                _installStartAfter = _installStartAfter || thenStart;
                _installOpenAfter = _installOpenAfter || thenOpen;
                return;
            }
            if (_phase == Phase.Installing) return;

            // The first probe can still be in flight (user clicked the menu immediately after
            // launch). Never run node/npm synchronously on the UI thread; queue the install and
            // let PollEnvironmentCheck start it when the probe result arrives.
            if (_probe == null)
            {
                ReleaseInstallUpdateLock();
                lock (_checkLock)
                {
                    _installAfterCheck = true;
                    _installAfterCheckForce = _installAfterCheckForce || force;
                    _installAfterCheckStart = _installAfterCheckStart || thenStart;
                    _installAfterCheckOpen = _installAfterCheckOpen || thenOpen;
                }
                BeginEnvironmentCheck(false, false);
                return;
            }

            // The Node.js watcher can observe a removal while the cached probe
            // still says Node is present. Never launch npm with the stale path.
            if (_nodePresenceKnown && !_nodePresent)
            {
                lock (_checkLock)
                {
                    _installAfterCheck = false;
                    _installAfterCheckForce = false;
                    _installAfterCheckStart = false;
                    _installAfterCheckOpen = false;
                }
                ReleaseInstallUpdateLock();
                _installUserRequested = false;
                // A live service can keep running with the already loaded Node.js.
                // Keep Running/RunningUnverified so Stop and Open remain usable; only
                // downgrade a stable stopped state to NeedsNode.
                if (_phase != Phase.Running && _phase != Phase.RunningUnverified
                    && _phase != Phase.PortConflict)
                {
                    _phase = Phase.NeedsNode;
                }
                UpdateUi();
                NotifyWarningOnce("needs-node-install",
                    L.T("notify.noNodeInstallTitle"),
                    L.T("notify.noNodeInstallBody", L.T("probe.issue.noNode")));
                return;
            }

            // A Node.js upgrade/reinstall can change the effective path. Refresh
            // the probe before running npm, then let PollEnvironmentCheck start
            // this install with the updated paths.
            if (_nodeProbeStale)
            {
                _nodeProbeStale = false;
                ReleaseInstallUpdateLock();
                lock (_checkLock)
                {
                    _installAfterCheck = true;
                    _installAfterCheckForce = _installAfterCheckForce || force;
                    _installAfterCheckStart = _installAfterCheckStart || thenStart;
                    _installAfterCheckOpen = _installAfterCheckOpen || thenOpen;
                }
                BeginEnvironmentCheck(false, false, 0, true);
                return;
            }

            ProbeResult probe = _probe;

            if (probe.NeedsNode)
            {
                ReleaseInstallUpdateLock();
                _installUserRequested = false;
                _phase = Phase.NeedsNode;
                UpdateUi();
                NotifyWarningOnce("needs-node-install",
                    L.T("notify.noNodeInstallTitle"),
                    L.T("notify.noNodeInstallBody", probe.NodeIssue()));
                return;
            }

            List<string> packages = Installer.PackagesToInstall(probe, _config, force);

            if (packages.Count == 0)
            {
                ReleaseInstallUpdateLock();
                // This can be reached after a stop-for-install if another process
                // installed the package in the meantime. Do not leave the install
                // restart intent behind for a later, unrelated failure/cancel.
                bool restore = _installRestartService;
                _installRestartService = false;
                _installStartAfter = false;
                _installOpenAfter = false;
                BeginEnvironmentCheck(thenStart || restore, thenOpen);
                return;
            }

            // The stop decision needs the port owner; probing it can take seconds, so it
            // runs in the background and the install continues when the result arrives.
            // Probe even in the Running phase: the port may have been taken over by an
            // unrelated process while the tray still believes it owns the service.
            if (Net.IsPortOpen(_port, 200))
            {
                ServiceProbe.Invalidate();
                InvalidateOwnerCheck();
                PortOwnerInfo owner = TakeOwnerCheck();
                if (owner == null)
                {
                    _installAfterOwnerCheck = true;
                    _installAfterOwnerCheckForce = force;
                    _installAfterOwnerCheckStart = thenStart;
                    _installAfterOwnerCheckOpen = thenOpen;
                    // The probe leaves _phase stable while it runs; publish the
                    // pending action so the menu busy gate and autostart/update
                    // checks cannot start a competing operation.
                    UpdateUi();
                    BeginOwnerCheck();
                    return;
                }
                ContinueBeginInstall(force, thenStart, thenOpen, owner);
                return;
            }
            ContinueBeginInstall(force, thenStart, thenOpen, null);
        }

        // An install can be aborted after the initial environment check but before
        // the Installing phase is entered. Leaving Phase.Checking in that case is a
        // dead end: PollPortSync does not handle Checking, and the menu actions are
        // disabled as busy. Move to a stable phase so Open/Start can retry.
        private void RecoverInstallAbortPhase()
        {
            if (_phase != Phase.Checking) return;
            _phase = Phase.Failed;
            UpdateUi();
        }

        // An install that discovered a foreign/ambiguous listener must not keep the
        // orange Checking state when it was started from the initial probe.
        private void MarkInstallPortConflict()
        {
            if (_phase == Phase.Starting || _phase == Phase.Stopping
                || _phase == Phase.Installing) return;
            // A tracked wrapper that is not the listener is stale once we have
            // proven the port belongs to a foreign process. Do not leave it
            // holding the package directory.
            KillTrackedServer();
            _phase = Phase.PortConflict;
            UpdateUi();
        }

        private void ContinueBeginInstall(bool force, bool thenStart, bool thenOpen, PortOwnerInfo owner)
        {
            if (ElevatedInstallUnsafe())
            {
                ReleaseInstallUpdateLock();
                _installUserRequested = false;
                NotifyWarningOnce("elevated-writable-install",
                    L.T("notify.elevatedWritableTitle"),
                    L.T("notify.elevatedWritableBody"));
                _phase = Phase.Failed;
                UpdateUi();
                return;
            }
            // The phase may have changed while the owner check ran. A dropped install
            // must not leave its cross-process update lock held.
            if (_phase == Phase.Starting || _phase == Phase.Stopping)
            {
                ReleaseInstallUpdateLock();
                // The service action won the race; record it instead of dropping the
                // user's request without a trace.
                _installUserRequested = false;
                try
                {
                    Updater.AppendLog(_config.UpdateLogFile,
                        "dependency update cancelled: the service started or stopped during the install request");
                }
                catch (Exception)
                {
                }
                return;
            }
            if (AutostartBusy())
            {
                // The autostart worker may have started while the owner probe was
                // in flight. Requeue the install instead of running npm against a
                // task/ACL operation.
                ReleaseInstallUpdateLock();
                BeginInstall(force, thenStart, thenOpen);
                return;
            }
            if (_installAfterStop)
            {
                _installAfterStopForce = _installAfterStopForce || force;
                _installStartAfter = _installStartAfter || thenStart;
                _installOpenAfter = _installOpenAfter || thenOpen;
                return;
            }
            if (_phase == Phase.Installing) return;

            // An update check/download can start while the owner probe is in flight
            // because the phase is still stable. Re-check before stopping the service
            // or starting npm; otherwise npm and the updater could overlap.
            if (UpdateBusy())
            {
                bool restore = _installRestartService;
                _installRestartService = false;
                _installStartAfter = false;
                _installOpenAfter = false;
                ReleaseInstallUpdateLock();
                _installUserRequested = false;
                NotifyWarning(L.T("notify.updateBusyTitle"), L.T("notify.updateBusyBody"));
                if (restore && _updateStage != UpdateStage.Applying)
                    RestoreServiceAfterInstall();
                else
                    RecoverInstallAbortPhase();
                return;
            }

            ProbeResult probe = _probe;
            if (probe == null)
            {
                ReleaseInstallUpdateLock();
                BeginEnvironmentCheck(thenStart, thenOpen);
                return;
            }
            if (probe.NeedsNode)
            {
                // The environment check can finish while the owner check runs; re-guard
                // here so an install queued before that result is not started anyway.
                ReleaseInstallUpdateLock();
                _installUserRequested = false;
                _phase = Phase.NeedsNode;
                UpdateUi();
                NotifyWarningOnce("needs-node-install",
                    L.T("notify.noNodeInstallTitle"),
                    L.T("notify.noNodeInstallBody", probe.NodeIssue()));
                return;
            }
            List<string> packages = Installer.PackagesToInstall(probe, _config, force);
            if (packages.Count == 0)
            {
                ReleaseInstallUpdateLock();
                bool restore = _installRestartService;
                _installRestartService = false;
                _installStartAfter = false;
                _installOpenAfter = false;
                BeginEnvironmentCheck(thenStart || restore, thenOpen);
                return;
            }

            // Serialize with the CLI install path and the update helper before stopping
            // the service. The lock is held through the stop and the npm run.
            if (!EnsureInstallUpdateLock())
            {
                bool restore = _installRestartService;
                _installRestartService = false;
                _installStartAfter = false;
                _installOpenAfter = false;
                _installUserRequested = false;
                if (restore && _updateStage != UpdateStage.Applying)
                    RestoreServiceAfterInstall();
                else
                    RecoverInstallAbortPhase();
                return;
            }

            // A failed or incomplete owner probe is not proof that the port is ours
            // (or foreign). Never run npm while a possibly-running service uses the
            // same package directory. Fail closed and let the user retry once the
            // listener can be identified.
            bool ownerCheckFailed = owner != null
                && (owner.CheckFailed || owner.ProbeIncomplete);
            bool foreignOwner = owner != null
                && (owner.ForeignUser || owner.ForeignSession);
            // A process tree started by this tray is still ours even if the
            // command line shows an old script path (for example after a Node/npm
            // prefix change while the old service was still listening).
            bool foreignPiWeb = owner != null && owner.IsPiWeb
                && !ServiceProbe.MatchesExpectedScript(owner, ExpectedPiWebScript(),
                    EffectiveNodePath())
                && !TrayOwnsPort(owner);
            if (ownerCheckFailed || foreignOwner || foreignPiWeb)
            {
                if (foreignPiWeb || foreignOwner)
                {
                    MarkInstallPortConflict();
                    ReleaseInstallUpdateLock();
                    _installUserRequested = false;
                    owner = null;
                    UpdateUi();
                    NotifyPortConflict();
                    return;
                }

                HandleOwnerCheckFailure(owner);
                if (owner.ProbeIncomplete)
                {
                    NotifyWarningOnce("owner-unverified",
                        L.T("notify.ownerCheckFailedTitle"),
                        L.T("notify.ownerCheckFailedBody", _port));
                }
                RecoverInstallAbortPhase();
                ReleaseInstallUpdateLock();
                _installUserRequested = false;
                owner = null;
                UpdateUi();
                return;
            }

            // Remember the requested intent before any stop: a service that was stopped on
            // purpose stays stopped after a menu-driven update, while a running service (or
            // an explicit start request) is started again. Only stop the listener when the
            // owner probe proves it is this installation (or the wrapper this tray owns).
            bool needsStop = owner != null
                ? ShouldStopServiceForInstall(_phase, true,
                    IsOurPiWeb(owner), TrayOwnsPort(owner))
                : (_phase == Phase.Running && !ownerCheckFailed);
            // A stop requested while the owner check was in flight is the latest
            // user intent; do not let the install overwrite it by starting the
            // service afterwards.
            bool userWantsStopped = _serviceStoppedByUser;
            _installStartAfter = (needsStop || thenStart) && !userWantsStopped;
            _installOpenAfter = thenOpen && !userWantsStopped;

            // npm cannot replace a globally installed package while its node process is
            // running. Stop pi-web first, then continue with the same requested mode.
            if (needsStop)
            {
                _installAfterStop = true;
                _installAfterStopForce = force;
                _installRestartService = !_serviceStoppedByUser;
                _pendingRestart = false;
                _pendingOpenBrowser = false;

                // The stop may have to wait for the background owner check; in that case
                // _phase is still unchanged here. Do not abort: the stop continuation
                // (ContinueStopServer -> Stopping -> PollStopping -> ContinueInstallAfterStop)
                // completes the hand-off, and a foreign owner aborts the install there.
                StopServer();
                if (_phase == Phase.Stopped) ContinueInstallAfterStop();
                else if (_phase != Phase.Stopping && !_stopAfterOwnerCheck) AbortInstallAfterStop(false);
                return;
            }

            Installer.ResetAbort();
            Installer.ResetProgress();
            _phase = Phase.Installing;
            _installStartedAt = DateTime.Now;
            _installTicks = 0;
            try
            {
                ShowInstallForm();
                lock (_installLock)
                {
                    _installDone = false;
                    _installResult = null;
                }
                UpdateUi();
                Notify(L.T("install.startTitle"),
                    L.T("install.startBody", string.Join(", ", packages.ToArray())));
            }
            catch (Exception ex)
            {
                AbortInstallStartup(ex);
                return;
            }

            _installWorkerRunning = true;
            Thread worker = new Thread(delegate ()
            {
                try
                {
                    InstallResult result;
                    try
                    {
                        result = Installer.Install(_config, probe, force, null);
                    }
                    catch (Exception ex)
                    {
                        result = new InstallResult();
                        result.Success = false;
                        result.Message = L.T("install.crashBody", ex.Message);
                    }
                    // Publish completion only after the form has stopped accepting
                    // a late cancel/close. PollInstall consumes the result later.
                    InstallForm form = _installForm;
                    if (form != null) form.MarkCompleted();
                    lock (_installLock)
                    {
                        _installResult = result;
                        _installDone = true;
                    }
                }
                finally
                {
                    _installWorkerRunning = false;
                }
            });
            worker.IsBackground = true;
            try
            {
                worker.Start();
            }
            catch (Exception ex)
            {
                _installWorkerRunning = false;
                InstallForm form = _installForm;
                if (form != null) form.MarkCompleted();
                lock (_installLock)
                {
                    InstallResult failed = new InstallResult();
                    failed.Success = false;
                    failed.Message = L.T("install.crashBody", ex.Message);
                    _installResult = failed;
                    _installDone = true;
                }
            }
        }

        private void PollInstall()
        {
            InstallResult result;
            lock (_installLock)
            {
                if (!_installDone) return;
                _installDone = false;
                result = _installResult;
            }

            bool cancelled = _installForm != null && _installForm.Cancelled;
            // The pending user request has been carried through to the install that
            // just finished; a later automatic install must not reuse it.
            _installUserRequested = false;
            bool restartService = _installRestartService;
            bool startAfter = _installStartAfter;
            bool openAfter = _installOpenAfter;
            bool pendingStart = _pendingStart;
            bool pendingStartOpen = _pendingStartOpen;
            _installRestartService = false;
            _installStartAfter = false;
            _installOpenAfter = false;
            _pendingStart = false;
            _pendingStartOpen = false;
            // npm has finished; the follow-up probe only reads state and may start the
            // service, so the installation lock can be released now.
            ReleaseInstallUpdateLock();
            CloseInstallForm();

            if (result == null)
            {
                bool depsMissing = _probe == null || !_probe.Ready;
                _phase = cancelled
                    ? (depsMissing ? Phase.NeedsDeps : Phase.Stopped)
                    : Phase.Failed;
                UpdateUi();
                // The user cancelled from the progress window; closing it was the
                // feedback, so no "installation cancelled" balloon is needed.
                if (restartService || pendingStart)
                    RestoreServiceAfterInstall(pendingStart && pendingStartOpen);
                return;
            }

            if (result.Success)
            {
                Notify(L.T("install.doneTitle"), result.Message);
                // The install process leaves the service stopped. Move out of Installing
                // before starting the follow-up probe; BeginEnvironmentCheck never
                // overwrites a service action.
                _phase = Phase.Stopped;
                // Re-probe before starting so paths and versions are current. Never
                // auto-install again from this follow-up: npm reported success; if a
                // package is still missing the user needs the explicit menu action, not
                // an endless install loop.
                BeginEnvironmentCheck(startAfter || pendingStart,
                    openAfter || pendingStartOpen, 0, true);
            }
            else if (cancelled)
            {
                bool depsMissing = _probe == null || !_probe.Ready;
                _phase = depsMissing ? Phase.NeedsDeps : Phase.Stopped;
                UpdateUi();
                if (restartService || pendingStart)
                    RestoreServiceAfterInstall(pendingStart && pendingStartOpen);
            }
            else
            {
                _phase = Phase.Failed;
                UpdateUi();
                NotifyError(L.T("install.failedTitle"), result.Message,
                    delegate { ShowLog(_config.InstallLogFile, L.T("log.installTitle")); });
                if (restartService || pendingStart)
                    RestoreServiceAfterInstall(pendingStart && pendingStartOpen);
            }
        }

        // Kept as a pure function so the install-stop decision stays testable; the owner
        // result now comes from the background owner check (ContinueBeginInstall).
        internal static bool ShouldStopServiceForInstall(Phase phase, bool portOpen,
            bool ownerIsPiWeb, bool ownedByTray)
        {
            // A closed port with a Running/Starting phase can still leave a tracked
            // wrapper behind; release it. When a listener exists, stop only the one
            // the owner probe identified as this installation (or this tray's child).
            if (!portOpen) return phase == Phase.Running || phase == Phase.Starting;
            return ownerIsPiWeb || ownedByTray;
        }

        private void ContinueInstallAfterStop()
        {
            if (!_installAfterStop) return;
            bool force = _installAfterStopForce;
            bool start = _installStartAfter;
            bool open = _installOpenAfter;
            _installAfterStop = false;
            _installAfterStopForce = false;
            BeginInstall(force, start, open);
        }

        private void AbortInstallAfterStop(bool notify)
        {
            if (!_installAfterStop) return;
            _installUserRequested = false;
            _installAfterStop = false;
            _installAfterStopForce = false;
            _installRestartService = false;
            _installStartAfter = false;
            _installOpenAfter = false;
            _installAfterAutostartStart = false;
            _installAfterAutostartOpen = false;
            ReleaseInstallUpdateLock();
            Updater.AppendLog(_config.UpdateLogFile, "dependency update cancelled: Pi Web is still running");
            if (notify && _phase != Phase.PortConflict)
            {
                NotifyWarning(L.T("notify.stopFailedTitle"), L.T("notify.stopFailedBody", _port));
            }
        }

        private bool EnsureInstallUpdateLock()
        {
            if (_installUpdateLock != null) return true;
            _installUpdateLock = OperationLock.TryAcquire(
                OperationLock.UpdateName(_config.BaseDir));
            if (_installUpdateLock != null) return true;
            NotifyWarning(L.T("notify.updateBusyTitle"), L.T("update.error.busy"));
            return false;
        }

        private void ReleaseInstallUpdateLock()
        {
            OperationLock operationLock = _installUpdateLock;
            _installUpdateLock = null;
            if (operationLock == null) return;
            try { operationLock.Dispose(); } catch (Exception) { }
        }

        // A service can run from the installed pi-web script even when the separate
        // Pi package is missing or its installation is disabled. Readiness for
        // starting the service must not be tied to ProbeResult.Ready.
        internal static bool CanStartServiceFromProbe(ProbeResult probe, Func<string, bool> fileExists)
        {
            if (probe == null || probe.NeedsNode || !probe.PiWebFound
                || string.IsNullOrEmpty(probe.PiWebScript) || fileExists == null)
            {
                return false;
            }
            try { return fileExists(probe.PiWebScript); }
            catch (Exception) { return false; }
        }

        private void RestoreServiceAfterInstall(bool openBrowser = false)
        {
            // The probe predates the install. A failed or cancelled npm run can have
            // left a half-written package, so never use that stale result to start the
            // service. Re-probe first; suppress auto-install so this recovery cannot
            // turn into an endless install loop.
            BeginEnvironmentCheck(true, openBrowser, 0, true);
        }

        private void AbortInstallStartup(Exception ex)
        {
            _installUserRequested = false;
            bool restore = _installRestartService;
            _installRestartService = false;
            _installStartAfter = false;
            _installOpenAfter = false;
            ReleaseInstallUpdateLock();
            CloseInstallForm();
            _phase = Phase.Failed;
            try
            {
                Updater.AppendLog(_config.UpdateLogFile,
                    "install UI startup failed: " + ex);
            }
            catch (Exception)
            {
            }
            try { UpdateUi(); } catch (Exception) { }
            try
            {
                NotifyError(L.T("install.failedTitle"),
                    L.T("install.crashBody", ex.Message));
            }
            catch (Exception)
            {
            }
            if (restore) RestoreServiceAfterInstall();
        }

        private void ShowInstallForm()
        {
            // A second request must resurface the existing progress window instead of
            // doing nothing while npm keeps running in the background.
            InstallForm existing = _installForm;
            if (existing != null)
            {
                BringInstallFormToFront(existing);
                return;
            }

            InstallForm form = new InstallForm();
            _installForm = form;
            form.FormClosed += delegate { _installForm = null; };
            form.Show();
            form.Activate();
            BringInstallFormToFront(form);
        }

        // A deferred install starts from the poll timer, where the tray no longer has
        // foreground rights, so Activate() alone can leave the window behind the
        // active window: npm runs while the user sees no window. An explicit click
        // therefore forces the window forward once. Automatic (startup) installs skip
        // this so they never steal focus from whatever the user is doing.
        private void BringInstallFormToFront(InstallForm form)
        {
            if (form == null) return;
            bool requested = _installUserRequested;
            _installUserRequested = false;
            if (!requested) return;
            try { Sys.BringToForeground(form.Handle); } catch (Exception) { }
        }

        private void CloseInstallForm()
        {
            InstallForm form = _installForm;
            _installForm = null;
            if (form == null) return;
            try { form.CloseFromOwner(); } catch (Exception) { }
            try { form.Dispose(); } catch (Exception) { }
        }

        private string InstallingLabel()
        {
            InstallProgress progress = Installer.Snapshot();
            TimeSpan elapsed = progress.Elapsed;
            if (_installStartedAt != DateTime.MinValue)
            {
                TimeSpan live = DateTime.Now - _installStartedAt;
                if (live > elapsed) elapsed = live;
            }

            string text = progress.StepCount > 0
                ? L.T("status.installingStep", progress.Step, progress.StepCount, FormatElapsed(elapsed))
                : L.T("status.installing", FormatElapsed(elapsed));
            string last = progress.LastLine;
            if (!string.IsNullOrEmpty(last))
            {
                string trimmed = last.Trim();
                if (trimmed.Length > 0 && trimmed.Length < 40 && !trimmed.StartsWith("npm http", StringComparison.OrdinalIgnoreCase))
                    text = L.T("status.installingWith", FormatElapsed(elapsed), trimmed);
            }
            return text;
        }

        private static string FormatElapsed(TimeSpan span)
        {
            if (span.TotalSeconds < 60) return L.T("time.seconds", (int)span.TotalSeconds);
            return L.T("time.minutes", (int)span.TotalMinutes, span.Seconds);
        }

        private void ConfirmInstall()
        {
            // A force install reinstalls every enabled package. Show the warning whenever
            // at least one of those packages already exists, not only when the whole
            // environment is ready (for example when only Pi is missing).
            bool existingPackage = _probe != null
                && (_probe.PiWebFound || (_config.InstallPi && _probe.PiCliFound));
            if (_probe != null && !_probe.NeedsNode && (_probe.Ready || existingPackage))
            {
                string title = L.T("install.confirmTitle");
                string body = L.T("install.confirmBody");
                DialogResult answer;
                BeginModal();
                try
                {
                    answer = MessageBox.Show(
                        body,
                        title,
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Question,
                        MessageBoxDefaultButton.Button2);
                }
                finally
                {
                    EndModal();
                }
                if (answer != DialogResult.Yes) return;
            }
            BeginInstall(true, false, false, true);
        }
    }
}
