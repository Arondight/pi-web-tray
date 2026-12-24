// Pi Web Tray — the tray itself
//
// One state machine drives everything:
//
//   Checking --> NeedsNode   (only the user can help here: install Node.js)
//            --> NeedsDeps --> Installing ----+
//            --> Stopped   --> Starting      +--> Running --> Stopping --> Stopped
//                                            \--> Failed
//
// Every slow operation (env probe, npm install, schtasks, stopping the service) runs on a background
// thread; the UI thread polls for the result and updates the controls (WinForms controls are thread-affine).
// The partial files (TrayApp.Service.cs, TrayApp.Update.cs, ...) split the state-machine
// sections; this file keeps the fields, constructor and poll loop.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace PiWebTray
{
    internal enum Phase
    {
        Checking,
        NeedsNode,
        NeedsDeps,
        Installing,
        Starting,
        Running,
        RunningUnverified,
        Stopping,
        Stopped,
        Failed,
        PortConflict
    }

    internal enum UpdateStage
    {
        None,
        Checking,
        Downloading,
        Applying
    }

    internal sealed partial class TrayApp : ApplicationContext
    {
        private const int StartTimeoutSeconds = 180;
        private const long MaxLogBytes = 4 * 1024 * 1024;

        // A service must stay up this long before its restart counter is reset; shorter
        // runs are treated as the same crash loop (see ScheduleAutoRestart).
        private const int StableRunSeconds = 60;

        private readonly Config _config;
        private readonly bool _elevated;
        private readonly bool _autoStartService;
        private readonly bool _initialOpenBrowser;
        private readonly Mutex _mutex;
        private int _port;

        private readonly NotifyIcon _tray = new NotifyIcon();
        private readonly ContextMenuStrip _menu = new ContextMenuStrip();
        private readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer();
        private readonly EventWaitHandle _openSignal;
        private readonly EventWaitHandle _startSignal;
        private readonly EventWaitHandle _stopSignal;
        private readonly EventWaitHandle _installStopSignal;
        private readonly EventWaitHandle _quitSignal;
        private readonly EventWaitHandle _quitKeepServiceSignal;

        private readonly ToolStripMenuItem _statusItem;
        private readonly ToolStripMenuItem _openItem;
        private readonly ToolStripMenuItem _startItem;
        private readonly ToolStripMenuItem _stopItem;
        private readonly ToolStripMenuItem _restartItem;
        private readonly ToolStripMenuItem _installItem;
        private readonly ToolStripMenuItem _updateItem;
        private readonly ToolStripMenuItem _nodeItem;
        private readonly ToolStripMenuItem _networkItem;
        private readonly ToolStripMenuItem _checkItem;
        private readonly ToolStripMenuItem _settingsItem;
        private readonly ToolStripMenuItem _logsItem;
        private readonly ToolStripMenuItem _installLogItem;
        private readonly ToolStripMenuItem _updateLogItem;
        private readonly ToolStripMenuItem _copyUrlItem;
        private readonly ToolStripMenuItem _shortcutItem;
        private readonly ToolStripMenuItem _restartAdminItem;
        private readonly ToolStripMenuItem _restartStandardItem;
        private readonly ToolStripMenuItem _autostartItem;
        private readonly ToolStripMenuItem _adminAutostartItem;
        private readonly ToolStripMenuItem _aboutItem;
        private readonly ToolStripMenuItem _exitItem;
        private readonly Image _checkboxCheckedImage;
        private readonly Image _checkboxUncheckedImage;
        private readonly Image _logsPlaceholderImage;
        private bool _menuOpen;

        private Process _server;
        // The working directory the tracked service was actually started with.
        // The service must still be stopped with its original directory even if
        // the launch environment changes before a restart.
        private string _serviceWorkingDir;
        private InstallForm _installForm;
        // Modeless tray windows. Each is created once and activated again on a repeated
        // request, so two windows for the same purpose cannot exist. Log viewers are
        // per file and may coexist.
        private SettingsForm _settingsForm;
        private AboutForm _aboutForm;
        private CheckForm _checkForm;
        private AdminAutostartWarningForm _adminWarningForm;
        private readonly List<LogForm> _logForms = new List<LogForm>();

        private Phase _phaseValue = Phase.Checking;
        // Central choke point for every phase change. The setter records the
        // transition so the implicit state machine has an audit trail and one place
        // to grow validation. Call-site reads/writes of _phase are unchanged.
        private Phase _phase
        {
            get { return _phaseValue; }
            set
            {
                Phase previous = _phaseValue;
                _phaseValue = value;
                if (previous != value) _phaseTrace.Record(previous, value);
            }
        }
        private readonly PhaseTrace _phaseTrace = new PhaseTrace(64);
        private ProbeResult _probe;
        private bool _firstCheck = true;
        private int _firstCheckRetries;
        private Color _iconColor = Color.Empty;
        private Icon _currentIcon;
        private string _lastNotified = "";
        private DateTime _lastTrayClickAt = DateTime.MinValue;

        // Balloons are serialized so a click always belongs to the balloon that is
        // currently visible. NotifyIcon has no per-balloon callback identity, and a
        // single action field is overwritten by every later notification.
        private sealed class TrayNotification
        {
            internal string Title;
            internal string Body;
            internal ToolTipIcon Icon;
            internal int Timeout;
            internal Action OnClick;
        }

        private readonly Queue<TrayNotification> _notifications = new Queue<TrayNotification>();
        private TrayNotification _currentNotification;
        private DateTime _currentNotificationAt;

        // environment probe (background -> UI thread)
        private readonly object _checkLock = new object();
        private bool _checkRunning;
        private bool _checkDone;
        private ProbeResult _checkResult;
        private bool _checkThenStart;
        private bool _checkOpenBrowser;
        private bool _checkPending;
        private bool _checkPendingThenStart;
        private bool _checkPendingOpenBrowser;
        private bool _checkSuppressAutoInstall;
        private bool _checkPendingSuppressAutoInstall;
        private bool _installAfterCheck;
        private bool _installAfterCheckForce;
        private bool _installAfterCheckStart;
        private bool _installAfterCheckOpen;
        private bool _installAfterStop;
        private bool _installAfterStopForce;
        // A menu/auto install that arrived while an autostart UAC/task operation was
        // running. It is replayed after that operation releases the busy gate.
        private bool _installAfterAutostart;
        private bool _installAfterAutostartForce;
        private bool _installAfterAutostartStart;
        private bool _installAfterAutostartOpen;
        // A install requested while a pi-web stop child still owns the package
        // directory. Replayed only after _stopWorkerRunning clears.
        private bool _installAfterStopWorker;
        private bool _installAfterStopWorkerForce;
        private bool _installAfterStopWorkerStart;
        private bool _installAfterStopWorkerOpen;
        // True while an install the user explicitly asked for is still pending. The
        // progress window is brought to the front when it finally starts, because a
        // deferred install begins from the poll timer, where the tray no longer has
        // foreground rights. Automatic (startup) installs leave this false so they
        // never steal focus.
        private bool _installUserRequested;
        private bool _installRestartService;   // a running service was stopped and must come back
        private bool _installStartAfter;       // start the service after a successful install
        private bool _installOpenAfter;        // open the browser once that service is ready
        // The update lock must stay held while the install worker is still winding
        // down after ExitApp calls Installer.Abort().
        private volatile bool _installWorkerRunning;

        // install (background -> UI thread)
        private readonly object _installLock = new object();
        private bool _installDone;
        private InstallResult _installResult;
        private DateTime _installStartedAt = DateTime.MinValue;
        private int _installTicks;
        // Cross-process lock held from the stop-for-install step until npm finishes.
        // The CLI and the update helper use the same lock so npm and file replacement
        // cannot touch the installation at the same time.
        private OperationLock _installUpdateLock;

        // service control
        private bool _openWhenReady;
        // An explicit open request that is waiting for the background port-owner
        // check to prove that the existing listener belongs to this installation.
        private bool _openWhenResolved;
        private bool _pendingRestart;
        private bool _pendingOpenBrowser;
        // A start request can arrive while the service is still stopping or while a
        // dependency install is running. Keep it until the action reaches a stable
        // phase instead of consuming and dropping the signal.
        private bool _pendingStart;
        private bool _pendingStartOpen;
        // A start requested while another process owns OperationLock.UpdateName.
        // The CLI sends its own start signal after releasing the lock, but the
        // update helper still holds it while it launches the replacement tray.
        // Retry instead of dropping that start request (see RetryPendingStartAfterUpdate).
        private readonly PendingStartAfterUpdate _pendingStartAfterUpdate = new PendingStartAfterUpdate();
        private bool _serviceStoppedByUser;
        // Set only for an explicit user stop (menu or --stop signal) that has an
        // active service to stop. Consumed once the stop completes or is superseded,
        // so internal stops for install, update, restart and exit stay quiet.
        private bool _notifyUserStopOnComplete;
        private bool _exiting;
        // Set only for the ExitApp call made by the updater after its helper has
        // started. Every other exit during Applying is refused: the helper cannot be
        // cancelled safely and may already be replacing files.
        private bool _exitForUpdateApply;
        // Set when ExitApp already cancelled the update helper, ended the update
        // state and notified the user after its confirmation gate failed. The
        // update callback must not repeat that cleanup or show a second dialog.
        private bool _updateExitGateFailureHandled;
        // A quit signal can be processed by the timer while an exit confirmation is
        // already open. Refuse a nested ExitApp instead of stacking dialogs or exiting
        // behind the first prompt.
        private bool _exitPromptOpen;
        // Set only while ExitApp is replacing this tray with an elevated one. The
        // replacement uses --restart, so it waits for this tray to finish stopping
        // the old service instead of racing an elevated takeover against the port.
        private bool _replaceWithElevated;
        // Set only while ExitApp is replacing this tray with a standard-user one.
        private bool _replaceWithStandardUser;
        // A timer tick can be delivered while OnTick is showing a modal dialog
        // (MessageBox or the missing-Node prompt). Never run a second state-machine
        // pass inside that nested message loop.
        private bool _tickRunning;
        // Depth of application-modal dialogs. Automatic environment/install actions
        // and a completed update check are paused while a dialog is open; an in-flight
        // update download/apply, explicit stop/start signals and the service phase
        // polls still run.
        private int _modalDepth;
        private bool _cleaned;
        private DateTime _startDeadline;
        private DateTime _stopDeadline;
        private DateTime _lastSignalHandled = DateTime.MinValue;
        private DateTime _stopEscalatedAt = DateTime.MinValue;
        private volatile bool _stopWorkerRunning;
        private volatile int _stopWorkerGeneration;
        // The stop worker changes this flag from its background thread. Observe the
        // true -> false transition on the UI timer so controls disabled while it was
        // running are enabled even when the phase itself did not change.
        private bool _stopWorkerUiWasRunning;
        // Held while the background pi-web stop command runs. The CLI install path
        // waits for this lock after the port closes before starting npm.
        private OperationLock _stopWorkerLock;
        private int _stopOwnerCheckFailures;
        private DateTime _autoRestartAt = DateTime.MinValue;
        private int _autoRestartAttempts;
        private DateTime _runningSince = DateTime.MinValue;
        private DateTime _lastOwnerCheck = DateTime.MinValue;
        private DateTime _lastNodeReprobeAt = DateTime.MinValue;
        // A present Node signature changed while the service was running. Do not
        // put the live service into the Checking phase; re-probe before the next
        // start instead.
        private bool _nodeProbeStale;

        // The report window performs its own background refresh; this flag only
        // prevents opening a second report or re-entering the menu action.
        private bool _selfCheckRunning;
        // The first-run missing-Node prompt is modal; auto actions must not run
        // behind it. The flag is cleared after ShowDialog returns.
        private bool _nodePromptOpen;

        // autostart operation (background -> UI thread)
        private readonly object _autoLock = new object();
        private bool _autoBusy;
        private bool _autoDone;
        private string _autoMessage;
        private bool _autoError;
        private int _revertAdminAutostart = -1; // -1 = no revert, 0/1 = previous value
        // The update lock is acquired on the UI thread and held until the autostart
        // worker finishes. A plain availability check left a window in which an
        // update helper or npm install could start after the check.
        private OperationLock _autostartUpdateLock;

        // update (background -> UI thread)
        private readonly object _updateLock = new object();
        private bool _updateBusy;
        private bool _updateDone;
        private UpdateStage _updateStage = UpdateStage.None;
        private ReleaseInfo _updateRelease;
        private ReleaseInfo _availableRelease;
        private bool _updateSilent;
        private int _updateGeneration;
        private UpdateForm _updateForm;
        private DateTime _autoUpdateCheckAt = DateTime.MinValue;
        private DateTime _updateBackupCleanupAt = DateTime.MinValue;
        private volatile bool _updateBackupCleanupRunning;
        private string _updateStaging;
        private string _updateError;
        private UpdateCancellation _updateCancellation;
        private string _updateHelperGatePath;
        private bool _updateHelperGateSignaled;
        private bool _restartAfterUpdate;
        private bool _updateStartedWithServiceRunning;
        private volatile int _updatePercent = -1;
        private int _updateTicks;
        private int _portPollTicks;

        // Node.js presence watcher (background thread -> UI thread). The worker only reads
        // local files and the registry PATH; the UI thread consumes a single flag and never
        // performs the fingerprint itself.
        private int _nodeWatchGeneration;
        private bool _nodeWatching;
        private bool _nodePresenceNotified;
        private bool _nodeMissingNotified;
        private bool _nodeReprobePending;
        private int _nodePresenceChanged;
        private readonly NodePresenceState _nodePresenceState = new NodePresenceState();
        private volatile bool _nodePresent;
        private volatile bool _nodePresenceKnown;

        private readonly object _taskCacheLock = new object();
        private bool _taskCache;
        private DateTime _taskCacheAt = DateTime.MinValue;
        private bool _taskRefreshRunning;
        private bool _taskRefreshDone;

        // port ownership probe (background -> UI thread): ServiceProbe.Inspect can block
        // for seconds (a netstat child process plus an HTTP fallback that fires exactly
        // when a privileged or foreign process holds the port). The UI thread only
        // requests checks and consumes finished results; it never waits for one.
        private readonly object _ownerLock = new object();
        private bool _ownerCheckRunning;
        private bool _ownerCheckDone;
        private PortOwnerInfo _ownerCheckResult;
        private int _ownerCheckGeneration;

        // Actions that wait for an owner-check result; recorded on the UI thread and
        // delivered by DispatchOwnerCheck once the background check has finished.
        private bool _stopAfterOwnerCheck;
        private bool _startAfterOwnerCheck;
        private bool _startAfterOwnerCheckOpen;
        private bool _resolveAfterOwnerCheck;
        private bool _installAfterOwnerCheck;
        private bool _installAfterOwnerCheckForce;
        private bool _installAfterOwnerCheckStart;
        private bool _installAfterOwnerCheckOpen;

        // log-host availability: probed once in the background together with the
        // environment check, because the 3 s self-probe must not run on the UI thread
        // on every service start
        private volatile int _logHostState = -1;   // -1 unknown, 0 unavailable, 1 available
        private int _checkLogHostState = -1;       // handed over by the check worker

        // readiness: "port accepts connections" is not the same as "the app answers HTTP"
        private readonly object _readyLock = new object();
        private int _readyResult;
        private bool _readyCheckRunning;
        // Incremented whenever a new service start supersedes an in-flight
        // HTTP readiness probe. A stale worker must not mark the new service
        // ready before it answers HTTP.
        private int _readyGeneration;

        internal TrayApp(Config config, bool elevated, Mutex mutex, bool startServer,
            bool openBrowserOnStart)
        {
            _config = config;
            _elevated = elevated;
            _autoStartService = startServer;
            _initialOpenBrowser = openBrowserOnStart;
            _mutex = mutex;
            _port = config.Port;

            bool created;
            _openSignal = new EventWaitHandle(false, EventResetMode.AutoReset, Instance.OpenSignalName, out created);
            _startSignal = new EventWaitHandle(false, EventResetMode.AutoReset, Instance.StartSignalName, out created);
            _stopSignal = new EventWaitHandle(false, EventResetMode.AutoReset, Instance.StopSignalName, out created);
            _installStopSignal = new EventWaitHandle(false, EventResetMode.AutoReset, Instance.InstallStopSignalName, out created);
            _quitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, Instance.QuitSignalName, out created);
            _quitKeepServiceSignal = new EventWaitHandle(false, EventResetMode.AutoReset,
                Instance.QuitKeepServiceSignalName, out created);

            _checkboxCheckedImage = TrayMenuCheckBoxImages.Create(true);
            _checkboxUncheckedImage = TrayMenuCheckBoxImages.Create(false);
            _logsPlaceholderImage = TrayMenuCheckBoxImages.CreateBlank();
            _menu.ImageScalingSize = TrayMenuCheckBoxImages.ImageSize();

            _statusItem = new ToolStripMenuItem(L.T("status.checkingShort"));
            _statusItem.Enabled = false;

            _openItem = new ToolStripMenuItem(L.T("menu.open"));
            _openItem.Font = new Font(_menu.Font, FontStyle.Bold);
            _openItem.Click += delegate { OpenOrStart(); };

            _startItem = new ToolStripMenuItem(L.T("menu.start"));
            _startItem.Click += delegate { _autoRestartAttempts = 0; StartServer(false); };

            _stopItem = new ToolStripMenuItem(L.T("menu.stop"));
            _stopItem.Click += delegate { StopServerFromUser(); };

            _restartItem = new ToolStripMenuItem(L.T("menu.restart"));
            _restartItem.Click += delegate { RestartServer(false); };

            _installItem = new ToolStripMenuItem(L.T("menu.installDeps"));
            _installItem.Click += delegate { ConfirmInstall(); };

            _updateItem = new ToolStripMenuItem(L.T("menu.checkUpdates"));
            _updateItem.Click += delegate
            {
                if (_availableRelease != null && !UpdateBusy()) OfferUpdate(_availableRelease);
                else BeginUpdateCheck(false);
            };

            _nodeItem = new ToolStripMenuItem(L.T("menu.node"));
            _nodeItem.Click += delegate { OpenNodeDownload(); };

            _networkItem = new ToolStripMenuItem(L.T("menu.network"));
            _networkItem.Image = _config.NetworkAccess
                ? _checkboxCheckedImage : _checkboxUncheckedImage;
            _networkItem.ImageScaling = ToolStripItemImageScaling.None;
            _networkItem.Click += delegate { ToggleNetworkAccess(); };

            _checkItem = new ToolStripMenuItem(L.T("menu.selfCheck"));
            _checkItem.Click += delegate { RunSelfCheck(); };

            _settingsItem = new ToolStripMenuItem(L.T("menu.settings"));
            _settingsItem.Click += delegate { ShowSettings(); };

            ToolStripMenuItem logItem = new ToolStripMenuItem(L.T("menu.serverLog"));
            logItem.Click += delegate { ShowLog(_config.LogFile, L.T("log.serverTitle")); };

            _installLogItem = new ToolStripMenuItem(L.T("menu.installLog"));
            _installLogItem.Click += delegate { ShowLog(_config.InstallLogFile, L.T("log.installTitle")); };

            _updateLogItem = new ToolStripMenuItem(L.T("menu.updateLog"));
            _updateLogItem.Click += delegate { ShowLog(_config.UpdateLogFile, L.T("log.updateTitle")); };

            // The submenu sizes its image-margin column and row height from the
            // images its items carry. A transparent placeholder the size of a
            // checkbox makes the log items align with the main menu's text instead
            // of sitting flush-left in shorter rows.
            logItem.Image = _logsPlaceholderImage;
            logItem.ImageScaling = ToolStripItemImageScaling.None;
            _installLogItem.Image = _logsPlaceholderImage;
            _installLogItem.ImageScaling = ToolStripItemImageScaling.None;
            _updateLogItem.Image = _logsPlaceholderImage;
            _updateLogItem.ImageScaling = ToolStripItemImageScaling.None;

            _logsItem = new ToolStripMenuItem(L.T("menu.logs"));
            _logsItem.DropDownItems.Add(logItem);
            _logsItem.DropDownItems.Add(_installLogItem);
            _logsItem.DropDownItems.Add(_updateLogItem);
            // The logs submenu is a separate ToolStripDropDownMenu. Copy the
            // main menu's image-margin settings so its layout matches.
            ToolStripDropDownMenu logsMenu = _logsItem.DropDown as ToolStripDropDownMenu;
            if (logsMenu != null)
            {
                logsMenu.ImageScalingSize = _menu.ImageScalingSize;
                logsMenu.ShowImageMargin = true;
                logsMenu.ShowCheckMargin = false;
            }

            ToolStripMenuItem folderItem = new ToolStripMenuItem(L.T("menu.folder"));
            folderItem.Click += delegate { OpenFolder(_config.BaseDir); };

            ToolStripMenuItem dataFolderItem = new ToolStripMenuItem(L.T("menu.dataFolder"));
            dataFolderItem.Click += delegate { OpenFolder(_config.OutputDir); };

            ToolStripMenuItem configItem = new ToolStripMenuItem(L.T("menu.config"));
            configItem.Click += delegate { OpenConfiguration(); };

            _copyUrlItem = new ToolStripMenuItem(L.T("menu.copyUrl"));
            _copyUrlItem.Click += delegate { CopyUrl(); };

            _shortcutItem = new ToolStripMenuItem(L.T("menu.shortcut"));
            _shortcutItem.Click += delegate { CreateDesktopShortcut(); };

            _autostartItem = new ToolStripMenuItem(L.T("menu.autostart"));
            _autostartItem.Image = _checkboxUncheckedImage;
            _autostartItem.ImageScaling = ToolStripItemImageScaling.None;
            _autostartItem.Click += delegate { ToggleAutostart(); };

            _adminAutostartItem = new ToolStripMenuItem(L.T("menu.adminAutostart"));
            _adminAutostartItem.Image = _config.AutostartAdmin
                ? _checkboxCheckedImage : _checkboxUncheckedImage;
            _adminAutostartItem.ImageScaling = ToolStripItemImageScaling.None;
            _adminAutostartItem.Click += delegate { ToggleAdminAutostart(); };

            _restartAdminItem = new ToolStripMenuItem(L.T("menu.restartAdmin"));
            // Disable immediately in an elevated process; do not wait for the first
            // environment-check UpdateUi(), because the menu may be opened before it.
            _restartAdminItem.Visible = !_elevated;
            _restartAdminItem.Enabled = !_elevated;
            _restartAdminItem.Click += delegate { RestartAsAdministrator(); };

            _restartStandardItem = new ToolStripMenuItem(L.T("menu.restartStandard"));
            _restartStandardItem.Visible = _elevated;
            _restartStandardItem.Enabled = _elevated;
            _restartStandardItem.Click += delegate { RestartAsStandardUser(); };

            _aboutItem = new ToolStripMenuItem(L.T("menu.about"));
            _aboutItem.Click += delegate { ShowAbout(); };

            _exitItem = new ToolStripMenuItem(L.T("menu.exit"));
            _exitItem.Click += delegate { ExitApp(); };

            _menu.Items.Add(_statusItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_openItem);
            _menu.Items.Add(_startItem);
            _menu.Items.Add(_stopItem);
            _menu.Items.Add(_restartItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_installItem);
            _menu.Items.Add(_nodeItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_checkItem);
            _menu.Items.Add(_settingsItem);
            _menu.Items.Add(_logsItem);
            _menu.Items.Add(dataFolderItem);
            _menu.Items.Add(folderItem);
            _menu.Items.Add(configItem);
            _menu.Items.Add(_copyUrlItem);
            _menu.Items.Add(_shortcutItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_networkItem);
            _menu.Items.Add(_autostartItem);
            _menu.Items.Add(_adminAutostartItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_restartAdminItem);
            _menu.Items.Add(_restartStandardItem);
            _menu.Items.Add(_updateItem);
            _menu.Items.Add(_aboutItem);
            _menu.Items.Add(_exitItem);

            // ToolStripMenuItem normally paints a check mark only when checked.
            // Use native checkbox images for the three stateful items so an
            // unchecked item still shows an empty box.
            _menu.ShowImageMargin = true;
            _menu.ShowCheckMargin = false;
            SetMenuCheckBox(_networkItem, _config.NetworkAccess);
            SetMenuCheckBox(_autostartItem, false);
            SetMenuCheckBox(_adminAutostartItem, _config.AutostartAdmin);

            // Re-read the real system state whenever the menu opens (cached, so the menu stays responsive).
            // Keep refreshing the stateful items while the menu remains open, because
            // task creation/removal and permission checks finish asynchronously.
            // While a native message box is asking for an answer the menu is temporarily
            // disabled: starting another action there can stack a second prompt and leave
            // the first one unclickable. It opens again as soon as the prompt closes.
            _menu.Opening += delegate (object sender, CancelEventArgs e)
            {
                if (_exiting || _modalDepth > 0)
                {
                    e.Cancel = true;
                    return;
                }
                UpdateAutostartItems();
            };
            _menu.Opened += delegate { _menuOpen = true; UpdateAutostartItems(); };
            _menu.Closed += delegate { _menuOpen = false; };

            _tray.ContextMenuStrip = _menu;
            _tray.Visible = true;
            _tray.Text = Program.AppName;
            _tray.MouseClick += delegate (object sender, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left) return;
                // Notifier-area clicks do not consistently populate
                // MouseEventArgs.Clicks, so do not gate the action on it.
                // Debounce instead: a double-click still opens the browser once.
                DateTime now = DateTime.Now;
                if (!ShouldHandleTrayClick(_lastTrayClickAt, now)) return;
                _lastTrayClickAt = now;
                OpenOrStart();
            };
            _tray.BalloonTipClicked += delegate
            {
                TrayNotification current = _currentNotification;
                if (current == null) return;
                if (_exiting)
                {
                    CompleteNotification();
                    return;
                }
                // During apply the helper is already waiting for this process to exit.
                // A delayed balloon click must not open a modal dialog and block that
                // exit (the helper gives up after 60 seconds).
                if (UpdateBusy() && _updateStage == UpdateStage.Applying)
                {
                    CompleteNotification();
                    return;
                }
                Action action = current.OnClick;
                CompleteNotification();
                if (action != null)
                {
                    try { action(); } catch (Exception) { }
                }
            };

            RefreshAutostartItems();
            if (!_elevated) Autostart.RepairRunValue(Application.ExecutablePath);
            if (_config.NodePathInvalid)
            {
                try
                {
                    Updater.AppendLog(_config.UpdateLogFile,
                        "configured Node.js path not found: " + _config.NodePath);
                }
                catch (Exception) { }
                NotifyWarningOnce("config-nodepath",
                    L.T("notify.nodePathInvalidTitle"),
                    L.T("notify.nodePathInvalidBody", _config.NodePath));
            }
            string configurationIssue = Installer.ConfigurationIssue(_config);
            if (configurationIssue.Length > 0)
            {
                try
                {
                    Updater.AppendLog(_config.UpdateLogFile,
                        "invalid configuration: " + _config.ValidationSummary());
                }
                catch (Exception) { }
                NotifyWarningOnce("config-invalid", L.T("notify.configInvalidTitle"), configurationIssue,
                    delegate { ShowSettings(); });
            }
            if (_config.IniReadFailed || _config.IniWriteFailed)
            {
                try
                {
                    Updater.AppendLog(_config.UpdateLogFile,
                        "configuration file could not be read or written: " + _config.IniPath);
                }
                catch (Exception) { }
                NotifyWarningOnce("config-ini",
                    L.T("notify.configIniTitle"),
                    L.T("notify.configIniBody", _config.IniPath));
            }

            _timer.Interval = 500;
            _timer.Tick += OnTick;
            _timer.Start();

            // Keep the lightweight fingerprint watcher for the whole process lifetime.
            // It is used both to resume after Node.js is installed and to warn if the
            // executable disappears while Pi Web is still running.
            StartNodePresenceMonitor();

            BeginEnvironmentCheck(_autoStartService, _initialOpenBrowser);
            if (_config.AutoCheckUpdates) _autoUpdateCheckAt = DateTime.Now.AddSeconds(10);

            // Write the state file only after the tray, menu and timer are initialized.
            // The update helper uses this file as its first sign that the new process
            // reached a usable state. It is not a full health check, so a backup is
            // cleaned up only after the service has reached Running (see OnTick).
            if (!TrayState.Save(Sys.CurrentProcessId, elevated, _port))
            {
                try
                {
                    Updater.AppendLog(_config.UpdateLogFile,
                        "runtime state could not be written: " + TrayState.Folder);
                }
                catch (Exception) { }
                NotifyWarningOnce("state-save",
                    L.T("notify.stateSaveTitle"),
                    L.T("notify.stateSaveBody", TrayState.Folder));
            }
            _updateBackupCleanupAt = DateTime.Now.AddSeconds(90);
        }

        private void SetMenuCheckBox(ToolStripMenuItem item, bool selected)
        {
            if (item == null) return;
            item.Checked = selected;
            item.Image = selected ? _checkboxCheckedImage : _checkboxUncheckedImage;
        }

        // NotifyIcon does not reliably report Click count for notification-area
        // clicks. Debounce using the user's Windows double-click interval so a
        // double-click opens the browser once even when the user has configured a
        // slower double-click speed than the old hard-coded 500 ms.
        internal static bool ShouldHandleTrayClick(DateTime lastClick, DateTime now)
        {
            int threshold = 500;
            try
            {
                int system = SystemInformation.DoubleClickTime;
                if (system >= 200 && system <= 5000) threshold = system;
            }
            catch (Exception)
            {
            }
            return ShouldHandleTrayClick(lastClick, now, threshold);
        }

        // A second modal dialog cannot be opened while one is already up: WinForms
        // disables every other window of the thread for the duration of a modal dialog,
        // so the earlier dialog would become unclickable until the later one closes.
        // The tray's own windows are therefore modeless: each one can stay open while
        // another opens or the menu is used, and closing one never affects the others.
        // Native message boxes stay modal per thread; they are short-lived questions.
        private static void ShowModeless(Form form)
        {
            if (form == null) return;
            form.Show();
            try { Sys.BringToForeground(form.Handle); } catch (Exception) { }
        }

        // A modeless form fires FormClosed inside its own Close() call. Work that may
        // restart the tray or open another window waits for that call to return.
        private void RunAfterDialog(Action action)
        {
            if (action == null) return;
            System.Windows.Forms.Timer defer = new System.Windows.Forms.Timer();
            defer.Interval = 1;
            defer.Tick += delegate
            {
                defer.Stop();
                defer.Dispose();
                if (_exiting) return;
                try { action(); } catch (Exception) { }
            };
            defer.Start();
        }

        internal static bool ShouldHandleTrayClick(DateTime lastClick, DateTime now,
            int thresholdMs)
        {
            if (lastClick == DateTime.MinValue) return true;
            if (thresholdMs < 1) thresholdMs = 1;
            return now - lastClick >= TimeSpan.FromMilliseconds(thresholdMs);
        }

        // ---------------- poll loop ----------------

        // Consistency rules for the current state, evaluated when the poll loop is
        // idle. Exposed so tests can assert the machine stays consistent.
        internal List<string> GetInvariantViolations()
        {
            return StateInvariants.Check(_modalDepth, _autoRestartAttempts, _phase);
        }

        // Recent phase transitions (oldest first) for diagnostics and tests.
        internal string[] PhaseTraceSnapshot()
        {
            return _phaseTrace.Snapshot();
        }

        private void BeginModal()
        {
            _modalDepth++;
        }

        private void EndModal()
        {
            if (_modalDepth > 0) _modalDepth--;
        }

        private void OnTick(object sender, EventArgs e)
        {
            if (_exiting || _tickRunning) return;
            _tickRunning = true;
            try
            {
                OnTickCore(sender, e);
            }
            finally
            {
                _tickRunning = false;
            }
        }

        private void OnTickCore(object sender, EventArgs e)
        {
            if (_exiting) return;

#if DEBUG
            List<string> invariantViolations = GetInvariantViolations();
            System.Diagnostics.Debug.Assert(invariantViolations.Count == 0,
                "Tray state invariants: " + string.Join("; ", invariantViolations.ToArray()));
#endif

            bool openSignal = false;
            bool startSignal = false;
            bool stopSignal = false;
            bool installStopSignal = false;
            bool quitSignal = false;
            bool quitKeepServiceSignal = false;
            try { openSignal = _openSignal.WaitOne(0); } catch (Exception) { }
            try { startSignal = _startSignal.WaitOne(0); } catch (Exception) { }
            try { stopSignal = _stopSignal.WaitOne(0); } catch (Exception) { }
            try { installStopSignal = _installStopSignal.WaitOne(0); } catch (Exception) { }
            try { quitSignal = _quitSignal.WaitOne(0); } catch (Exception) { }
            try { quitKeepServiceSignal = _quitKeepServiceSignal.WaitOne(0); } catch (Exception) { }

            // Elevated takeover with --tray-only must leave a running service alone.
            if (quitKeepServiceSignal)
            {
                ExitWithoutStoppingService(false);
                return;
            }
            if (quitSignal)
            {
                ExitApp();
                return;
            }
            if (stopSignal) StopServerFromUser();
            if (installStopSignal) StopServerForInstallSignal();
            if (startSignal) { _autoRestartAttempts = 0; StartServer(false); }

            PollAutostartOp();
            PollNetworkOperation();
            // The network completion may have started a tray restart (ExitApp);
            // do not run more state-machine work once the tray is exiting.
            if (_exiting) return;
            DispatchOwnerCheck();
            if (_modalDepth == 0)
            {
                FlushPendingInstallAfterAutostart();
                FlushPendingInstallAfterStopWorker();
                PollEnvironmentCheck();
                PollInstall();
                // Update progress must not wait for an unrelated modal window.
                // PollUpdate defers only a completed check (which would open
                // another dialog) and closes blocking windows before applying.
                PollUpdate();
                PollNodePresence();
            }
            else
            {
                PollUpdate();
            }
            PollTaskRefresh();
            if (_exiting) return;
            // Keep the three stateful menu items current even when the menu is
            // left open while an asynchronous task/ACL operation completes.
            if (_menuOpen) UpdateAutostartItems();

            if (_modalDepth == 0) RetryPendingStartAfterUpdate();

            if (_updateBackupCleanupAt != DateTime.MinValue && DateTime.Now >= _updateBackupCleanupAt
                && !_exiting && !_updateBackupCleanupRunning)
            {
                // The helper can observe only that the replacement tray stayed
                // alive briefly. Keep the previous release until the new service is
                // actually Running (or this is a deliberately tray-only start), then
                // let the age-based cleanup remove the backup. The worker rearms the
                // timer if it could not acquire the update lock; a one-shot attempt
                // could otherwise leave the handoff backup in the data directory.
                if (_phase == Phase.Running
                    || (_phase == Phase.Stopped && !_serviceStoppedByUser))
                {
                    _updateBackupCleanupRunning = true;
                    CleanupStaleUpdateBackups();
                }
                else
                {
                    _updateBackupCleanupAt = DateTime.Now.AddSeconds(30);
                }
            }

            if (_autoUpdateCheckAt != DateTime.MinValue && DateTime.Now >= _autoUpdateCheckAt
                && !UpdateBusy() && !AutostartOperationBusy() && !NetworkOperationBusy()
                && !_exiting && !_nodePromptOpen && _modalDepth == 0
                && !IsServiceActionInProgress()
                && _phase != Phase.Checking)
            {
                _autoUpdateCheckAt = DateTime.MinValue;
                BeginUpdateCheck(true);
            }

            if (_config.AutoRestart && _autoRestartAt != DateTime.MinValue
                && DateTime.Now >= _autoRestartAt
                && !UpdateBusy() && !_exiting && _modalDepth == 0
                && (_phase == Phase.Stopped || _phase == Phase.Failed))
            {
                _autoRestartAt = DateTime.MinValue;
                StartServer(false);
            }

            if (openSignal && DateTime.Now - _lastSignalHandled > TimeSpan.FromSeconds(3))
            {
                _lastSignalHandled = DateTime.Now;
                OpenOrStart();
            }

            switch (_phase)
            {
                case Phase.Starting:
                    PollStarting();
                    break;
                case Phase.Stopping:
                    PollStopping();
                    break;
                case Phase.Installing:
                    _installTicks++;
                    if (_installTicks % 4 == 0) UpdateUi();
                    break;
                default:
                    _portPollTicks++;
                    if (_portPollTicks % 4 == 0) PollPortSync();
                    break;
            }

            // A start requested while a stop worker was still winding down is
            // queued by StartServer. PollStopping normally consumes it, but an
            // escalated Stopped phase can outlive the worker; retry once the worker
            // has released StopName, never while it is still running.
            if (!_stopWorkerRunning && !_installAfterStop && _pendingStart
                && !AutostartOperationBusy() && !_exiting && _modalDepth == 0
                && _phase != Phase.Stopping && _phase != Phase.Installing
                && _phase != Phase.Checking && _phase != Phase.Starting)
            {
                bool open = _pendingStartOpen;
                _pendingStart = false;
                _pendingStartOpen = false;
                StartServer(open);
            }

            // A restart requested while the previous stop worker was still
            // winding down is queued as _pendingRestart, not _pendingStart. The
            // same retry rule must consume it; otherwise Restart can appear to do
            // nothing when the phase is Running/Unverified rather than Stopping.
            if (!_stopWorkerRunning && !_installAfterStop && _pendingRestart
                && !AutostartOperationBusy()
                && !_stopAfterOwnerCheck && !_ownerCheckRunning
                && !_exiting && _modalDepth == 0 && _updateStage != UpdateStage.Applying
                && _phase != Phase.Stopping && _phase != Phase.Installing
                && _phase != Phase.Checking && _phase != Phase.Starting)
            {
                if (_phase == Phase.Running || _phase == Phase.RunningUnverified)
                {
                    // StopServer keeps _pendingRestart for PollStopping to consume.
                    StopServer();
                }
                else
                {
                    bool open = _pendingOpenBrowser;
                    _pendingRestart = false;
                    _pendingOpenBrowser = false;
                    StartServer(open);
                }
            }

            if (UpdateBusy())
            {
                _updateTicks++;
                if (_updateTicks % 4 == 0) UpdateUi();
            }

            bool stopWorkerRunning = _stopWorkerRunning;
            if (_stopWorkerUiWasRunning != stopWorkerRunning)
            {
                _stopWorkerUiWasRunning = stopWorkerRunning;
                if (!stopWorkerRunning) UpdateUi();
            }

            PollNotifications();
        }
    }
}
