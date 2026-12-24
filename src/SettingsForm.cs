// Pi Web Tray — settings window
//
// Edits the supported keys of pi-web-tray.ini without requiring the user to find and
// edit the file. Port changes require the service to be stopped; language and
// NodePath changes take effect after the tray restarts. Other settings apply
// without a restart; InstallPi refreshes the cached readiness immediately.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace PiWebTray
{
    internal sealed class SettingsForm : Form
    {
        private sealed class LanguageOption
        {
            internal string Value;
            internal string Text;

            public override string ToString()
            {
                return Text;
            }
        }

        private readonly Config _config;
        private readonly TableLayoutPanel _root;
        private readonly TableLayoutPanel _outer;
        private readonly FlowLayoutPanel _buttons;
        private readonly NumericUpDown _port;
        private readonly ComboBox _language;
        private readonly CheckBox _autoInstall;
        private readonly CheckBox _installPi;
        private readonly CheckBox _autoRestart;
        private readonly CheckBox _autoCheckUpdates;
        private readonly TextBox _installTag;
        private readonly TextBox _npmRegistry;
        private readonly TextBox _proxy;
        private readonly Button _testProxy;
        private readonly TextBox _nodePath;
        private readonly bool _elevated;
        private Button _save;
        private Button _saveRestart;
        private Font _noteBoldFont;
        private bool _trayBusy;
        private bool _portChangeAllowed;
        private bool _portProbeRunning;
        private int _portProbeRunningGeneration;
        private int _portProbeGeneration;
        private bool _portProbeHasResult;
        private bool _portProbeOpen;
        private int _portProbePort = -1;
        private bool _pendingSave;
        private bool _pendingSaveRestart;

        // Supplied by the tray: whether saving is currently safe (no install, update,
        // service, autostart or network operation is running), and a callback that
        // registers a native prompt with the tray's modal guard.
        internal Func<bool> CanSave;
        internal Action<bool> SetModal;

        internal SettingsForm(Config config)
            : this(config, true, false)
        {
        }

        internal bool RestartRequested { get; private set; }
        // Set when the user saved. The window is modeless, so the tray decides what to
        // do from this flag when the form closes.
        internal bool Saved { get; private set; }

        // The settings dialog can open while the tray is still verifying whether
        // the old port belongs to it. Keep the port field disabled until that
        // background check proves the listener is foreign.
        internal void SetPortChangeAllowed(bool allow)
        {
            _portChangeAllowed = allow;
            UpdateControlState();
        }

        internal void SetBusy(bool busy)
        {
            _trayBusy = busy;
            UpdateControlState();
        }

        private void UpdateControlState()
        {
            if (IsDisposed) return;
            try
            {
                bool probeBusy = _portProbeRunning || _pendingSave;
                if (_port != null)
                    _port.Enabled = _portChangeAllowed && !probeBusy && !_trayBusy;
                if (_save != null) _save.Enabled = !_trayBusy && !probeBusy;
                if (_saveRestart != null)
                    _saveRestart.Enabled = !_trayBusy && !probeBusy;
            }
            catch (Exception)
            {
            }
        }

        // The occupancy check used to call Net.IsPortOpen synchronously from
        // SaveSettings, freezing the dialog for up to 300 ms. Run it off the UI
        // thread and resume the pending save once the result is marshalled back.
        private void BeginPortOccupancyProbe(int port, bool restart)
        {
            if (IsDisposed || _portProbeRunning || _pendingSave) return;
            try { if (!IsHandleCreated) CreateControl(); } catch (Exception) { }
            if (!IsHandleCreated)
            {
                // No UI handle means there is no message loop to marshal the
                // completion to. Treat the unknown port as occupied and keep the
                // dialog open rather than blocking the caller on socket probes.
                _portProbeHasResult = true;
                _portProbePort = port;
                _portProbeOpen = true;
                return;
            }
            int generation = ++_portProbeGeneration;
            _portProbeRunning = true;
            _portProbeRunningGeneration = generation;
            _portProbeHasResult = false;
            _portProbePort = port;
            _pendingSave = true;
            _pendingSaveRestart = restart;
            UpdateControlState();
            Thread worker = new Thread(delegate ()
            {
                bool open = false;
                try { open = Net.IsPortOpen(port, 300); } catch (Exception) { }
                try
                {
                    BeginInvoke(new Action(delegate ()
                    {
                        if (IsDisposed) return;
                        if (generation != _portProbeGeneration)
                        {
                            if (_portProbeRunningGeneration == generation)
                                _portProbeRunning = false;
                            UpdateControlState();
                            return;
                        }
                        _portProbeRunning = false;
                        _portProbeHasResult = true;
                        _portProbePort = port;
                        _portProbeOpen = open;
                        bool resume = _pendingSave;
                        bool resumeRestart = _pendingSaveRestart;
                        _pendingSave = false;
                        _pendingSaveRestart = false;
                        UpdateControlState();
                        if (resume) SaveSettings(resumeRestart);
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
                _portProbeRunning = false;
                _pendingSave = false;
                _pendingSaveRestart = false;
                UpdateControlState();
            }
        }

        private void EnterModal()
        {
            Action<bool> handler = SetModal;
            if (handler == null) return;
            try { handler(true); } catch (Exception) { }
        }

        private void LeaveModal()
        {
            Action<bool> handler = SetModal;
            if (handler == null) return;
            try { handler(false); } catch (Exception) { }
        }

        internal SettingsForm(Config config, bool allowPortChange)
            : this(config, allowPortChange, false)
        {
        }

        internal SettingsForm(Config config, bool allowPortChange, bool elevated)
        {
            SuspendLayout();
            _config = config;
            _elevated = elevated;
            _portChangeAllowed = allowPortChange;

            Text = L.T("settings.title");
            WindowChrome.Apply(this);
            ClientSize = new Size(720, 560);
            MinimumSize = new Size(560, 420);
            Icon = Icons.WindowIcon();

            TableLayoutPanel outer = new TableLayoutPanel();
            outer.Dock = DockStyle.Fill;
            outer.Padding = new Padding(14);
            outer.ColumnCount = 1;
            outer.RowCount = 2;
            outer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            outer.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            outer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _outer = outer;

            Panel scroll = new Panel();
            scroll.Dock = DockStyle.Fill;
            scroll.AutoScroll = true;
            scroll.Margin = Padding.Empty;

            TableLayoutPanel root = new TableLayoutPanel();
            root.Dock = DockStyle.Top;
            root.AutoSize = true;
            root.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            root.ColumnCount = 2;
            root.RowCount = 11;
            root.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            for (int i = 0; i < 11; i++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            scroll.Controls.Add(root);
            _root = root;

            _port = new NumericUpDown();
            _port.Minimum = 1;
            _port.Maximum = 65535;
            _port.Value = Math.Max(1, Math.Min(65535, config.ConfiguredPort));
            _port.Width = 120;
            _port.Enabled = allowPortChange;
            _port.ValueChanged += delegate
            {
                _portProbeGeneration++;
                _portProbeHasResult = false;
                _portProbeOpen = false;
                _portProbePort = -1;
                _pendingSave = false;
                _pendingSaveRestart = false;
                UpdateControlState();
            };
            _port.AutoSize = false;
            _port.Anchor = AnchorStyles.Left;
            AddRow(root, 0, L.T("settings.port"), _port);

            _language = new ComboBox();
            _language.DropDownStyle = ComboBoxStyle.DropDownList;
            _language.Width = 220;
            _language.AutoSize = false;
            _language.MinimumSize = new Size(220, 0);
            _language.Anchor = AnchorStyles.Left;
            AddLanguageItems(string.IsNullOrEmpty(config.ConfiguredLanguage)
                ? (string.IsNullOrEmpty(config.Language) ? L.Auto : config.Language)
                : config.ConfiguredLanguage);
            AddRow(root, 1, L.T("settings.language"), _language);

            _autoInstall = new CheckBox();
            _autoInstall.Text = L.T("settings.autoInstall");
            _autoInstall.Checked = config.AutoInstall;
            _autoInstall.AutoSize = true;
            AddRow(root, 2, "", _autoInstall);

            _autoRestart = new CheckBox();
            _autoRestart.Text = L.T("settings.autoRestart");
            _autoRestart.Checked = config.AutoRestart;
            _autoRestart.AutoSize = true;
            AddRow(root, 3, "", _autoRestart);

            _autoCheckUpdates = new CheckBox();
            _autoCheckUpdates.Text = L.T("settings.autoCheckUpdates");
            _autoCheckUpdates.Checked = config.AutoCheckUpdates;
            _autoCheckUpdates.AutoSize = true;
            AddRow(root, 4, "", _autoCheckUpdates);

            _installPi = new CheckBox();
            _installPi.Text = L.T("settings.installPi");
            _installPi.Checked = config.InstallPi;
            _installPi.AutoSize = true;
            AddRow(root, 5, "", _installPi);

            _installTag = new TextBox();
            _installTag.Text = string.IsNullOrEmpty(config.ConfiguredInstallTag)
                ? (string.IsNullOrEmpty(config.InstallTag) ? "latest" : config.InstallTag)
                : config.ConfiguredInstallTag;
            Button resetTag = new Button();
            resetTag.Text = L.T("settings.restoreDefault");
            resetTag.AutoSize = true;
            resetTag.MinimumSize = new Size(88, 0);
            resetTag.Click += delegate { _installTag.Text = "latest"; };
            TableLayoutPanel tagLine = new TableLayoutPanel();
            tagLine.Dock = DockStyle.Fill;
            tagLine.AutoSize = true;
            tagLine.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            tagLine.ColumnCount = 2;
            tagLine.RowCount = 1;
            tagLine.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            tagLine.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            tagLine.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _installTag.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            _installTag.Margin = new Padding(0, 0, 6, 0);
            resetTag.Anchor = AnchorStyles.Left;
            // Same gap as the Browse/Test buttons so the input fields align.
            resetTag.Margin = new Padding(6, 0, 0, 0);
            tagLine.Controls.Add(_installTag, 0, 0);
            tagLine.Controls.Add(resetTag, 1, 0);
            AddRow(root, 6, L.T("settings.installTag"), tagLine);

            _npmRegistry = new TextBox();
            _npmRegistry.Text = string.IsNullOrEmpty(config.ConfiguredNpmRegistry)
                ? (config.NpmRegistry ?? "") : config.ConfiguredNpmRegistry;
            AddRow(root, 7, L.T("settings.npmRegistry"), _npmRegistry);

            _nodePath = new TextBox();
            _nodePath.Text = string.IsNullOrEmpty(config.ConfiguredNodePath)
                ? (config.NodePath ?? "") : config.ConfiguredNodePath;
            AddBrowseRow(root, 8, L.T("settings.nodePath"), _nodePath,
                L.T("settings.browse"), delegate { BrowseFile(_nodePath, L.T("settings.selectNode"), "node.exe|node.exe|Executables (*.exe)|*.exe"); }, !_elevated);

            _proxy = new TextBox();
            _proxy.Text = string.IsNullOrEmpty(config.ConfiguredProxy)
                ? (config.Proxy ?? "") : config.ConfiguredProxy;
            _testProxy = new Button();
            _testProxy.Text = L.T("settings.testProxy");
            _testProxy.AutoSize = true;
            _testProxy.MinimumSize = new Size(88, 0);
            _testProxy.Click += delegate { TestProxy(); };
            TableLayoutPanel proxyLine = new TableLayoutPanel();
            proxyLine.Dock = DockStyle.Fill;
            proxyLine.AutoSize = true;
            proxyLine.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            proxyLine.ColumnCount = 2;
            proxyLine.RowCount = 1;
            proxyLine.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            proxyLine.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            proxyLine.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _proxy.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            _proxy.Margin = new Padding(0, 0, 6, 0);
            _testProxy.Anchor = AnchorStyles.Left;
            // Match the Browse buttons' gap so the three input fields have
            // exactly the same usable width.
            _testProxy.Margin = new Padding(6, 0, 0, 0);
            proxyLine.Controls.Add(_proxy, 0, 0);
            proxyLine.Controls.Add(_testProxy, 1, 0);
            AddRow(root, 9, L.T("settings.proxy"), proxyLine);

            RichTextBox note = new RichTextBox();
            note.ReadOnly = true;
            note.BorderStyle = BorderStyle.None;
            note.BackColor = SystemColors.Control;
            note.ForeColor = SystemColors.GrayText;
            note.DetectUrls = false;
            note.ScrollBars = RichTextBoxScrollBars.None;
            note.WordWrap = true;
            note.TabStop = false;
            note.Font = Font;
            note.Margin = new Padding(0, 12, 0, 12);
            note.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            string portLabel = L.T("settings.port");
            string languageLabel = L.T("settings.language");
            string nodePathLabel = L.T("settings.nodePath");
            string noteText = string.Format(CultureInfo.CurrentCulture,
                _elevated ? L.T("settings.elevatedRestartNote") : L.T("settings.restartNote"),
                portLabel, languageLabel, nodePathLabel);
            if (config.PortFromEnvironment)
                noteText += "\r\n" + L.T("settings.portEnvOverrideNote");
            note.Text = noteText;
            note.Width = 680;
            _noteBoldFont = new Font(note.Font, FontStyle.Bold);
            BoldOccurrences(note, portLabel, _noteBoldFont);
            BoldOccurrences(note, languageLabel, _noteBoldFont);
            BoldOccurrences(note, nodePathLabel, _noteBoldFont);
            note.Select(0, 0);
            note.Height = MeasureNoteHeight(note);
            note.ContentsResized += delegate (object sender, ContentsResizedEventArgs e)
            {
                if (e.NewRectangle.Height <= 0 || note.Height == e.NewRectangle.Height)
                    return;
                note.Height = e.NewRectangle.Height;
            };
            root.Controls.Add(note, 0, 10);
            root.SetColumnSpan(note, 2);

            FlowLayoutPanel buttons = new FlowLayoutPanel();
            buttons.Dock = DockStyle.Fill;
            buttons.FlowDirection = FlowDirection.RightToLeft;
            buttons.AutoSize = true;
            buttons.WrapContents = false;
            buttons.Margin = new Padding(0, 8, 0, 0);

            Button save = new Button();
            save.Text = L.T("settings.save");
            save.AutoSize = true;
            save.MinimumSize = new Size(88, 0);
            save.Click += delegate { SaveSettings(false); };
            _save = save;

            Button cancel = new Button();
            cancel.Text = L.T("settings.cancel");
            cancel.AutoSize = true;
            cancel.MinimumSize = new Size(88, 0);
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };

            Button restart = new Button();
            restart.Text = L.T("settings.saveRestart");
            restart.AutoSize = true;
            restart.MinimumSize = new Size(112, 0);
            restart.Click += delegate { SaveSettings(true); };
            _saveRestart = restart;

            // FlowDirection is RightToLeft: the first control is rightmost. Follow
            // the Windows dialog convention: Save/Save and restart on the left,
            // Cancel on the right.
            buttons.Controls.Add(cancel);
            buttons.Controls.Add(restart);
            buttons.Controls.Add(save);
            _buttons = buttons;

            outer.Controls.Add(scroll, 0, 0);
            outer.Controls.Add(buttons, 0, 1);
            Controls.Add(outer);

            ResumeLayout(false);
            PerformLayout();
            // Establish the label column and fitted height before the window is
            // shown; OnLoad repeats this after per-monitor DPI scaling.
            ApplyInitialLayout();

            AcceptButton = save;
            CancelButton = cancel;
            UpdateControlState();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            ApplyInitialLayout();
        }

        // NumericUpDown and ComboBox fixed widths can be collapsed by the
        // DPI-scaled TableLayoutPanel; apply them after the final layout pass.
        // CreateGraphics works on Windows 7-11; DeviceDpi may still report 96.
        private void ApplyInitialLayout()
        {
            ApplyInitialLayout(Screen.FromControl(this).WorkingArea);
        }

        internal void ApplyInitialLayout(Rectangle workingArea)
        {
            FormLayout.FitToWorkingArea(this, workingArea);
            double scale = 1.0;
            try
            {
                using (Graphics graphics = CreateGraphics())
                    scale = graphics.DpiX / 96.0;
            }
            catch (Exception)
            {
            }
            AlignLabels(scale);
            _port.Width = (int)Math.Round(120 * scale);
            _language.Width = (int)Math.Round(220 * scale);
            FitInitialHeight(workingArea);
        }

        private void FitInitialHeight()
        {
            FitInitialHeight(Screen.FromControl(this).WorkingArea);
        }

        private void FitInitialHeight(Rectangle workingArea)
        {
            try
            {
                // The settings content is usually shorter than the default client
                // height. Do not leave a large dead area between the last row and
                // the bottom buttons; grow for taller DPI/language layouts, and
                // let the scroll panel take over only when the screen is too small.
                int desired = _root.PreferredSize.Height + _outer.Padding.Vertical
                    + _buttons.PreferredSize.Height + _buttons.Margin.Vertical;
                int chrome = Height - ClientSize.Height;
                int height = FormLayout.FitClientHeight(desired, MinimumSize.Height,
                    chrome, workingArea.Height);
                if (height > 0 && height != ClientSize.Height)
                {
                    ClientSize = new Size(ClientSize.Width, height);
                    PerformLayout();
                }
            }
            catch (Exception)
            {
            }
        }

        // Keep the input column independent of the label font, language and DPI.
        // Label preferred sizes are measured after Windows has scaled the form, then
        // labels fill their cells and are centred vertically. This avoids the small
        // per-control margin drift that a fixed margin produces at some DPI scales.
        private void AlignLabels(double scale)
        {
            int maxLabelWidth = 0;
            foreach (Control control in _root.Controls)
            {
                Label label = control as Label;
                if (label == null || _root.GetColumnSpan(label) != 1
                    || string.IsNullOrEmpty(label.Text))
                    continue;
                maxLabelWidth = Math.Max(maxLabelWidth, label.PreferredSize.Width);
            }
            if (maxLabelWidth <= 0) return;

            int gap = Math.Max(6, (int)Math.Round(12 * scale));
            _root.ColumnStyles[0] = new ColumnStyle(SizeType.Absolute, maxLabelWidth + gap);
            foreach (Control control in _root.Controls)
            {
                Label label = control as Label;
                if (label == null || _root.GetColumnSpan(label) != 1) continue;
                label.AutoSize = false;
                label.Dock = DockStyle.Fill;
                label.TextAlign = ContentAlignment.MiddleRight;
                label.Margin = new Padding(0, 0, gap, 0);
            }
            _root.PerformLayout();
        }

        private void AddLanguageItems(string current)
        {
            _language.Items.Add(new LanguageOption { Value = L.Auto, Text = L.T("settings.langAuto") });
            _language.Items.Add(new LanguageOption { Value = "en", Text = L.T("settings.langEn") });
            _language.Items.Add(new LanguageOption { Value = "zh", Text = L.T("settings.langZh") });
            _language.Items.Add(new LanguageOption { Value = "zh-Hant", Text = L.T("settings.langZhHant") });

            // Localization supports additional Resources\Strings.<culture>.resx
            // satellites. Expose every installed satellite instead of silently
            // replacing an unknown configured language with "auto".
            foreach (CultureInfo culture in L.InstalledCultures())
            {
                if (string.Equals(culture.Name, "zh-Hans", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(culture.Name, "zh-Hant", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(culture.Name, "en", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                AddLanguageOption(culture.Name,
                    string.IsNullOrEmpty(culture.NativeName) ? culture.Name : culture.NativeName);
            }

            string wanted = (current ?? L.Auto).Trim();
            if (wanted.Length == 0) wanted = L.Auto;

            int index = FindLanguageIndex(wanted);
            if (index < 0 && !string.Equals(wanted, L.Auto, StringComparison.OrdinalIgnoreCase))
            {
                // "zh-CN" / "en-US" and similar aliases resolve to the canonical
                // choice. If no installed resource matches either form, preserve the
                // raw value so saving the dialog does not lose the user's setting.
                string normalized = wanted.ToLowerInvariant().Replace('_', '-');
                bool knownAlias = normalized.StartsWith("zh", StringComparison.Ordinal)
                    || normalized.StartsWith("en", StringComparison.Ordinal)
                    || normalized == "chinese" || normalized == "english";
                if (knownAlias) index = FindLanguageIndex(L.Current);
                if (index < 0)
                {
                    AddLanguageOption(wanted, wanted);
                    index = _language.Items.Count - 1;
                }
            }
            _language.SelectedIndex = index < 0 ? 0 : index;
        }

        private void AddLanguageOption(string value, string text)
        {
            for (int i = 0; i < _language.Items.Count; i++)
            {
                LanguageOption existing = _language.Items[i] as LanguageOption;
                if (existing != null
                    && string.Equals(existing.Value, value, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
            _language.Items.Add(new LanguageOption { Value = value, Text = text });
        }

        private int FindLanguageIndex(string value)
        {
            for (int i = 0; i < _language.Items.Count; i++)
            {
                LanguageOption option = _language.Items[i] as LanguageOption;
                if (option != null
                    && string.Equals(option.Value, value, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return -1;
        }

        private static void AddRow(TableLayoutPanel root, int row, string labelText, Control control)
        {
            Label label = new Label();
            label.Text = labelText;
            label.AutoSize = true;
            label.TextAlign = ContentAlignment.MiddleLeft;
            // AutoSize keeps the label at its text width; anchoring right puts every
            // label's right edge on the same line, next to the input column.
            label.Anchor = AnchorStyles.Right;
            label.Margin = new Padding(0, 6, 12, 6);
            root.Controls.Add(label, 0, row);

            // NumericUpDown margins are scaled repeatedly at 200% DPI. Keep this row
            // compact and let the label determine its height.
            if (control is NumericUpDown)
                control.Margin = Padding.Empty;
            else
                control.Margin = new Padding(0, 4, 0, 4);

            if (control is TextBox)
                control.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            else if (control is CheckBox || control is NumericUpDown || control is ComboBox)
                control.Anchor = AnchorStyles.Left;
            else
                control.Dock = DockStyle.Fill;
            root.Controls.Add(control, 1, row);
        }

        private static void BoldOccurrences(RichTextBox box, string text, Font boldFont)
        {
            if (string.IsNullOrEmpty(text) || boldFont == null) return;
            int index = 0;
            while ((index = box.Text.IndexOf(text, index, StringComparison.Ordinal)) >= 0)
            {
                box.Select(index, text.Length);
                box.SelectionFont = boldFont;
                index += text.Length;
            }
        }

        private static int MeasureNoteHeight(RichTextBox note)
        {
            try
            {
                int width = Math.Max(1, note.Width);
                return Math.Max(1, TextRenderer.MeasureText(note.Text, note.Font,
                    new Size(width, int.MaxValue), TextFormatFlags.WordBreak).Height + 10);
            }
            catch (Exception)
            {
                return 40;
            }
        }

        private static void AddBrowseRow(TableLayoutPanel root, int row, string labelText,
            TextBox textBox, string buttonText, EventHandler browse, bool allowBrowse)
        {
            TableLayoutPanel line = new TableLayoutPanel();
            line.Dock = DockStyle.Fill;
            line.AutoSize = true;
            line.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            line.ColumnCount = 2;
            line.RowCount = 1;
            line.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            line.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            line.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            textBox.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            textBox.Margin = new Padding(0, 0, 6, 0);
            // A read-only field keeps the value visible/copyable without letting
            // the elevated process accept a new path. The Browse button is
            // disabled for the same reason; see the note at the bottom.
            textBox.ReadOnly = !allowBrowse;
            if (!allowBrowse) textBox.BackColor = SystemColors.Control;
            line.Controls.Add(textBox, 0, 0);

            Button button = new Button();
            button.Text = buttonText;
            button.AutoSize = true;
            button.MinimumSize = new Size(88, 0);
            button.Anchor = AnchorStyles.Left;
            button.Margin = new Padding(6, 0, 0, 0);
            button.Enabled = allowBrowse;
            button.Click += browse;
            line.Controls.Add(button, 1, 0);

            AddRow(root, row, labelText, line);
        }

        private void BrowseFile(TextBox target, string title, string filter)
        {
            // The picker loads shell extensions. Never do that with an elevated token.
            if (_elevated) return;
            using (OpenFileDialog dialog = new OpenFileDialog())
            {
                dialog.Title = title;
                dialog.Filter = filter;
                dialog.CheckFileExists = true;
                string current = Environment.ExpandEnvironmentVariables((target.Text ?? "").Trim());
                if (File.Exists(current))
                {
                    string directory = Path.GetDirectoryName(current);
                    if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
                        dialog.InitialDirectory = directory;
                    dialog.FileName = Path.GetFileName(current);
                }
                DialogResult result;
                EnterModal();
                try { result = dialog.ShowDialog(this); }
                finally { LeaveModal(); }
                if (result == DialogResult.OK) target.Text = dialog.FileName;
            }
        }

        private void TestProxy()
        {
            string text = Environment.ExpandEnvironmentVariables((_proxy.Text ?? "").Trim());
            ProxySettings parsed;
            string error;
            if (!ProxySettings.TryParse(text, out parsed, out error))
            {
                ShowError(error);
                _proxy.Focus();
                return;
            }

            _testProxy.Enabled = false;
            _testProxy.Text = L.T("settings.proxyTesting");
            Thread worker = new Thread(delegate ()
            {
                string testError;
                bool ok = ProxySettings.Test(text, out testError);
                try
                {
                    if (!IsDisposed && IsHandleCreated)
                    {
                        BeginInvoke(new Action(delegate ()
                        {
                            if (IsDisposed) return;
                            _testProxy.Enabled = true;
                            _testProxy.Text = L.T("settings.testProxy");
                            if (ok)
                            {
                                EnterModal();
                                try
                                {
                                    MessageBox.Show(this, L.T("settings.proxyOk"),
                                        Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                                }
                                finally
                                {
                                    LeaveModal();
                                }
                            }
                            else
                                ShowError(L.T("settings.proxyFailed", testError ?? ""));
                        }));
                    }
                }
                catch (Exception)
                {
                }
            });
            worker.IsBackground = true;
            try
            {
                worker.Start();
            }
            catch (Exception ex)
            {
                _testProxy.Enabled = true;
                _testProxy.Text = L.T("settings.testProxy");
                ShowError(ex.Message);
            }
        }

        private bool SaveSettings(bool restart)
        {
            if (_pendingSave || _portProbeRunning) return false;
            if (CanSave != null)
            {
                bool allowed;
                try { allowed = CanSave(); }
                catch (Exception) { allowed = false; }
                if (!allowed)
                {
                    ShowError(L.T("settings.busyBody"));
                    return false;
                }
            }
            string nodePathRaw = (_nodePath.Text ?? "").Trim();
            string nodePath = "";
            if (nodePathRaw.Length > 0
                && !Config.TryResolveNodePath(_config.BaseDir, nodePathRaw, out nodePath))
            {
                ShowError(L.T("settings.invalidNodePath"));
                _nodePath.Focus();
                return false;
            }
            if (nodePath.Length > 0 && !File.Exists(nodePath))
            {
                ShowError(L.T("settings.invalidNodePath"));
                _nodePath.Focus();
                return false;
            }

            string registryRaw = (_npmRegistry.Text ?? "").Trim();
            string registry = Environment.ExpandEnvironmentVariables(registryRaw);
            if (registry.Length > 0)
            {
                Uri uri;
                if (!Uri.TryCreate(registry, UriKind.Absolute, out uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    ShowError(L.T("settings.invalidRegistry"));
                    _npmRegistry.Focus();
                    return false;
                }
            }

            string proxyRaw = (_proxy.Text ?? "").Trim();
            string proxy = Environment.ExpandEnvironmentVariables(proxyRaw);
            if (proxy.Length > 0)
            {
                string proxyError;
                if (!ProxySettings.TryParse(proxy, out _, out proxyError))
                {
                    ShowError(proxyError);
                    _proxy.Focus();
                    return false;
                }
            }

            string tagRaw = (_installTag.Text ?? "").Trim();
            if (tagRaw.Length == 0) tagRaw = "latest";
            string tag = Environment.ExpandEnvironmentVariables(tagRaw);
            if (!string.Equals(Installer.SafeTag(tag), tag, StringComparison.Ordinal))
            {
                ShowError(L.T("settings.invalidTag"));
                _installTag.Focus();
                return false;
            }

            int port = (int)_port.Value;
            if (port != _config.ConfiguredPort)
            {
                // A cheap occupancy warning; the full owner probe is asynchronous in
                // the tray and must not freeze this dialog. The occupancy value is
                // probed in the background and the save resumes on the UI thread.
                if (!_portProbeHasResult || _portProbePort != port)
                {
                    BeginPortOccupancyProbe(port, restart);
                    return false;
                }
                if (_portProbeOpen)
                {
                    DialogResult answer;
                    EnterModal();
                    try
                    {
                        answer = MessageBox.Show(
                            this,
                            L.T("settings.portInUseBody", port),
                            L.T("settings.portInUseTitle"),
                            MessageBoxButtons.YesNo,
                            MessageBoxIcon.Warning,
                            MessageBoxDefaultButton.Button2);
                    }
                    finally
                    {
                        LeaveModal();
                    }
                    if (answer != DialogResult.Yes) return false;
                }
            }

            LanguageOption language = _language.SelectedItem as LanguageOption;
            string languageRaw = language == null ? L.Auto : language.Value;
            string languageValue = Environment.ExpandEnvironmentVariables(languageRaw);

            string oldProxy = _config.Proxy ?? "";
            List<KeyValuePair<string, string>> values = new List<KeyValuePair<string, string>>();
            values.Add(new KeyValuePair<string, string>("Port", port.ToString(CultureInfo.InvariantCulture)));
            values.Add(new KeyValuePair<string, string>("Language", languageRaw));
            values.Add(new KeyValuePair<string, string>("AutoInstall", _autoInstall.Checked ? "1" : "0"));
            values.Add(new KeyValuePair<string, string>("InstallPi", _installPi.Checked ? "1" : "0"));
            values.Add(new KeyValuePair<string, string>("AutoRestart", _autoRestart.Checked ? "1" : "0"));
            values.Add(new KeyValuePair<string, string>("AutoCheckUpdates", _autoCheckUpdates.Checked ? "1" : "0"));
            values.Add(new KeyValuePair<string, string>("InstallTag", tagRaw));
            // Persist the raw values so a deliberate %ENV% template survives; the
            // expanded values below are what the current process can use immediately.
            values.Add(new KeyValuePair<string, string>("NpmRegistry", registryRaw));
            values.Add(new KeyValuePair<string, string>("Proxy", proxyRaw));
            values.Add(new KeyValuePair<string, string>("NodePath", nodePathRaw));

            if (!_config.SetValues(values))
            {
                ShowError(L.T("settings.saveFailed"));
                return false;
            }
            foreach (string key in new[]
            {
                "Port", "AutoInstall", "InstallPi", "AutoRestart", "AutoCheckUpdates", "InstallTag"
            })
            {
                Config.ClearIssue(_config, key, "ini");
            }

            _config.ConfiguredPort = port;
            // The environment override keeps priority for this process. Saving the ini
            // must not turn a temporary PI_WEB_TRAY_PORT value into a permanent one.
            if (!_config.PortFromEnvironment) _config.Port = port;
            _config.Language = languageValue;
            _config.ConfiguredLanguage = languageRaw;
            _config.AutoInstall = _autoInstall.Checked;
            _config.InstallPi = _installPi.Checked;
            _config.AutoRestart = _autoRestart.Checked;
            _config.AutoCheckUpdates = _autoCheckUpdates.Checked;
            _config.InstallTag = tag;
            _config.ConfiguredInstallTag = tagRaw;
            _config.NpmRegistry = registry;
            _config.ConfiguredNpmRegistry = registryRaw;
            _config.Proxy = proxy;
            _config.ConfiguredProxy = proxyRaw;
            if (!string.Equals(oldProxy, proxy, StringComparison.Ordinal))
                ProxyTransport.Reset();
            _config.NodePath = nodePath;
            _config.ConfiguredNodePath = nodePathRaw;

            RestartRequested = restart;
            Saved = true;
            DialogResult = DialogResult.OK;
            Close();
            return true;
        }

        private void ShowError(string message)
        {
            EnterModal();
            try
            {
                MessageBox.Show(this, message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                LeaveModal();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _noteBoldFont != null)
            {
                try { _noteBoldFont.Dispose(); } catch (Exception) { }
                _noteBoldFont = null;
            }
            base.Dispose(disposing);
        }
    }
}
