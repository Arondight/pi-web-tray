// Pi Web Tray — environment and self checks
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
        // Pending owner-check continuations are part of the action gate too. They
        // leave the phase stable while a background netstat/HTTP probe runs, so
        // checking only the phase would let an install, update or autostart worker
        // race the continuation that is about to stop/start the service or run npm.
        private bool HasPendingOwnerAction()
        {
            return _installAfterOwnerCheck || _startAfterOwnerCheck
                || _stopAfterOwnerCheck;
        }

        private bool IsServiceActionInProgress()
        {
            return _phase == Phase.Starting || _phase == Phase.Stopping
                || _phase == Phase.Installing || HasPendingOwnerAction();
        }

        private void BeginEnvironmentCheck(bool thenStart, bool openBrowser)
        {
            BeginEnvironmentCheck(thenStart, openBrowser, 0, false);
        }

        // delayMs gives a login-time probe a moment: antivirus may still be scanning
        // node.exe and the profile/registry may not be fully ready right after logon.
        private void BeginEnvironmentCheck(bool thenStart, bool openBrowser, int delayMs)
        {
            BeginEnvironmentCheck(thenStart, openBrowser, delayMs, false);
        }

        private void BeginEnvironmentCheck(bool thenStart, bool openBrowser, int delayMs,
            bool suppressAutoInstall)
        {
            lock (_checkLock)
            {
                if (_checkRunning || _checkDone)
                {
                    // A check is already in flight or its result is waiting for the
                    // poll loop: remember the request instead of dropping the result,
                    // otherwise "install finished -> check -> start" can silently lose the start.
                    _checkPending = true;
                    _checkPendingThenStart = _checkPendingThenStart || thenStart;
                    _checkPendingOpenBrowser = _checkPendingOpenBrowser || openBrowser;
                    _checkPendingSuppressAutoInstall =
                        _checkPendingSuppressAutoInstall || suppressAutoInstall;
                    // The already-running check owns the result that will be consumed
                    // first. If Node.js was detected while it was in flight, that
                    // check must also respect the manual-install decision.
                    _checkSuppressAutoInstall =
                        _checkSuppressAutoInstall || suppressAutoInstall;
                    return;
                }

                // Do not overwrite a service action. A check requested during
                // Starting/Stopping/Installing is queued and consumed once the
                // action has reached a stable phase.
                if (IsServiceActionInProgress())
                {
                    _checkPending = true;
                    _checkPendingThenStart = _checkPendingThenStart || thenStart;
                    _checkPendingOpenBrowser = _checkPendingOpenBrowser || openBrowser;
                    _checkPendingSuppressAutoInstall =
                        _checkPendingSuppressAutoInstall || suppressAutoInstall;
                    return;
                }

                _checkRunning = true;
                _checkDone = false;
                _checkResult = null;
                _checkThenStart = thenStart;
                _checkOpenBrowser = openBrowser;
                _checkSuppressAutoInstall = suppressAutoInstall;
                _phase = Phase.Checking;
            }

            UpdateUi();

            Thread worker = new Thread(delegate ()
            {
                if (delayMs > 0)
                {
                    try { Thread.Sleep(delayMs); } catch (Exception) { }
                }

                ProbeResult result = null;
                try
                {
                    if (!ElevatedInstallUnsafe())
                        result = EnvironmentProbe.Detect(_config);
                }
                catch (Exception ex)
                {
                    // The notification tells the user to inspect update.log; make
                    // sure the probe failure is actually recorded there.
                    try
                    {
                        Updater.AppendLog(_config.UpdateLogFile,
                            "environment probe failed: " + ex);
                    }
                    catch (Exception)
                    {
                    }
                }

                // Probe the log-host child once, here in the background: StartServer needs
                // the answer, and the 3 s self-probe must not run on the UI thread.
                int logHostState = _logHostState;
                // Retry a previously failed probe on the next background check. A
                // transient antivirus/resource error must not permanently disable
                // redaction and rotation for the rest of the process lifetime.
                if (logHostState != 1)
                {
                    try { logHostState = LogHostAvailable() ? 1 : 0; }
                    catch (Exception) { }
                }

                lock (_checkLock)
                {
                    _checkResult = result;
                    _checkLogHostState = logHostState;
                    _checkRunning = false;
                    _checkDone = true;
                }
            });
            worker.IsBackground = true;
            try
            {
                worker.Start();
            }
            catch (Exception ex)
            {
                try
                {
                    Updater.AppendLog(_config.UpdateLogFile,
                        "could not start environment check worker: " + ex);
                }
                catch (Exception) { }
                lock (_checkLock)
                {
                    _checkRunning = false;
                    _checkResult = null;
                    _checkDone = true;
                }
            }
        }

        // The UI thread only consumes a flag set by WatchNodePresence. All FileInfo,
        // DirectoryInfo and registry PATH reads happen on the worker thread.
        private void PollNodePresence()
        {
            if (!_nodeWatching) return;
            if (_modalDepth > 0) return;
            // Leave the flag set while an update owns the process; restarting or installing
            // during an update could race with the helper that replaces the executable.
            if (UpdateBusy()) return;
            if (_nodePromptOpen) return;
            // Keep a pending change until the running environment probe finishes;
            // otherwise a Node.js installation that completes during the probe is lost.
            if (_phase == Phase.Checking) return;
            if (_exiting) return;
            bool changed = Interlocked.Exchange(ref _nodePresenceChanged, 0) != 0;
            if (changed)
            {
                RefreshNodeHealth();
                UpdateUi();
            }
            if (!_nodePresent) return;
            if (changed && _phase == Phase.NeedsNode)
            {
                if (!_nodePresenceNotified)
                {
                    _nodePresenceNotified = true;
                    Notify(L.T("notify.nodeDetectedTitle"),
                        L.T("notify.nodeDetectedBody", _installItem.Text));
                }
                // Do not install dependencies behind the user's back after they
                // installed Node.js themselves. Refresh the state and wait for an
                // explicit install/update menu action.
                _nodeReprobePending = false;
                BeginEnvironmentCheck(_autoStartService, _initialOpenBrowser, 0, true);
                return;
            }
            if (_phase == Phase.Running)
            {
                // A live service keeps working with the already-loaded Node.js.
                // Do not put it into Checking just to refresh paths; re-probe
                // before the next start instead.
                if (changed) _nodeProbeStale = true;
                return;
            }
            if (!changed && !_nodeReprobePending) return;
            if (DateTime.Now - _lastNodeReprobeAt > TimeSpan.FromSeconds(30))
            {
                // A present fingerprint can change without disappearing (Node.js
                // upgrade/reinstall or a different npm prefix). Refresh the cached
                // NodePath/PiWebScript while the service is not running.
                _nodeReprobePending = false;
                _lastNodeReprobeAt = DateTime.Now;
                BeginEnvironmentCheck(false, false, 0, true);
            }
            else
            {
                // Keep the change pending until the throttle window passes.
                _nodeReprobePending = true;
            }
        }

        // Keep a transient Node.js removal from looking like an uninstall while a running
        // service is still perfectly usable. The fingerprint watcher confirms absence over
        // several samples before raising the state.
        private void RefreshNodeHealth()
        {
            if (!_nodePresenceKnown || _exiting) return;

            if (_nodePresent)
            {
                if (_nodeMissingNotified)
                {
                    _nodeMissingNotified = false;
                    if (_phase != Phase.NeedsNode)
                        Notify(L.T("notify.nodeRestoredTitle"), L.T("notify.nodeRestoredBody"));
                }
                return;
            }

            if (_phase == Phase.Running) NotifyNodeMissingWhileRunning();
        }

        private void NotifyNodeMissingWhileRunning()
        {
            if (_nodeMissingNotified || _exiting) return;
            _nodeMissingNotified = true;
            NotifyWarning(L.T("notify.nodeMissingTitle"), L.T("notify.nodeMissingBody"));
        }

        private void StartNodePresenceMonitor()
        {
            StopNodePresenceMonitor();
            _nodeWatching = true;
            int generation = Interlocked.Increment(ref _nodeWatchGeneration);

            Thread worker = new Thread(delegate () { WatchNodePresence(generation); });
            worker.IsBackground = true;
            worker.Name = "pi-web-tray node watcher";
            try
            {
                worker.Start();
            }
            catch (Exception ex)
            {
                _nodeWatching = false;
                try
                {
                    Updater.AppendLog(_config.UpdateLogFile,
                        "could not start Node.js watcher: " + ex.Message);
                }
                catch (Exception) { }
            }
        }

        private void StopNodePresenceMonitor()
        {
            _nodeWatching = false;
            Interlocked.Increment(ref _nodeWatchGeneration);
            Interlocked.Exchange(ref _nodePresenceChanged, 0);
        }

        private bool NodeWatchActive(int generation)
        {
            return generation == Volatile.Read(ref _nodeWatchGeneration);
        }

        private void WatchNodePresence(int generation)
        {
            string lastSignature = null;
            while (NodeWatchActive(generation))
            {
                // A failed observation stays unknown (null), never "scanned and found
                // nothing": only a completed scan may feed the missing-sample debounce.
                string signature = null;
                try
                {
                    signature = EnvironmentProbe.NodePresenceSignature(_config);
                }
                catch (Exception)
                {
                }

                bool presenceChanged = _nodePresenceState.Update(signature);
                _nodePresent = _nodePresenceState.Present;
                _nodePresenceKnown = _nodePresenceState.Known;

                // A present fingerprint can change without disappearing (Node.js upgrade or
                // a different installation). Re-check it while waiting for Node.js, but a
                // first missing sample is only a debounce step, not a warning.
                bool presentNow = !string.IsNullOrEmpty(signature);
                bool signatureChanged = signature != null && lastSignature != null
                    && !string.Equals(signature, lastSignature, StringComparison.Ordinal);
                if (presenceChanged || (signatureChanged && presentNow))
                    Interlocked.Exchange(ref _nodePresenceChanged, 1);
                if (signature != null) lastSignature = signature;

                for (int i = 0; i < 10; i++)
                {
                    if (!NodeWatchActive(generation)) return;
                    try { Thread.Sleep(200); } catch (Exception) { return; }
                }
            }
        }

        private void PollEnvironmentCheck()
        {
            bool done;
            ProbeResult result = null;
            bool thenStart = false;
            bool openBrowser = false;
            bool suppressAutoInstall = false;
            int logHostState = -1;
            lock (_checkLock)
            {
                done = _checkDone;
                if (done)
                {
                    _checkDone = false;
                    result = _checkResult;
                    thenStart = _checkThenStart;
                    openBrowser = _checkOpenBrowser;
                    suppressAutoInstall = _checkSuppressAutoInstall;
                    _checkSuppressAutoInstall = false;
                    logHostState = _checkLogHostState;
                }
            }

            if (done)
            {
                if (logHostState >= 0) _logHostState = logHostState;

                ApplyCheckResult(result, thenStart, openBrowser, suppressAutoInstall);
                if (_exiting) return;
                // The result was deferred (or started a service/install). Leave the
                // queued install request in place for the next stable poll.
                if (IsServiceActionInProgress()) return;
            }

            // A request can be queued while no worker is running (for example when the
            // request arrived during Starting/Stopping). Process it once the state
            // machine is stable. The old early return on !_checkDone stranded such a
            // request forever.
            if (IsServiceActionInProgress()) return;

            // A menu click asked to install before the first probe had finished. The
            // request may also have been queued while a service action was in progress,
            // so evaluate it on every stable poll and keep it until a probe is available.
            bool installAfterCheck;
            bool installAfterCheckForce;
            bool installAfterCheckStart;
            bool installAfterCheckOpen;
            lock (_checkLock)
            {
                installAfterCheck = _installAfterCheck;
                installAfterCheckForce = _installAfterCheckForce;
                installAfterCheckStart = _installAfterCheckStart;
                installAfterCheckOpen = _installAfterCheckOpen;
            }
            if (installAfterCheck)
            {
                if (_phase == Phase.NeedsNode)
                {
                    lock (_checkLock)
                    {
                        _installAfterCheck = false;
                        _installAfterCheckForce = false;
                        _installAfterCheckStart = false;
                        _installAfterCheckOpen = false;
                    }
                }
                else if (_probe == null || _phase == Phase.Checking)
                {
                    bool busy;
                    lock (_checkLock) busy = _checkRunning || _checkDone;
                    if (busy) return;
                    // A probe started for this install is still pending (or a check was
                    // interrupted); wait for the fresh result instead of consuming the
                    // request with the previous probe's Node/npm paths.
                    if (_probe == null || _phase == Phase.Checking)
                        BeginEnvironmentCheck(installAfterCheckStart, installAfterCheckOpen);
                    return;
                }
                else
                {
                    lock (_checkLock)
                    {
                        _installAfterCheck = false;
                        _installAfterCheckForce = false;
                        _installAfterCheckStart = false;
                        _installAfterCheckOpen = false;
                    }
                    BeginInstall(installAfterCheckForce, installAfterCheckStart, installAfterCheckOpen);
                    if (IsServiceActionInProgress()) return;
                }
            }

            bool pending;
            bool pendingThenStart;
            bool pendingOpenBrowser;
            bool pendingSuppressAutoInstall;
            lock (_checkLock)
            {
                pending = _checkPending;
                pendingThenStart = _checkPendingThenStart;
                pendingOpenBrowser = _checkPendingOpenBrowser;
                pendingSuppressAutoInstall = _checkPendingSuppressAutoInstall;
                _checkPending = false;
                _checkPendingThenStart = false;
                _checkPendingOpenBrowser = false;
                _checkPendingSuppressAutoInstall = false;
            }
            if (pending)
                BeginEnvironmentCheck(pendingThenStart, pendingOpenBrowser, 0,
                    pendingSuppressAutoInstall);
        }

        private bool BlockForConfigurationIssue(ProbeResult result)
        {
            // Always validate the current configuration, not a snapshot stored in an
            // older probe result. A Settings save or a menu toggle can fix an invalid
            // ini value while the cached probe still carries the old error text.
            string issue = Installer.ConfigurationIssue(_config);
            if (string.IsNullOrEmpty(issue)) return false;

            lock (_checkLock)
            {
                _installAfterCheck = false;
                _installAfterCheckForce = false;
                _installAfterCheckStart = false;
                _installAfterCheckOpen = false;
            }
            _openWhenReady = false;
            _pendingRestart = false;
            _installUserRequested = false;
            // Invalid configuration blocks new work but must not stop or downgrade a
            // service that is already running with the previously loaded version.
            if (_phase != Phase.Running && _phase != Phase.RunningUnverified)
                _phase = Phase.NeedsDeps;
            UpdateUi();
            NotifyWarningOnce("config-invalid", L.T("notify.configInvalidTitle"), issue,
                delegate { ShowSettings(); });
            return true;
        }

        // Recompute the configuration-derived fields of the cached probe after a
        // Settings save or a menu preference write. When the invalid-configuration
        // block is lifted (or newly raised), apply the cached probe again so the
        // phase and menu actions recover without waiting for a full environment probe.
        private void RefreshConfigurationAfterChange(bool readinessChanged)
        {
            if (_config == null) return;
            string previousIssue = _probe != null && _probe.ConfigurationIssue != null
                ? _probe.ConfigurationIssue : "";
            if (_probe != null)
            {
                _probe.PiCliRequired = _config.InstallPi;
                EnvironmentProbe.ApplyInstallTag(_probe, _config);
            }
            if (_exiting) return;
            if (_updateStage == UpdateStage.Applying)
            {
                UpdateUi();
                return;
            }
            if (_probe == null)
            {
                if (readinessChanged && !IsServiceActionInProgress()
                    && _phase != Phase.Checking)
                    BeginEnvironmentCheck(false, false);
                else
                    UpdateUi();
                return;
            }
            string currentIssue = _probe.ConfigurationIssue ?? "";
            if (string.Equals(previousIssue, currentIssue, StringComparison.Ordinal)
                && !readinessChanged)
            {
                UpdateUi();
                return;
            }
            if (IsServiceActionInProgress() || _phase == Phase.Checking)
            {
                UpdateUi();
                return;
            }
            ApplyProbeResult(_probe);
        }

        private void ApplyCheckResult(ProbeResult result, bool thenStart, bool openBrowser,
            bool suppressAutoInstall)
        {
            // Never run node/npm or start a service from an elevated tray whose own
            // directory is writable by standard users. The background probe is skipped
            // in that case, so this is also the stable phase for the tray.
            if (ElevatedInstallUnsafe())
            {
                _phase = Phase.Failed;
                UpdateUi();
                NotifyWarningOnce("elevated-writable-install",
                    L.T("notify.elevatedWritableTitle"),
                    L.T("notify.elevatedWritableBody"));
                return;
            }

            // A service action started while the probe was in flight. Do not overwrite
            // Starting/Stopping/Installing; re-probe after the action reaches a stable
            // phase instead. This also prevents a second StartServer from launching a
            // competing node process.
            if (IsServiceActionInProgress())
            {
                lock (_checkLock)
                {
                    _checkPending = true;
                    _checkPendingThenStart = _checkPendingThenStart || thenStart;
                    _checkPendingOpenBrowser = _checkPendingOpenBrowser || openBrowser;
                    _checkPendingSuppressAutoInstall =
                        _checkPendingSuppressAutoInstall || suppressAutoInstall;
                }
                return;
            }

            if (result == null)
            {
                // A failed probe cannot satisfy a queued install. Clear the request;
                // otherwise PollEnvironmentCheck would start another probe forever
                // while _probe stays null.
                lock (_checkLock)
                {
                    _installAfterCheck = false;
                    _installAfterCheckForce = false;
                    _installAfterCheckStart = false;
                    _installAfterCheckOpen = false;
                }
                _nodePresenceNotified = false;
                // A failed probe is not evidence that a live service broke. Keep the
                // running service and let the phase poll verify its owner instead of
                // flashing a red error and disabling Stop.
                if (KeepRunningWhenListening(openBrowser))
                {
                    NotifyWarningOnce("env-check-failed",
                        L.T("notify.envCheckFailed"), L.T("notify.envCheckFailedBody"));
                    return;
                }
                _phase = Phase.Failed;
                UpdateUi();
                NotifyError(L.T("notify.envCheckFailed"), L.T("notify.envCheckFailedBody"));
                return;
            }

            if (IsStaleProbe(result, _probe))
            {
                try
                {
                    Updater.AppendLog(_config.UpdateLogFile,
                        "ignored an older environment check result");
                }
                catch (Exception)
                {
                }
                // The newer probe already owns the dependency state. Preserve an
                // explicit start request that was queued behind this check.
                if (thenStart) StartServer(openBrowser);
                return;
            }

            bool firstCheck = _firstCheck;

            _probe = result;
            RefreshOpenReport();
            // Keep NodePath as the user's configured value. The effective executable
            // discovered by the probe is used for starting/stopping the service and
            // must not be persisted by the settings dialog as an explicit override.
            _nodePresenceKnown = true;
            _nodePresent = result.NodeFound;
            if (!result.NeedsNode) _nodePresenceNotified = false;
            if (BlockForConfigurationIssue(result)) return;

            // A background probe must not downgrade a service that is still
            // listening. Pi is install-time only, and Node.js removal while a
            // service runs is reported separately by the presence watcher.
            if (KeepRunningWhenListening(openBrowser)) return;

            if (result.NeedsNode)
            {
                // An install queued behind this probe cannot run; do not execute it later
                // with stale force/start flags after Node.js has been installed.
                lock (_checkLock)
                {
                    _installAfterCheck = false;
                    _installAfterCheckForce = false;
                    _installAfterCheckStart = false;
                    _installAfterCheckOpen = false;
                }

                if (firstCheck && _firstCheckRetries < 2)
                {
                    // A login-time probe can lose a race with antivirus or profile setup
                    // and report a perfectly installed Node.js as missing. Re-probe twice
                    // before telling the user to install it.
                    _firstCheckRetries++;
                    _phase = Phase.Checking;
                    UpdateUi();
                    BeginEnvironmentCheck(thenStart, openBrowser,
                        _firstCheckRetries == 1 ? 2000 : 4000, suppressAutoInstall);
                    return;
                }

                _firstCheck = false;
                _firstCheckRetries = 0;

                _phase = Phase.NeedsNode;
                UpdateUi();
                if (firstCheck && _autoStartService)
                {
                    // A tray-only instance intentionally does not start Pi Web; keep it
                    // available for Settings and a later retry when Node.js is installed.
                    // A normal/start-no-open/autostart instance cannot do useful work
                    // without Node.js, so ask once and offer the download page.
                    ShowMissingNodePrompt(result);
                    return;
                }
                NotifyWarningOnce("needs-node",
                    L.T("notify.needsNodeTitle", ProbeResult.NodeMinimum),
                    L.T("notify.needsNodeBody", result.NodeIssue()));
                return;
            }

            _firstCheck = false;
            _firstCheckRetries = 0;

            bool versionMismatch = Installer.NeedsPiWebVersionInstall(result, _config);
            if (result.NeedsPiWeb || result.NeedsPiCli || versionMismatch)
            {
                // Auto-install is a startup behavior. A --tray-only instance must
                // not run npm or install packages just because it refreshed the
                // environment; the user can still choose Install/update service.
                if (_config.AutoInstall && !suppressAutoInstall && _autoStartService)
                {
                    // A manual install may already be queued behind this probe. It is
                    // satisfied by the auto-install start below, so consume its flags
                    // and carry its force/start/open intent into this install instead of
                    // running a second install after the follow-up check.
                    bool queuedForce;
                    bool queuedStart;
                    bool queuedOpen;
                    lock (_checkLock)
                    {
                        queuedForce = _installAfterCheckForce;
                        queuedStart = _installAfterCheckStart;
                        queuedOpen = _installAfterCheckOpen;
                        _installAfterCheck = false;
                        _installAfterCheckForce = false;
                        _installAfterCheckStart = false;
                        _installAfterCheckOpen = false;
                    }
                    BeginInstall(queuedForce, thenStart || queuedStart,
                        openBrowser || queuedOpen);
                    return;
                }
                // pi-web can run without the separately-installed Pi. If the
                // caller explicitly asked to start (or is restoring a service after
                // a cancelled install), do not strand a runnable service in
                // NeedsDeps just because Pi is absent.
                bool installQueued;
                lock (_checkLock) installQueued = _installAfterCheck;
                if (thenStart && !result.NeedsPiWeb && !versionMismatch
                    && !installQueued && CanStartServiceFromProbe(result, File.Exists))
                {
                    _phase = Phase.Stopped;
                    StartServer(openBrowser);
                    return;
                }
                _phase = Phase.NeedsDeps;
                UpdateUi();
                if (result.NeedsPiWeb)
                {
                    NotifyWarningOnce("needs-piweb",
                        L.T("notify.needsPiwebTitle"),
                        L.T("notify.needsPiwebBody"));
                }
                else if (result.NeedsPiCli)
                {
                    NotifyWarningOnce("needs-picli",
                        L.T("notify.needsPiCliTitle"),
                        L.T("notify.needsPiCliBody"));
                }
                else
                {
                    NotifyWarningOnce("needs-piweb-version",
                        L.T("notify.needsPiwebVersionTitle"),
                        L.T("notify.needsPiwebVersionBody",
                            string.IsNullOrEmpty(result.PiWebVersion)
                                ? L.T("probe.unknown") : result.PiWebVersion,
                            Installer.SafeTag(_config.InstallTag)));
                }
                return;
            }

            if (thenStart)
            {
                _phase = Phase.Stopped;
                StartServer(openBrowser);
                return;
            }

            _lastNotified = "";
            RequestResolveServicePhase();
            UpdateUi();
            if (_phase == Phase.PortConflict) NotifyPortConflict();
        }

        private void ShowMissingNodePrompt(ProbeResult result)
        {
            Version version = WindowsVersion.Current;
            bool community = NodeDownloads.UsesCommunityBuild(version);

            string url = NodeDownloads.UrlFor(version);
            // ForcedReason is only for the PI_WEB_TRAY_NO_NODE test hook. Do not
            // expose test-hook wording in the release prompt; show the normal
            // missing-Node explanation instead.
            string issue = string.IsNullOrEmpty(result.ForcedReason)
                ? result.NodeIssue()
                : L.T("probe.issue.noNode");
            string body = L.T("node.missingBody", issue, ProbeResult.NodeMinimum, url);
            if (community) body += "\r\n" + L.T("node.communityNote");

            DialogResult answer;
            _nodePromptOpen = true;
            BeginModal();
            try
            {
                using (NodePromptForm prompt = new NodePromptForm(
                    L.T("node.missingTitle"), body, true))
                {
                    answer = prompt.ShowDialog();
                }
            }
            finally
            {
                EndModal();
                _nodePromptOpen = false;
            }
            // Esc and the title-bar close button are not a request to exit the tray.
            // Only the explicit Exit button (No) stops the tray.
            if (answer == DialogResult.Ignore || answer == DialogResult.Yes
                || answer == DialogResult.Cancel || answer == DialogResult.None)
            {
                // Downloading must not shut the tray down: the user may install Node.js
                // while it is running, and the background watcher will continue.
                if (answer == DialogResult.Yes) OpenUrl(url);
                return;
            }

            // Stop only the process tree this tray started. Another pi-web instance
            // or a service from before the prompt is left alone.
            ExitWithoutStoppingService(true);
        }

        private void RunSelfCheck()
        {
            CheckForm open = _checkForm;
            if (open != null && !open.IsDisposed)
            {
                try { Sys.BringToForeground(open.Handle); } catch (Exception) { }
                return;
            }
            if (_selfCheckRunning) return;
            if (ElevatedInstallUnsafe())
            {
                NotifyWarning(L.T("notify.elevatedWritableTitle"),
                    L.T("notify.elevatedWritableBody"));
                return;
            }
            _selfCheckRunning = true;
            UpdateUi();
            try
            {
                // The report probes on its own background thread, so it can stay open
                // while the user opens another window or uses the menu.
                ProbeResult initial = _probe ?? new ProbeResult();
                CheckForm form = new CheckForm(_config, initial, _elevated, true);
                form.SetModal = delegate (bool opening)
                {
                    if (opening) BeginModal();
                    else EndModal();
                };
                _checkForm = form;
                form.FormClosed += delegate
                {
                    _checkForm = null;
                    // A form closed before its refresh finished has no new evidence.
                    ProbeResult latest = form.ProbeIsFresh ? form.Probe : null;
                    _selfCheckRunning = false;
                    form.Dispose();
                    UpdateUi();
                    if (latest != null)
                        RunAfterDialog(delegate { ApplyProbeResult(latest); });
                };
                ShowModeless(form);
            }
            catch (Exception ex)
            {
                _checkForm = null;
                _selfCheckRunning = false;
                UpdateUi();
                NotifyError(L.T("sc.title"), L.T("notify.selfCheckError", ex.Message));
            }
        }
    }
}
