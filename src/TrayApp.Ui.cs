// Pi Web Tray — menu actions and notifications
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
        // ---- network access operation (background -> UI thread) ----
        // A firewall change runs netsh (possibly through a UAC prompt) and can take
        // seconds or hang; it must not run on the UI thread. The operation holds the
        // same UpdateName lock as npm/update/autostart, so the existing busy gates
        // (ExitApp, ShowSettings, service start, the update helper) already refuse to
        // race it. The worker only runs netsh and writes the ini; the result is
        // consumed on the UI timer, which then updates state and restarts the service.
        private sealed class NetworkOpResult
        {
            internal bool Ok;
            internal string Error = "";
            internal bool PortRequiresStopped;
            internal bool PortBusy;
            internal bool ServiceRunning;
        }

        private readonly object _networkLock = new object();
        private bool _networkBusy;
        private bool _networkDone;
        private NetworkOpResult _networkResult;
        private Action<NetworkOpResult> _networkCompletion;
        private OperationLock _networkUpdateLock;

        // Real-time port availability for an open Settings window. The probe only
        // runs in phases where an unmanaged pi-web listener could still exist, and
        // is cancelled by generation when the phase/port changes again.
        private int _settingsPortProbeGeneration;
        private bool _settingsPortProbeRunning;
        private bool _settingsPortProbeHasResult;
        private Phase _settingsPortProbePhase = Phase.Checking;
        private int _settingsPortProbePort = -1;
        private bool _settingsPortProbeTracked;
        private bool _settingsPortProbeOpen;
        private bool _settingsPortProbeOwnerIsOurs;
        private DateTime _settingsPortProbeCompletedAt = DateTime.MinValue;

        private bool NetworkOperationBusy()
        {
            lock (_networkLock) return _networkBusy;
        }

        // work runs on a background thread; completion runs on the UI thread after the
        // installation lock is released. Returns false when the lock is unavailable.
        private bool BeginNetworkOperation(Func<NetworkOpResult> work,
            Action<NetworkOpResult> completion)
        {
            if (_exiting) return false;
            lock (_networkLock)
            {
                if (_networkBusy) return false;
            }
            OperationLock updateLock = OperationLock.TryAcquire(
                OperationLock.UpdateName(_config.BaseDir));
            if (updateLock == null)
            {
                NotifyWarning(L.T("notify.updateBusyTitle"), L.T("update.error.busy"));
                return false;
            }
            lock (_networkLock)
            {
                _networkUpdateLock = updateLock;
                _networkBusy = true;
                _networkDone = false;
                _networkResult = null;
                _networkCompletion = completion;
            }
            UpdateUi();
            Thread worker = new Thread(delegate ()
            {
                NetworkOpResult result;
                try { result = work(); }
                catch (Exception ex)
                {
                    result = new NetworkOpResult { Ok = false, Error = ex.Message };
                }
                if (result == null) result = new NetworkOpResult { Ok = false, Error = "" };
                lock (_networkLock)
                {
                    _networkResult = result;
                    _networkDone = true;
                }
            });
            worker.IsBackground = true;
            try
            {
                worker.Start();
            }
            catch (Exception ex)
            {
                lock (_networkLock)
                {
                    _networkResult = new NetworkOpResult { Ok = false, Error = ex.Message };
                    _networkDone = true;
                }
            }
            return true;
        }

        private void PollNetworkOperation()
        {
            NetworkOpResult result;
            Action<NetworkOpResult> completion;
            lock (_networkLock)
            {
                if (!_networkDone) return;
                // The completion may restart the service/tray; do not run it inside
                // an unrelated modal message loop. Keep the result pending.
                if (_modalDepth > 0) return;
                _networkDone = false;
                _networkBusy = false;
                result = _networkResult;
                _networkResult = null;
                completion = _networkCompletion;
                _networkCompletion = null;
            }
            // Release the installation lock before the completion runs so it can
            // restart the service/tray; those actions refuse to run while UpdateName
            // is held. Release and completion are consecutive on the UI thread, so no
            // queued action can interleave between them.
            ReleaseNetworkUpdateLock();
            UpdateUi();
            if (completion != null) completion(result);
        }

        private void ReleaseNetworkUpdateLock()
        {
            OperationLock updateLock;
            lock (_networkLock)
            {
                updateLock = _networkUpdateLock;
                _networkUpdateLock = null;
            }
            if (updateLock != null)
            {
                try { updateLock.Dispose(); } catch (Exception) { }
            }
        }

        private void UpdateUi()
        {
            string label;
            Color color;

            switch (_phase)
            {
                case Phase.Checking:
                    label = L.T("status.checking");
                    color = Icons.BusyColor;
                    break;
                case Phase.NeedsNode:
                    label = L.T("status.needsNode");
                    color = Icons.SetupColor;
                    break;
                case Phase.NeedsDeps:
                    label = L.T("status.needsDeps");
                    color = Icons.SetupColor;
                    break;
                case Phase.Installing:
                    label = InstallingLabel();
                    color = Icons.BusyColor;
                    break;
                case Phase.Starting:
                    label = L.T("status.starting", _port);
                    color = Icons.BusyColor;
                    break;
                case Phase.Running:
                    label = L.T("status.running", _port);
                    color = Icons.RunningColor;
                    break;
                case Phase.RunningUnverified:
                    label = L.T("status.unverified", _port);
                    color = Icons.BusyColor;
                    break;
                case Phase.Stopping:
                    label = L.T("status.stopping", _port);
                    color = Icons.BusyColor;
                    break;
                case Phase.Failed:
                    label = L.T("status.failed");
                    color = Icons.ErrorColor;
                    break;
                case Phase.PortConflict:
                    label = L.T("status.portConflict", _port);
                    color = Icons.ErrorColor;
                    break;
                default:
                    label = L.T("status.stopped");
                    color = Icons.StoppedColor;
                    break;
            }

            if (_phase == Phase.Running && _nodePresenceKnown && !_nodePresent)
                label += L.T("status.nodeMissing");

            bool updateBusy = UpdateBusy();
            if (updateBusy)
            {
                if (_updateStage == UpdateStage.Checking)
                {
                    label = L.T("update.status.checking");
                }
                else if (_updateStage == UpdateStage.Downloading)
                {
                    int percent = _updatePercent;
                    label = percent >= 0
                        ? L.T("update.status.downloadingPercent", percent)
                        : L.T("update.status.downloading");
                }
                else
                {
                    label = L.T("update.status.applying");
                }

                // Checking and downloading do not stop Pi Web. Keep the phase colour
                // (green while running) and put update progress in the tooltip/menu.
                // Only the apply stage stops and restarts the tray.
                if (_updateStage == UpdateStage.Applying) color = Icons.BusyColor;
            }

            if (_currentIcon == null || !_iconColor.Equals(color))
            {
                try
                {
                    // Icons are cached per colour by Icons.Create, so nothing is disposed here
                    _currentIcon = Icons.Create(color);
                    _iconColor = color;
                    _tray.Icon = _currentIcon;
                }
                catch (Exception)
                {
                    // GDI+ can fail on trimmed-down/server installs; never let a missing icon
                    // take down the tray state machine.
                    try { _tray.Icon = SystemIcons.Application; } catch (Exception) { }
                }
            }

            string suffix = _elevated ? L.T("status.admin") : "";
            try { _tray.Text = Shell.Clip(L.T("status.tooltip", label + suffix), 63); } catch (Exception) { }

            bool phaseRunning = _phase == Phase.Running || _phase == Phase.RunningUnverified;
            string statusText = (phaseRunning ? L.T("status.bulletOn") : L.T("status.bulletOff"))
                + label + (_elevated ? L.T("status.adminLong") : "");
            // The status line can contain the last npm output line. Keep the menu
            // readable for long localized strings and expose the full text as a tooltip.
            _statusItem.ToolTipText = statusText;
            // ToolStrip text treats '&' as a mnemonic marker. npm output and paths
            // can contain it; double it so the status remains verbatim.
            _statusItem.Text = Shell.Clip(statusText, 100).Replace("&", "&&");

            bool applying = _updateStage == UpdateStage.Applying;
            bool serviceBusy = IsServiceActionInProgress()
                || _phase == Phase.Checking;
            bool autostartBusy = AutostartBusy() || _autostartSyncing
                || Autostart.RepairRunning;
            bool busy = serviceBusy || updateBusy || autostartBusy || NetworkOperationBusy();
            SettingsForm settingsForm = _settingsForm;
            if (settingsForm != null && !settingsForm.IsDisposed)
            {
                settingsForm.SetBusy(SettingsBusy());
                UpdateSettingsPortChangeState(settingsForm, false);
            }
            bool running = _phase == Phase.Running || _phase == Phase.RunningUnverified;
            bool portConflict = _phase == Phase.PortConflict;
            bool versionMismatch = _probe != null
                && Installer.NeedsPiWebVersionInstall(_probe, _config);
            bool ready = _probe != null && _probe.Ready && !versionMismatch;
            // Pi and npm are install-time requirements; a runnable Pi Web can be
            // started without them. Pi installation itself can be disabled in
            // Settings. Keep the menu consistent with CanStartServiceFromProbe and
            // with the thenStart path in ApplyCheckResult.
            bool canRun = !versionMismatch
                && string.IsNullOrEmpty(Installer.ConfigurationIssue(_config))
                && CanStartServiceFromProbe(_probe, File.Exists);
            // A stopped tray can still have a probe that reports missing Pi Web or
            // Node.js. The Open action then installs/checks instead of starting, so
            // the label must reflect that instead of saying "Start service".
            bool needsSetup = (versionMismatch && !running)
                || _phase == Phase.NeedsNode || _phase == Phase.NeedsDeps
                || (!running && _probe != null
                    && (_probe.NeedsNode || _probe.NeedsPiWeb));
            bool trackedAlive = TrackedServerAlive();
            bool trackedStopAvailable = trackedAlive
                && (_phase == Phase.Stopped || _phase == Phase.Failed
                    || _phase == Phase.NeedsNode || _phase == Phase.NeedsDeps);

            _openItem.Text = running ? L.T("menu.open") : L.T("menu.startAndOpen");
            // Checking or downloading an update does not affect the running service.
            // Keep normal open/stop/restart actions available; only Applying is exclusive.
            _openItem.Enabled = !serviceBusy && !portConflict && !applying;
            _startItem.Enabled = !serviceBusy && !running && canRun && !portConflict
                && !applying && !autostartBusy;
            _stopItem.Enabled = (running || _phase == Phase.Starting || trackedStopAvailable)
                && !applying && !autostartBusy;
            _restartItem.Enabled = !serviceBusy && running && !applying && !autostartBusy;
            // The stop child still owns the package directory after the phase
            // becomes stable; do not let a new npm install race it.
            _installItem.Enabled = !busy && !_stopWorkerRunning;
            // When the service is installed the action updates/reinstalls it; when
            // it is missing the same action also has to install it. Keep the two
            // labels accurate instead of showing "update" for a clean install.
            _installItem.Text = ready
                ? L.T("menu.installAuto")
                : L.T("menu.installDeps");
            _updateItem.Enabled = !busy;
            _updateItem.Text = (updateBusy
                ? (_updateStage == UpdateStage.Checking
                    ? L.T("update.status.checking")
                    : L.T("menu.checkUpdatesBusy"))
                : (_availableRelease != null
                    ? L.T("menu.updateAvailable", _availableRelease.Version)
                    : L.T("menu.checkUpdates"))).Replace("&", "&&");

            if (_updateForm != null && updateBusy)
            {
                int formPercent = _updateStage == UpdateStage.Checking ? 0
                    : _updateStage == UpdateStage.Downloading ? _updatePercent : 100;
                bool canCancel = _updateStage == UpdateStage.Checking || _updateStage == UpdateStage.Downloading;
                _updateForm.SetState(label, formPercent, canCancel);
            }
            // These actions can open a modal dialog. While the update helper is
            // replacing files, opening one would make the updater close it again
            // before the tray can exit, so keep them unavailable.
            _nodeItem.Enabled = !applying;
            _networkItem.Text = L.T("menu.network");
            SetMenuCheckBox(_networkItem, _config.NetworkAccess);
            _networkItem.Enabled = !busy && !_stopWorkerRunning;
            if (_menuOpen) UpdateAutostartItems();
            _aboutItem.Enabled = !applying;
            _checkItem.Enabled = !busy && !_selfCheckRunning;
            _settingsItem.Enabled = !busy;
            _logsItem.Enabled = !applying;
            _installLogItem.Enabled = !applying && File.Exists(_config.InstallLogFile);
            _updateLogItem.Enabled = !applying && File.Exists(_config.UpdateLogFile);
            _copyUrlItem.Enabled = running;
            _shortcutItem.Enabled = !applying;
            _restartAdminItem.Visible = !_elevated;
            _restartAdminItem.Enabled = !_elevated && !busy;
            _restartStandardItem.Visible = _elevated;
            _restartStandardItem.Enabled = _elevated && !busy;
            // Applying replaces this executable and starts a helper that cannot be
            // cancelled safely. Exiting at that point would leave the update and the
            // service in an unpredictable state, so keep the action unavailable until
            // the updater itself calls ExitApp.
            _exitItem.Enabled = !applying && !autostartBusy;

            if (needsSetup) _openItem.Text = L.T("menu.setupFirst");
            if (portConflict) _openItem.Text = L.T("menu.portConflict");

            RefreshNodeHealth();
        }

        private bool TrackedServerAlive()
        {
            try { return _server != null && !_server.HasExited; }
            catch (Exception) { return false; }
        }

        private void OpenOrStart()
        {
            if (_exiting) return;
            // An explicit user start/open is a fresh recovery attempt. Without this,
            // three rapid failures would suppress AutoRestart even after the user
            // manually recovered the service.
            _autoRestartAttempts = 0;
            // Applying replaces the executable and restarts the tray; no service action
            // should begin during that short window. Checking/downloading is not exclusive.
            if (_updateStage == UpdateStage.Applying) return;
            if (UpdateBusy() && (_phase == Phase.NeedsDeps || _phase == Phase.PortConflict))
            {
                NotifyWarning(L.T("notify.updateBusyTitle"), L.T("notify.updateBusyBody"));
                return;
            }
            if (_phase == Phase.PortConflict)
            {
                // Informational: report it without a modal window and open Settings,
                // which is where the port can be changed.
                NotifyWarning(L.T("notify.portConflictTitle"),
                    L.T("notify.portConflictBody", _port));
                ShowSettings();
                return;
            }
            // This is an explicit user request. It overrides an earlier stop even
            // when the click only opens an already-running service. PortConflict is
            // handled above because it may just display Settings and does not prove
            // that a failed user stop should be forgotten.
            ClearServiceStopIntent();
            if (_phase == Phase.Running)
            {
                OpenBrowser();
                return;
            }
            if (_phase == Phase.RunningUnverified)
            {
                // The port is open but the owner could not be verified. Opening the
                // local URL is still useful; do not start a second service or claim
                // that the listener is ours.
                NotifyWarning(L.T("notify.ownerCheckFailedTitle"),
                    L.T("notify.ownerCheckFailedBody", _port));
                OpenBrowser();
                return;
            }
            if (_phase == Phase.Stopped && _probe != null
                && (_probe.NeedsPiWeb
                    || Installer.NeedsPiWebVersionInstall(_probe, _config)))
            {
                // The service may have been running when a self-check found the
                // package missing or a different exact version. Once it stops, a
                // click on Open should repair the dependency instead of only showing
                // a warning.
                if (UpdateBusy())
                {
                    NotifyWarning(L.T("notify.updateBusyTitle"), L.T("notify.updateBusyBody"));
                    return;
                }
                // Explicit start/open consent for the install that follows.
                BeginInstall(false, true, true, true);
                return;
            }
            if (_phase == Phase.Installing)
            {
                // Remember the open request until npm releases the package
                // directory instead of silently dropping a user launch.
                StartServer(true);
                return;
            }
            if (_phase == Phase.Checking)
            {
                // A click while the first probe is running should not be lost. Queue
                // an explicit start/open request behind the in-flight check instead.
                BeginEnvironmentCheck(true, true);
                return;
            }
            if (_phase == Phase.Starting)
            {
                // A silent start (autostart or post-update) may not have asked for a
                // browser. A click during Starting is an explicit request to open it
                // once the service is ready.
                _openWhenReady = true;
                return;
            }
            if (_phase == Phase.Stopping)
            {
                // Queue the request behind the stop. StartServer also handles a
                // stop-for-install, where the install's restore path owns the start.
                StartServer(true);
                return;
            }
            if (_phase == Phase.NeedsNode)
            {
                // The background watcher normally continues after Node.js is installed;
                // clicking the tray is also an explicit retry if that was missed.
                BeginEnvironmentCheck(true, true);
                return;
            }
            if (_phase == Phase.Failed)
            {
                // Re-probe first: the failure may have been a start timeout, not a broken
                // installation. ApplyCheckResult decides whether to retry install or start.
                BeginEnvironmentCheck(true, true);
                return;
            }
            if (_phase == Phase.NeedsDeps)
            {
                // The user clicked the icon, which counts as consent to install or repair
                if (_probe == null || _probe.NeedsNode) BeginEnvironmentCheck(true, true);
                else BeginInstall(false, true, true, true);
                return;
            }
            StartServer(true);
        }

        private void OpenBrowser()
        {
            try
            {
                Sys.OpenExternal("http://127.0.0.1:" + _port);
            }
            catch (Exception ex) { NotifyError(L.T("notify.noBrowser"), ex.Message); }
        }

        private void OpenNodeDownload()
        {
            Version version = WindowsVersion.Current;
            if (!NodeDownloads.UsesCommunityBuild(version))
            {
                OpenUrl(NodeDownloads.UrlFor(version));
                return;
            }

            using (NodePromptForm prompt = new NodePromptForm(
                L.T("node.communityTitle"), L.T("node.communityBody"),
                true, false, L.T("node.cancel")))
            {
                DialogResult answer;
                BeginModal();
                try { answer = prompt.ShowDialog(); }
                finally { EndModal(); }
                if (answer == DialogResult.Yes)
                    OpenUrl(NodeDownloads.UrlFor(version));
            }
        }

        private void OpenUrl(string url)
        {
            try
            {
                Sys.OpenExternal(url);
            }
            catch (Exception ex) { NotifyError(L.T("notify.noLink"), ex.Message + "\r\n" + url); }
        }

        private void ShowLog(string path, string title)
        {
            if (_exiting) return;
            if (UpdateBusy() && _updateStage == UpdateStage.Applying) return;
            try
            {
                if (PathSafety.ContainsReparsePoint(path))
                {
                    NotifyError(L.T("notify.openLogFailed"), L.T("update.error.unsafePath"));
                    return;
                }
                // Modeless and per file: several log viewers can be open at once, and
                // each one only reads with a share-friendly handle.
                LogForm form = new LogForm(path, title);
                _logForms.Add(form);
                form.FormClosed += delegate
                {
                    _logForms.Remove(form);
                    form.Dispose();
                };
                ShowModeless(form);
            }
            catch (Exception ex)
            {
                NotifyError(L.T("notify.openLogFailed"), ex.Message);
            }
        }

        private void ShowAbout()
        {
            if (_exiting) return;
            if (UpdateBusy() && _updateStage == UpdateStage.Applying) return;
            AboutForm open = _aboutForm;
            if (open != null && !open.IsDisposed)
            {
                try { Sys.BringToForeground(open.Handle); } catch (Exception) { }
                return;
            }
            AboutForm form = new AboutForm();
            _aboutForm = form;
            form.FormClosed += delegate
            {
                _aboutForm = null;
                form.Dispose();
            };
            ShowModeless(form);
        }

        // These stable phases can own the old port without a tracked _server
        // handle (for example a service that was already running when this tray
        // started). The Settings dialog must probe the listener before allowing a
        // port change in any of them; PortConflict is intentionally excluded
        // because changing the port is its resolution path.
        internal static bool NeedsListenerOwnerProbeForPortChange(Phase phase)
        {
            return phase == Phase.Stopped || phase == Phase.NeedsNode
                || phase == Phase.NeedsDeps || phase == Phase.Failed;
        }

        // A foreign listener on the old port must not prevent the user from choosing
        // a free port. Only a service phase that may still manage the old listener (or
        // a tracked wrapper that actually owns it) blocks the change; PortConflict is
        // explicitly allowed because changing the port is the resolution path.
        internal static bool CanApplyPortChange(Phase phase, bool oldPortListening,
            bool trackedServiceAlive, bool listenerIsOurs = false)
        {
            if (phase == Phase.Running || phase == Phase.RunningUnverified
                || phase == Phase.Starting || phase == Phase.Stopping
                || phase == Phase.Installing || phase == Phase.Checking)
            {
                return false;
            }
            // A listener can be ours even when this tray has no _server handle:
            // it may have attached to a service started by an older tray. Changing
            // the port while that listener is alive would leave the old service
            // running and make the CLI and the tray disagree.
            if (oldPortListening && listenerIsOurs && phase != Phase.PortConflict)
                return false;
            bool trackedServiceOwnsPort = oldPortListening && trackedServiceAlive;
            return !trackedServiceOwnsPort || phase == Phase.PortConflict;
        }

        // Runs on a background worker in the settings/network flows: probe one port
        // without reading the live _port field, so a settings change cannot race it.
        private bool ProbeListenerLooksOurs(int port, bool unknownIsOurs)
        {
            try
            {
                if (!Net.IsPortOpen(port, 200)) return false;
                ServiceProbe.Invalidate();
                PortOwnerInfo owner = ServiceProbe.Inspect(port, ExpectedPiWebScript());
                if (owner == null || owner.CheckFailed || owner.ProbeIncomplete)
                    return unknownIsOurs;
                return IsOurPiWeb(owner) || TrayOwnsPort(owner);
            }
            catch (Exception)
            {
                return unknownIsOurs;
            }
        }

        private bool SettingsBusy()
        {
            return _exiting || _updateStage == UpdateStage.Applying
                || IsServiceActionInProgress() || _phase == Phase.Checking
                || UpdateBusy() || NetworkOperationBusy()
                || AutostartOperationBusy() || _autostartSyncing
                || _stopWorkerRunning;
        }

        private bool CanSaveSettingsNow()
        {
            return !SettingsBusy() && !ForeignUpdateBusy();
        }

        private void ShowSettings()
        {
            if (_exiting) return;
            // Single instance: a repeated request brings the open dialog forward.
            SettingsForm open = _settingsForm;
            if (open != null && !open.IsDisposed)
            {
                try { Sys.BringToForeground(open.Handle); } catch (Exception) { }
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
            if (UpdateBusy() && _updateStage == UpdateStage.Applying) return;
            int previousPort = _port;
            bool installPiBefore = _config.InstallPi;
            string installTagBefore = _config.InstallTag;
            // A running/starting/stopping service owns the old port. Changing the
            // configured port without restarting the whole tray would make CLI
            // commands and the service state disagree, so require a stopped service.
            // Also check an external pi-web listener that this tray did not start;
            // otherwise the dialog would accept a port change and reject it only on OK.
            // These are the phases where a service can be alive without a tracked
            // _server handle. Assume the listener is ours until the background
            // owner probe proves otherwise, so the port field starts disabled and
            // the UI thread never waits for netstat/HTTP. UpdateUi keeps this state
            // current while the dialog stays open.
            _settingsPortProbeGeneration++;
            _settingsPortProbeRunning = false;
            _settingsPortProbeHasResult = false;
            bool allowPortChange = !NeedsListenerOwnerProbeForPortChange(_phase)
                && CanApplyPortChange(_phase, false,
                    TrackedServerAlive(), false);

            SettingsForm form = new SettingsForm(_config, allowPortChange, _elevated);
            form.CanSave = CanSaveSettingsNow;
            form.SetModal = delegate (bool opening)
            {
                if (opening) BeginModal();
                else EndModal();
            };
            form.SetBusy(SettingsBusy());
            _settingsForm = form;

            form.FormClosed += delegate
            {
                _settingsForm = null;
                _settingsPortProbeGeneration++;
                _settingsPortProbeRunning = false;
                _settingsPortProbeHasResult = false;
                bool saved = form.Saved;
                bool restartRequested = form.RestartRequested;
                form.Dispose();
                if (!saved) return;
                // The form is still unwinding its Close() call here; run the port and
                // restart work on a later message so it cannot re-enter that call.
                RunAfterDialog(delegate
                {
                    ApplySettingsResult(restartRequested, previousPort,
                        installPiBefore, installTagBefore);
                });
            };
            // Modeless: the tray menu and the other windows stay usable meanwhile.
            ShowModeless(form);
            UpdateSettingsPortChangeState(form, false);
        }

        // Keep the Settings port field in sync with the live service state. Phases
        // that always own the listener disable the field immediately; stable phases
        // that may have an unmanaged pi-web listener use a short background owner
        // probe, with generation checks discarding results from an older phase/port.
        private void UpdateSettingsPortChangeState(SettingsForm form, bool force)
        {
            if (form == null || form.IsDisposed || _config == null) return;
            Phase phase = _phase;
            int port = _port;
            bool trackedAlive = TrackedServerAlive();
            if (!NeedsListenerOwnerProbeForPortChange(phase))
            {
                _settingsPortProbeGeneration++;
                _settingsPortProbeRunning = false;
                _settingsPortProbeHasResult = false;
                form.SetPortChangeAllowed(CanApplyPortChange(phase, false, trackedAlive, false));
                return;
            }

            bool sameState = _settingsPortProbeHasResult
                && _settingsPortProbePhase == phase
                && _settingsPortProbePort == port
                && _settingsPortProbeTracked == trackedAlive;
            if (sameState && !force)
            {
                bool allowed = CanApplyPortChange(phase, _settingsPortProbeOpen,
                    trackedAlive, _settingsPortProbeOwnerIsOurs);
                if (allowed || DateTime.UtcNow - _settingsPortProbeCompletedAt
                        < TimeSpan.FromSeconds(2))
                {
                    form.SetPortChangeAllowed(allowed);
                    return;
                }
            }
            if (!force && _settingsPortProbeRunning
                && _settingsPortProbePhase == phase
                && _settingsPortProbePort == port
                && _settingsPortProbeTracked == trackedAlive)
            {
                return;
            }

            int generation = ++_settingsPortProbeGeneration;
            _settingsPortProbeRunning = true;
            _settingsPortProbeHasResult = false;
            _settingsPortProbePhase = phase;
            _settingsPortProbePort = port;
            _settingsPortProbeTracked = trackedAlive;
            // Stay conservative while a probe for a newly entered state is in flight.
            form.SetPortChangeAllowed(false);
            Thread worker = new Thread(delegate ()
            {
                // An inconclusive or failed probe must keep the port field disabled.
                bool portOpen = true;
                bool ownerIsOurs = true;
                try
                {
                    portOpen = Net.IsPortOpen(port, 200);
                    ownerIsOurs = portOpen && ProbeListenerLooksOurs(port, true);
                }
                catch (Exception) { }
                try
                {
                    form.BeginInvoke(new Action(delegate ()
                    {
                        if (form.IsDisposed || _settingsForm != form
                            || generation != _settingsPortProbeGeneration)
                            return;
                        _settingsPortProbeRunning = false;
                        _settingsPortProbeHasResult = true;
                        _settingsPortProbeOpen = portOpen;
                        _settingsPortProbeOwnerIsOurs = ownerIsOurs;
                        _settingsPortProbeCompletedAt = DateTime.UtcNow;
                        if (_phase != phase || _port != port) return;
                        form.SetPortChangeAllowed(CanApplyPortChange(_phase,
                            portOpen, TrackedServerAlive(), ownerIsOurs));
                    }));
                }
                catch (Exception)
                {
                }
            });
            worker.IsBackground = true;
            try { worker.Start(); }
            catch (Exception)
            {
                _settingsPortProbeRunning = false;
                form.SetPortChangeAllowed(false);
            }
        }

        // Post-save work of the settings dialog. Runs after the modeless form closed:
        // the port change may touch the firewall and save-and-restart restarts the tray.
        private void ApplySettingsResult(bool restartRequested, int previousPort,
            bool installPiBefore, string installTagBefore)
        {
            // Commit the new port once the firewall rule (if any) is in place.
            Action commitPort = delegate
            {
                // No usable service owns the old port. If a tracked wrapper
                // survived a failed start, release it before the tray starts
                // using a different port.
                KillTrackedServer();
                _port = _config.Port;
                // A probe for the old port may still be in flight. Drop it and
                // every action waiting for it; a stale result could make the
                // new port look running or conflicted.
                ClearPendingOwnerActions(false);
                _stopAfterOwnerCheck = false;
                InvalidateOwnerCheck();
                ServiceProbe.Invalidate();
                _lastOwnerCheck = DateTime.MinValue;
                _lastNotified = "";
                if (_phase == Phase.PortConflict) _phase = Phase.Stopped;
                if (!TrayState.Save(Sys.CurrentProcessId, _elevated, _port))
                {
                    NotifyWarningOnce("state-save",
                        L.T("notify.stateSaveTitle"),
                        L.T("notify.stateSaveBody", TrayState.Folder));
                }
                UpdateUi();
            };
            Action revertPort = delegate
            {
                _config.Port = previousPort;
                _config.ConfiguredPort = previousPort;
                if (!_config.SetValue("Port", previousPort.ToString()))
                    NotifyError(L.T("settings.title"), L.T("settings.saveFailed"));
            };
            // The settings tail runs after the port decision, which may be
            // asynchronous when a firewall rule must be updated first.
            Action<bool> finishSave = delegate (bool portRejected)
            {
                if (_config.AutoCheckUpdates)
                {
                    if (_autoUpdateCheckAt == DateTime.MinValue)
                        _autoUpdateCheckAt = DateTime.Now.AddSeconds(5);
                }
                else
                {
                    _autoUpdateCheckAt = DateTime.MinValue;
                }
                if (!_config.AutoRestart)
                {
                    _autoRestartAt = DateTime.MinValue;
                    _autoRestartAttempts = 0;
                }
                if (restartRequested)
                {
                    RestartTray();
                    return;
                }
                // Turning Pi installation on/off or changing an exact
                // InstallTag changes readiness without changing the installed
                // packages. Also refresh the cached probe when an invalid ini
                // value was corrected; do this even when the port part of this
                // save was rejected because the other settings were still written.
                bool readinessChanged = _config.InstallPi != installPiBefore
                    || !string.Equals(_config.InstallTag, installTagBefore,
                        StringComparison.Ordinal);
                RefreshConfigurationAfterChange(readinessChanged);
                if (!portRejected)
                    Notify(L.T("settings.savedTitle"), L.T("settings.savedBody"));
            };

            if (_exiting) return;
            if (_updateStage == UpdateStage.Applying)
            {
                // Saving raced the start of the apply phase (for example an
                // automatic check ticked between FormClosed and this deferred
                // action). Do not change the port under the helper's restart.
                revertPort();
                finishSave(true);
                return;
            }

            if (_config.Port != previousPort)
            {
                // The state can change while the settings window is open (for example
                // an auto-restart or a start signal). Never adopt a new port while
                // the service this tray started may still own the old one. A foreign
                // program on the old port must not block the configuration change:
                // changing the port is exactly how the user resolves a conflict.
                // Port/owner probes and netsh can block for seconds, so run them on
                // the network-operation worker and commit/revert on its completion.
                int newPort = _config.Port;
                bool networkAccess = _config.NetworkAccess;
                bool elevated = _elevated;
                Phase phaseAtApply = _phase;
                bool trackedAlive = TrackedServerAlive();
                bool started = BeginNetworkOperation(
                    delegate ()
                    {
                        bool currentOldPortListening = Net.IsPortOpen(previousPort, 200);
                        bool currentListenerIsOurs = false;
                        if (NeedsListenerOwnerProbeForPortChange(phaseAtApply)
                            && currentOldPortListening)
                        {
                            // Re-probe on the final commit path. The background probe
                            // only keeps the dialog responsive; ownership can change
                            // while the dialog is open.
                            currentListenerIsOurs = ProbeListenerLooksOurs(previousPort, true);
                        }
                        bool canApplyPort = CanApplyPortChange(phaseAtApply,
                            currentOldPortListening, trackedAlive, currentListenerIsOurs);
                        if (!canApplyPort)
                        {
                            return new NetworkOpResult { Ok = false, PortRequiresStopped = true };
                        }
                        if (networkAccess && Net.IsPortOpen(newPort, 200))
                        {
                            // Do not open the firewall for a port that is still
                            // owned by another program. The Settings dialog already
                            // warned that the new port is occupied; enable network
                            // access only after that port is free.
                            return new NetworkOpResult { Ok = false, PortBusy = true };
                        }
                        if (networkAccess)
                        {
                            // Network access keeps one rule for the current port.
                            // Update it before committing the port so a failed
                            // UAC/netsh operation does not leave a stale rule behind.
                            string firewallError;
                            bool ok = Firewall.Configure(true, newPort, elevated,
                                out firewallError);
                            return new NetworkOpResult { Ok = ok, Error = firewallError };
                        }
                        return new NetworkOpResult { Ok = true };
                    },
                    delegate (NetworkOpResult networkResult)
                    {
                        if (networkResult.Ok)
                        {
                            commitPort();
                            finishSave(false);
                        }
                        else
                        {
                            revertPort();
                            if (networkResult.PortRequiresStopped)
                            {
                                BeginModal();
                                try
                                {
                                    MessageBox.Show(L.T("settings.portRequiresStopped"),
                                        L.T("settings.title"),
                                        MessageBoxButtons.OK,
                                        MessageBoxIcon.Warning);
                                }
                                finally
                                {
                                    EndModal();
                                }
                            }
                            else if (networkResult.PortBusy)
                            {
                                NotifyError(L.T("network.failedTitle"),
                                    L.T("network.portBusy"));
                            }
                            else
                            {
                                NotifyError(L.T("network.failedTitle"),
                                    networkResult.Error);
                            }
                            finishSave(true);
                        }
                    });
                if (!started)
                {
                    // Another install/update owns the installation lock. Keep
                    // the old port rather than leaving ini and tray disagreeing.
                    revertPort();
                    finishSave(true);
                }
            }
            else
            {
                finishSave(false);
            }
        }

        // Save and restart asks ExitApp to start the replacement after any
        // update/install confirmation has succeeded.
        private void RestartTray()
        {
            if (_exiting) return;
            // The update helper is already replacing this executable. Starting a
            // second tray now would launch the old binary while files are changing.
            if (_updateStage == UpdateStage.Applying)
            {
                Notify(L.T("notify.restartCanceled"), L.T("notify.restartBusyBody"));
                return;
            }
            if (ElevatedInstallUnsafe())
            {
                NotifyWarning(L.T("notify.elevatedWritableTitle"),
                    L.T("notify.elevatedWritableBody"));
                return;
            }
            ExitApp(true);
        }

        // A settings restart must preserve the current service state. In particular,
        // an intentionally stopped service must not start again just because
        // AutoStart is enabled. Running: start the replacement service silently.
        // Stopped: keep the replacement tray-only.
        internal static string RestartArguments(bool serviceRunning)
        {
            return "--restart " + (serviceRunning ? "--start-no-open" : "--tray-only");
        }

        // The phase can temporarily be Checking/NeedsDeps/NeedsNode while a service
        // started by this tray is still alive. Preserve that service on restart too.
        // Runs on a background worker (network toggle), never on the UI thread.
        private bool ProbeServiceRunningForRestart(int port)
        {
            if (_phase == Phase.Running || _phase == Phase.RunningUnverified) return true;
            try { if (_server != null && !_server.HasExited) return true; }
            catch (Exception) { }

            // A tray started while Pi Web is already listening can still be in the
            // asynchronous Checking/Starting phase with no _server handle. Do not
            // choose --tray-only for this case: ExitApp will stop the existing
            // listener, and the replacement would then leave the service down.
            if (_phase == Phase.Checking || _phase == Phase.Starting)
            {
                try { return Net.IsPortOpen(port, 200); }
                catch (Exception) { }
            }

            // NeedsNode/NeedsDeps/Failed can still have an external listener that
            // belongs to pi-web (for example a service that was already running when
            // this tray started). Do not choose --tray-only for it. Treat an
            // inconclusive owner probe as "possibly ours": the old ExitApp will
            // verify again, and choosing --tray-only would leave a service it stops
            // permanently down.
            return ProbeListenerLooksOurs(port, true);
        }

        private bool StartRestartProcess(bool serviceRunning,
            out string errorTitle, out string errorBody)
        {
            errorTitle = "";
            errorBody = "";
            string arguments = RestartArguments(serviceRunning);

            if (_replaceWithStandardUser)
            {
                if (!Updater.StartStandardUserTray(Application.ExecutablePath,
                        arguments, _config.UpdateLogFile))
                {
                    errorTitle = L.T("notify.restartFailed");
                    errorBody = Application.ExecutablePath;
                    return false;
                }
                return true;
            }

            if (_replaceWithElevated)
            {
                Process elevated = Sys.RunElevatedProcess(Application.ExecutablePath,
                    arguments);
                if (elevated == null)
                {
                    errorTitle = L.T("notify.adminRestartFailed");
                    errorBody = L.T("notify.adminRestartFailedBody");
                    return false;
                }
                using (elevated)
                {
                    int verifiedPid;
                    string verifyError;
                    if (!Updater.WaitForStartedTrayProcess(elevated,
                            Application.ExecutablePath, 3000, 1000,
                            out verifiedPid, out verifyError))
                    {
                        StopUnverifiedChild(elevated);
                        errorTitle = L.T("notify.adminRestartFailed");
                        errorBody = L.T("notify.adminRestartFailedBody")
                            + (string.IsNullOrEmpty(verifyError) ? "" : " (" + verifyError + ")");
                        return false;
                    }
                }
                return true;
            }

            try
            {
                using (Process child = Sys.StartHidden(Application.ExecutablePath,
                    arguments, Application.StartupPath))
                {
                    if (child == null)
                    {
                        errorTitle = L.T("notify.restartFailed");
                        errorBody = Application.ExecutablePath;
                        return false;
                    }
                    // The replacement waits for this tray's mutex, so it cannot write
                    // its state file yet. Verify the new PID, image path and session
                    // stay healthy before this tray exits; on failure stop the child
                    // and keep the old tray alive instead of exiting into no tray.
                    int verifiedPid;
                    string verifyError;
                    if (!Updater.WaitForStartedTrayProcess(child,
                            Application.ExecutablePath, 3000, 1000,
                            out verifiedPid, out verifyError))
                    {
                        StopUnverifiedChild(child);
                        errorTitle = L.T("notify.restartFailed");
                        errorBody = Application.ExecutablePath
                            + (string.IsNullOrEmpty(verifyError) ? "" : " (" + verifyError + ")");
                        return false;
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                errorTitle = L.T("notify.restartFailed");
                errorBody = ex.Message;
                return false;
            }
        }

        private static void StopUnverifiedChild(Process child)
        {
            if (child == null) return;
            try
            {
                int pid = child.Id;
                if (pid <= 4) return;
                DateTime start;
                try { start = Sys.ProcessStartTime(pid); }
                catch (Exception) { start = DateTime.MinValue; }
                if (Sys.ProcessAlive(pid) || start != DateTime.MinValue)
                    Sys.KillTree(pid, start, child, true);
            }
            catch (Exception)
            {
            }
        }

        private void OpenFolder(string path)
        {
            if (_exiting) return;
            try
            {
                Directory.CreateDirectory(path);
                Sys.OpenExternal(path);
            }
            catch (Exception ex)
            {
                NotifyError(L.T("notify.openFolderFailed"), ex.Message + "\r\n" + path);
            }
        }

        private void OpenConfiguration()
        {
            if (_exiting) return;
            if (UpdateBusy() && _updateStage == UpdateStage.Applying) return;
            try
            {
                if (PathSafety.ContainsReparsePoint(_config.IniPath))
                {
                    NotifyError(L.T("notify.openConfigFailed"), L.T("update.error.unsafePath"));
                    return;
                }
                if (!File.Exists(_config.IniPath))
                {
                    // CreateNew prevents a swapped/dangling link at the ini name
                    // from redirecting this elevated write into another file.
                    FileStream stream = null;
                    try
                    {
                        stream = new FileStream(_config.IniPath, FileMode.CreateNew,
                            FileAccess.Write, FileShare.None);
                        if (!LogHost.HandleMatchesExpectedPath(stream, _config.IniPath))
                        {
                            stream.Dispose();
                            stream = null;
                            try { File.Delete(_config.IniPath); } catch (Exception) { }
                            return;
                        }
                    }
                    finally
                    {
                        if (stream != null)
                        {
                            try { stream.Dispose(); } catch (Exception) { }
                        }
                    }
                }
                // Protect a newly created file and repair an existing elevated
                // install whose ini is still owned by the user.
                if (!_config.ProtectInstallFile(_config.IniPath))
                {
                    NotifyError(L.T("notify.openConfigFailed"),
                        L.T("update.error.unsafePath"));
                    return;
                }
                // Resolve from the system directory too; the tray may be elevated and
                // must not pick up a notepad.exe from the current directory or PATH.
                using (Process notepad = Process.Start(Sys.SystemExecutable("notepad.exe"),
                    Shell.Quote(_config.IniPath)))
                {
                }
            }
            catch (Exception ex)
            {
                NotifyError(L.T("notify.openConfigFailed"), ex.Message);
            }
        }

        private void CopyUrl()
        {
            if (_exiting) return;
            try
            {
                string host = _config.NetworkAccess ? Net.LocalIPv4Address() : "";
                if (string.IsNullOrEmpty(host)) host = "127.0.0.1";
                string url = "http://" + host + ":" + _port;
                Clipboard.SetText(url);
                Notify(L.T("notify.urlCopiedTitle"), url);
            }
            catch (Exception ex)
            {
                NotifyError(L.T("notify.copyFailed"), ex.Message);
            }
        }

        private void ToggleNetworkAccess()
        {
            if (_exiting) return;
            // The network item is disabled during any update stage; refuse a toggle
            // here too so it cannot hold the installation lock against an apply.
            if (UpdateBusy()) return;
            if (NetworkOperationBusy()) return;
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
            if (_phase == Phase.Checking || IsServiceActionInProgress()
                || _stopWorkerRunning) return;

            bool enable = !_config.NetworkAccess;
            if (enable && _phase == Phase.PortConflict)
            {
                NotifyWarning(L.T("network.failedTitle"), L.T("network.portConflict"));
                return;
            }
            if (enable)
            {
                DialogResult answer;
                BeginModal();
                try
                {
                    answer = MessageBox.Show(
                        L.T("network.confirmBody"),
                        L.T("network.confirmTitle"),
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning,
                        MessageBoxDefaultButton.Button2);
                }
                finally
                {
                    EndModal();
                }
                if (answer != DialogResult.Yes) return;
            }

            int port = _port;
            bool elevated = _elevated;
            BeginNetworkOperation(
                delegate ()
                {
                    // The listener owner probe and netsh can take seconds; keep them
                    // off the UI thread. The phase can be stale between polls, so
                    // re-check that the listener is ours before opening the firewall.
                    if (enable && Net.IsPortOpen(port, 200)
                        && !ProbeListenerLooksOurs(port, false))
                    {
                        return new NetworkOpResult
                        {
                            Ok = false,
                            Error = L.T("network.portConflict")
                        };
                    }
                    string error;
                    if (!Firewall.Configure(enable, port, elevated, out error))
                    {
                        return new NetworkOpResult { Ok = false, Error = error };
                    }
                    // The installation lock serializes ini writers, so this write is
                    // safe off the UI thread. Do not leave the firewall and the saved
                    // setting disagreeing: undo the rule if the save fails.
                    if (!_config.SetValue("NetworkAccess", enable ? "1" : "0", false))
                    {
                        string undoError;
                        Firewall.Configure(!enable, port, elevated, out undoError);
                        return new NetworkOpResult
                        {
                            Ok = false,
                            Error = L.T("settings.saveFailed")
                        };
                    }
                    return new NetworkOpResult
                    {
                        Ok = true,
                        ServiceRunning = ProbeServiceRunningForRestart(port)
                    };
                },
                delegate (NetworkOpResult result)
                {
                    if (!result.Ok)
                    {
                        NotifyError(L.T("network.failedTitle"), result.Error);
                        UpdateUi();
                        return;
                    }
                    _config.NetworkAccess = enable;
                    Config.ClearIssue(_config, "NetworkAccess", "ini");
                    RefreshConfigurationAfterChange(false);
                    // The worker captured ServiceRunning before the UI could observe a
                    // crash or user stop. Only restart if the service is still active now.
                    bool stillRunning = !_serviceStoppedByUser
                        && (_phase == Phase.Running || _phase == Phase.RunningUnverified
                            || TrackedServerAlive());
                    if (result.ServiceRunning && stillRunning) RestartServer(false);
                    Notify(enable ? L.T("network.enabledTitle") : L.T("network.disabledTitle"),
                        enable ? L.T("network.enabledBody") : L.T("network.disabledBody"));
                });
        }

        private void RestartAsStandardUser()
        {
            if (_exiting || !_elevated) return;
            if (_updateStage == UpdateStage.Applying)
            {
                Notify(L.T("notify.restartCanceled"), L.T("notify.restartBusyBody"));
                return;
            }
            _replaceWithStandardUser = true;
            if (!ExitApp(true)) _replaceWithStandardUser = false;
        }

        private void RestartAsAdministrator()
        {
            if (_exiting || _elevated) return;
            // The update helper is already replacing this executable. A second
            // replacement would race the helper and could leave two trays fighting
            // over the mutex and port; the settings restart has the same guard.
            if (_updateStage == UpdateStage.Applying)
            {
                Notify(L.T("notify.restartCanceled"), L.T("notify.restartBusyBody"));
                return;
            }
            // Running the whole tray elevated from a user-writable directory would
            // let a same-user process replace the executable or a loaded resource. Also
            // refuse over-the-shoulder elevation from a standard-user account.
            if (!Autostart.IsAdministratorAccount())
            {
                NotifyWarning(L.T("notify.adminRestartTitle"), L.T("notify.adminAccountBody"));
                return;
            }
            if (Autostart.IsUserWritableInstall(Application.ExecutablePath))
            {
                // The same directory may still be made safe by taking ownership
                // and resetting its ACL. Reuse the administrator-autostart warning
                // form so manual elevation has the same Fix action instead of only
                // telling the user to move the program elsewhere.
                NotifyWarning(L.T("notify.adminRestartTitle"),
                    L.T("notify.adminRestartWritableBody"),
                    delegate
                    {
                        ShowAdminAutostartWarning(
                            L.T("notify.adminRestartTitle"),
                            L.T("notify.adminRestartFixDetails", Application.ExecutablePath),
                            false);
                    });
                return;
            }

            DialogResult answer;
            BeginModal();
            try
            {
                answer = MessageBox.Show(
                    L.T("notify.adminRestartBody"),
                    L.T("notify.adminRestartTitle"),
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2);
            }
            finally
            {
                EndModal();
            }
            if (answer != DialogResult.Yes) return;

            // Start the elevated child only after ExitApp's update/install prompts
            // have been accepted. The child uses --restart and waits for this tray
            // to release the mutex, so it cannot race the old service still closing.
            _replaceWithElevated = true;
            if (!ExitApp(true))
            {
                _replaceWithElevated = false;
            }
        }

        private void CreateDesktopShortcut()
        {
            if (_exiting) return;
            if (_elevated)
            {
                // WScript.Shell is resolved through COM; do not load a user-controlled
                // COM registration with the tray's elevated token.
                NotifyWarning(L.T("notify.shortcutAdminTitle"),
                    L.T("notify.shortcutAdminBody"));
                return;
            }

            object shell = null;
            object shortcut = null;
            try
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                // Match the product name shown in the executable and About window.
                string path = Path.Combine(desktop, Program.AppName + ".lnk");

                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null)
                {
                    NotifyError(L.T("notify.createFailed"), L.T("notify.noShell"));
                    return;
                }
                shell = Activator.CreateInstance(shellType);

                // Do not silently overwrite an unrelated shortcut that happens to
                // have our product name. Only replace a link that points at this
                // executable, or after an explicit confirmation.
                if (File.Exists(path)
                    && !ShortcutTargetsExecutable(shellType, shell, path))
                {
                    DialogResult answer;
                    BeginModal();
                    try
                    {
                        answer = MessageBox.Show(
                            L.T("notify.shortcutExistsBody", path),
                            L.T("notify.shortcutExistsTitle"),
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

                shortcut = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { path });
                if (shortcut == null)
                    throw new InvalidOperationException(L.T("notify.shortcutCreateFailed"));

                Type shortcutType = shortcut.GetType();
                shortcutType.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { Application.ExecutablePath });
                shortcutType.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { _config.BaseDir });
                shortcutType.InvokeMember("IconLocation", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { Application.ExecutablePath + ",0" });
                shortcutType.InvokeMember("Description", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { Program.AppName });
                shortcutType.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, shortcut, null);

                // Remove the shortcut created by older releases, but only when it still
                // points at this executable; other shortcuts on the desktop are not ours.
                RemoveOwnedShortcut(shellType, shell, Path.Combine(desktop, "Pi Web.lnk"));

                Notify(L.T("notify.shortcutCreated"), path);
            }
            catch (Exception ex)
            {
                NotifyError(L.T("notify.createFailed"), ex.Message);
            }
            finally
            {
                ReleaseComObject(shortcut);
                ReleaseComObject(shell);
            }
        }

        private static bool ShortcutTargetsExecutable(Type shellType, object shell, string path)
        {
            object link = null;
            try
            {
                link = shellType.InvokeMember("CreateShortcut",
                    System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { path });
                if (link == null) return false;
                object target = link.GetType().InvokeMember("TargetPath",
                    System.Reflection.BindingFlags.GetProperty, null, link, null);
                return string.Equals(Convert.ToString(target),
                    Application.ExecutablePath, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                ReleaseComObject(link);
            }
        }

        private static void RemoveOwnedShortcut(Type shellType, object shell, string path)
        {
            object legacy = null;
            try
            {
                if (!File.Exists(path)) return;
                legacy = shellType.InvokeMember("CreateShortcut",
                    System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { path });
                if (legacy == null) return;

                object target = legacy.GetType().InvokeMember("TargetPath",
                    System.Reflection.BindingFlags.GetProperty, null, legacy, null);
                if (!string.Equals(Convert.ToString(target),
                        Application.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
            catch (Exception)
            {
                return;
            }
            finally
            {
                ReleaseComObject(legacy);
            }

            try { File.Delete(path); } catch (Exception) { }
        }

        private static void ReleaseComObject(object value)
        {
            if (value == null || !Marshal.IsComObject(value)) return;
            try { Marshal.ReleaseComObject(value); } catch (Exception) { }
        }

        private void Notify(string title, string body)
        {
            EnqueueNotification(title, body, ToolTipIcon.Info, 5000, null);
        }

        private void Notify(string title, string body, Action onClick)
        {
            EnqueueNotification(title, body, ToolTipIcon.Info, 5000, onClick);
        }

        private void NotifyWarning(string title, string body)
        {
            EnqueueNotification(title, body, ToolTipIcon.Warning, 8000, null);
        }

        private void NotifyWarning(string title, string body, Action onClick)
        {
            EnqueueNotification(title, body, ToolTipIcon.Warning, 8000, onClick);
        }

        private void NotifyError(string title, string body)
        {
            EnqueueNotification(title, body, ToolTipIcon.Error, 8000, null);
        }

        private void NotifyError(string title, string body, Action onClick)
        {
            EnqueueNotification(title, body, ToolTipIcon.Error, 8000, onClick);
        }

        private void EnqueueNotification(string title, string body, ToolTipIcon icon,
            int timeout, Action onClick)
        {
            if (_exiting) return;
            TrayNotification notification = new TrayNotification();
            notification.Title = title;
            notification.Body = body;
            notification.Icon = icon;
            notification.Timeout = timeout;
            notification.OnClick = onClick;
            _notifications.Enqueue(notification);
            ShowNextNotification();
        }

        private void ShowNextNotification()
        {
            if (_currentNotification != null || _exiting) return;
            while (_notifications.Count > 0)
            {
                TrayNotification notification = _notifications.Dequeue();
                if (!Notifications.Show(_tray, notification.Title, notification.Body,
                        notification.Icon, notification.Timeout))
                {
                    continue;
                }
                _currentNotification = notification;
                _currentNotificationAt = DateTime.Now;
                return;
            }
        }

        private void CompleteNotification()
        {
            _currentNotification = null;
            ShowNextNotification();
        }

        // WinForms does not always raise BalloonTipClosed on every Windows release.
        // Give the shell time to hide the balloon, then advance the queue.
        private void PollNotifications()
        {
            if (_currentNotification == null) return;
            int timeout = _currentNotification.Timeout + 5000;
            if (DateTime.Now - _currentNotificationAt >
                TimeSpan.FromMilliseconds(timeout))
            {
                CompleteNotification();
            }
        }

        private void NotifyWarningOnce(string key, string title, string body)
        {
            if (_lastNotified == key) return;
            _lastNotified = key;
            NotifyWarning(title, body);
        }

        private void NotifyWarningOnce(string key, string title, string body, Action onClick)
        {
            if (_lastNotified == key) return;
            _lastNotified = key;
            NotifyWarning(title, body, onClick);
        }
    }
}
