using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PiWebTray
{
    [TestClass]
    public sealed class CheckFormTests
    {
        [TestMethod]
        public void FormCanBeConstructedWithTwoTables()
        {
            Config config = new Config();
            config.IniPath = "pi-web-tray.ini";
            config.OutputDir = ".";
            config.LogFile = "server.log";
            config.InstallLogFile = "install.log";
            config.UpdateLogFile = "update.log";

            ProbeResult probe = new ProbeResult();
            using (CheckForm form = new CheckForm(config, probe, false))
            {
                Assert.AreEqual(L.T("sc.title"), form.Text);
                AssertStandardWindowChrome(form);
                AssertDpiScaling(form);

                List<DataGridView> tables = FindControls<DataGridView>(form);
                Assert.AreEqual(2, tables.Count);

                bool runtimeTable = false;
                bool softwareTable = false;
                foreach (DataGridView table in tables)
                {
                    if (table.Columns.Count == 4 && table.Rows.Count == 4) runtimeTable = true;
                    if (table.Columns.Count == 2 && table.Rows.Count == 9) softwareTable = true;
                }
                Assert.IsTrue(runtimeTable, "Runtime components table has an unexpected shape.");
                Assert.IsTrue(softwareTable, "Application information table has an unexpected shape.");

                foreach (DataGridView table in tables)
                {
                    Assert.IsNotNull(table.ContextMenuStrip, "Each report table needs a context menu.");
                    Assert.AreEqual(2, table.ContextMenuStrip.Items.Count);
                    Assert.AreEqual(L.T("check.copyRow"), table.ContextMenuStrip.Items[0].Text);
                    Assert.AreEqual(L.T("check.copyAll"), table.ContextMenuStrip.Items[1].Text);
                }

                List<Button> buttons = FindControls<Button>(form);
                Assert.AreEqual(2, buttons.Count, "The old copy button must be gone.");

                bool scrolls = false;
                foreach (TableLayoutPanel panel in FindControls<TableLayoutPanel>(form))
                {
                    if (panel.AutoScroll) scrolls = true;
                }
                Assert.IsTrue(scrolls, "The environment report must scroll when content exceeds the window.");
            }
        }

        [TestMethod]
        public void WindowIconSurvivesFormDisposal()
        {
            Config config = new Config();
            config.Port = 30141;
            config.Language = L.Auto;
            config.InstallTag = "latest";
            config.IniPath = "pi-web-tray.ini";
            config.OutputDir = ".";
            config.LogFile = "server.log";
            config.InstallLogFile = "install.log";
            config.UpdateLogFile = "update.log";

            using (SettingsForm form = new SettingsForm(config))
            {
                Assert.IsNotNull(form.Icon);
            }

            using (System.Drawing.Bitmap bitmap = Icons.WindowIcon().ToBitmap())
            {
                Assert.IsTrue(bitmap.Width > 0 && bitmap.Height > 0);
            }
        }

        [TestMethod]
        public void AboutFormCanBeConstructed()
        {
            using (AboutForm form = new AboutForm())
            {
                Assert.AreEqual(L.T("about.title"), form.Text);
                Assert.IsTrue(form.Controls.Count > 0);
                AssertStandardWindowChrome(form);
                AssertDpiScaling(form);

                List<Button> buttons = FindControls<Button>(form);
                Assert.AreEqual(1, buttons.Count, "About window should only contain the close button.");

                List<Label> labels = FindControls<Label>(form);
                List<Label> links = new List<Label>();
                foreach (Label label in labels)
                {
                    Assert.IsFalse(label.UseCompatibleTextRendering,
                        "About must use the same GDI rendering as the other dialogs.");
                    if (label.Tag is string && !string.IsNullOrEmpty((string)label.Tag))
                        links.Add(label);
                }
                Assert.AreEqual(1, links.Count, "About should link Pi Web in the description.");

                List<string> urls = new List<string>();
                foreach (Label link in links)
                {
                    Assert.AreEqual(SystemColors.HotTrack, link.ForeColor,
                        "All About links must use the same colour.");
                    Assert.IsTrue(link.Font.Underline,
                        "About links must look like links.");
                    urls.Add((string)link.Tag);
                }
                Assert.IsTrue(urls.Contains("https://github.com/agegr/pi-web"),
                    "The description should link Pi Web.");
                List<DataGridView> tables = FindControls<DataGridView>(form);
                Assert.AreEqual(1, tables.Count, "About should contain the information table.");
                Assert.AreEqual(5, tables[0].Rows.Count, "About table should have five rows.");
                Assert.AreEqual(2, tables[0].Columns.Count);
                bool projectUrl = false;
                foreach (DataGridViewRow row in tables[0].Rows)
                {
                    if (row.Cells.Count > 1 && Program.ProjectUrl.Equals(row.Cells[1].Value))
                        projectUrl = true;
                }
                Assert.IsTrue(projectUrl, "The project URL should be in the table.");
            }
        }

        [TestMethod]
        public void NodePromptFormCanBeConstructed()
        {
            using (NodePromptForm form = new NodePromptForm("Node.js required", "Body", true))
            {
                Assert.AreEqual("Node.js required", form.Text);
                AssertStandardWindowChrome(form);
                Assert.AreEqual(3, FindControls<Button>(form).Count);
                Assert.IsNotNull(form.CancelButton);
                Assert.AreEqual(DialogResult.Ignore, form.CancelButton.DialogResult,
                    "Esc should continue without exiting the tray.");
                Assert.AreEqual(DialogResult.Ignore, form.AcceptButton.DialogResult,
                    "Enter must not open an unsigned download by default.");
            }
            using (NodePromptForm form = new NodePromptForm("Unsupported", "Body", false))
            {
                Assert.AreEqual("Unsupported", form.Text);
                AssertStandardWindowChrome(form);
                Assert.AreEqual(2, FindControls<Button>(form).Count);
                Assert.IsNotNull(form.CancelButton);
                Assert.AreEqual(DialogResult.Ignore, form.CancelButton.DialogResult,
                    "Esc should continue without exiting the tray.");
                Assert.AreEqual(DialogResult.Ignore, form.AcceptButton.DialogResult,
                    "Enter should continue without exiting the tray when download is unavailable.");
            }
        }

        [TestMethod]
        public void NodePromptButtonsAreCompactAndBottomRight()
        {
            // Regression guard: the Node prompt once stretched its buttons into
            // full-width bars. Every dialog must use compact auto-sized buttons
            // aligned to the bottom-right like About/Settings.
            using (NodePromptForm form = new NodePromptForm("Node.js required", "Body", true))
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                FieldInfo buttonsField = typeof(NodePromptForm).GetField("_buttons", flags);
                Assert.IsNotNull(buttonsField, "The button panel field must exist.");
                FlowLayoutPanel buttons = buttonsField.GetValue(form) as FlowLayoutPanel;
                Assert.IsNotNull(buttons, "Node prompt buttons must use a flow panel like the other dialogs.");
                Assert.AreEqual(FlowDirection.RightToLeft, buttons.FlowDirection,
                    "Buttons align to the bottom-right like the other dialogs.");

                List<Button> all = FindControls<Button>(form);
                Assert.AreEqual(3, all.Count);
                foreach (Button button in all)
                {
                    Assert.IsTrue(button.AutoSize, "Buttons must be compact (auto-sized), not full-width bars.");
                    Assert.AreEqual(DockStyle.None, button.Dock, "Buttons must not stretch to fill the row.");
                }

                // Exit is the close action and stays rightmost (first in a RightToLeft flow).
                Assert.AreEqual(L.T("node.exit"), buttons.Controls[0].Text,
                    "The exit/close action stays rightmost.");
            }
        }

        [TestMethod]
        public void AdminAutostartWarningFormHasRepairAndCloseButtons()
        {
            using (AdminAutostartWarningForm form = new AdminAutostartWarningForm(
                L.T("auto.adminWritableExistingTitle"), "Body"))
            {
                Assert.AreEqual(L.T("auto.adminWritableExistingTitle"), form.Text);
                Assert.IsFalse(form.RepairSucceeded,
                    "Opening the warning must not run the repair.");
                AssertStandardWindowChrome(form);
                AssertDpiScaling(form);
                Assert.AreEqual(1, FindControls<Label>(form).FindAll(
                    delegate (Label label) { return label.Text == "Body"; }).Count);

                List<Button> buttons = FindControls<Button>(form);
                Assert.AreEqual(2, buttons.Count);
                bool fix = false;
                bool close = false;
                foreach (Button button in buttons)
                {
                    if (button.Text == L.T("auto.repair")) fix = true;
                    if (button.Text == L.T("check.close")) close = true;
                }
                Assert.IsTrue(fix, "The warning must offer the repair action.");
                Assert.IsTrue(close, "The warning must remain closable.");
                Assert.IsNotNull(form.CancelButton);
                Assert.AreEqual(DialogResult.Cancel, form.CancelButton.DialogResult);
            }
        }

        [TestMethod]
        public void SettingsFormCanBeConstructed()
        {
            Config config = new Config();
            config.Port = 30141;
            config.Language = L.Auto;
            config.InstallTag = "latest";
            using (SettingsForm form = new SettingsForm(config))
            {
                Assert.AreEqual(L.T("settings.title"), form.Text);
                AssertStandardWindowChrome(form);
                AssertDpiScaling(form);

                List<Button> buttons = FindControls<Button>(form);
                bool save = false;
                bool cancel = false;
                bool saveAndRestart = false;
                foreach (Button button in buttons)
                {
                    if (button.Text == L.T("settings.save")) save = true;
                    if (button.Text == L.T("settings.cancel")) cancel = true;
                    if (button.Text == L.T("settings.saveRestart")) saveAndRestart = true;
                }
                Assert.IsTrue(save, "Settings must expose Save.");
                Assert.IsTrue(cancel, "Settings must expose Cancel.");
                Assert.IsTrue(saveAndRestart, "Settings must expose the save-and-restart action.");
            }
        }

        [TestMethod]
        public void SettingsFormDisablesSaveWhileBusy()
        {
            Config config = new Config();
            config.Port = 30141;
            config.Language = L.Auto;
            config.InstallTag = "latest";
            using (SettingsForm form = new SettingsForm(config))
            {
                List<Button> buttons = FindControls<Button>(form);
                Button save = buttons.Find(delegate (Button b) { return b.Text == L.T("settings.save"); });
                Button saveRestart = buttons.Find(delegate (Button b) { return b.Text == L.T("settings.saveRestart"); });
                NumericUpDown port = (NumericUpDown)typeof(SettingsForm).GetField("_port",
                    BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
                Assert.IsNotNull(save);
                Assert.IsNotNull(saveRestart);
                Assert.IsTrue(port.Enabled);

                form.SetBusy(true);
                Assert.IsFalse(save.Enabled, "Save must be disabled while another operation is running.");
                Assert.IsFalse(saveRestart.Enabled,
                    "Save-and-restart must be disabled while another operation is running.");
                Assert.IsFalse(port.Enabled, "Port must be disabled while another operation is running.");

                form.SetBusy(false);
                Assert.IsTrue(save.Enabled, "Save must recover when the operation finishes.");
                Assert.IsTrue(saveRestart.Enabled,
                    "Save-and-restart must recover when the operation finishes.");
                Assert.IsTrue(port.Enabled, "Port must recover when the operation finishes.");

                form.SetPortChangeAllowed(false);
                Assert.IsFalse(port.Enabled, "Port must follow the live service state.");
                form.SetPortChangeAllowed(true);
                Assert.IsTrue(port.Enabled, "Port must enable again when the service stops.");
            }
        }

        [TestMethod]
        public void SettingsPortFieldTracksTrayPhaseChangesInRealTime()
        {
            TcpListener probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            Config config = new Config();
            config.Port = port;
            config.ConfiguredPort = port;
            config.Language = L.Auto;
            config.InstallTag = "latest";

            using (SettingsForm form = new SettingsForm(config, true))
            {
                form.Show();
                Application.DoEvents();
                NumericUpDown portBox = (NumericUpDown)typeof(SettingsForm).GetField("_port",
                    BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
                Assert.IsTrue(portBox.Enabled);

                TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(typeof(TrayApp));
                FieldInfo configField = typeof(TrayApp).GetField("_config",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                FieldInfo phaseField = typeof(TrayApp).GetField("_phaseValue",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                FieldInfo portField = typeof(TrayApp).GetField("_port",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                FieldInfo formField = typeof(TrayApp).GetField("_settingsForm",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                MethodInfo update = typeof(TrayApp).GetMethod("UpdateSettingsPortChangeState",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(update);
                configField.SetValue(app, config);
                portField.SetValue(app, port);
                formField.SetValue(app, form);

                phaseField.SetValue(app, Phase.Running);
                update.Invoke(app, new object[] { form, false });
                Assert.IsFalse(portBox.Enabled,
                    "A running service must disable the Settings port field immediately.");

                phaseField.SetValue(app, Phase.Stopped);
                update.Invoke(app, new object[] { form, false });
                DateTime deadline = DateTime.UtcNow.AddSeconds(4);
                while (!portBox.Enabled && DateTime.UtcNow < deadline)
                {
                    Application.DoEvents();
                    Thread.Sleep(20);
                }
                Assert.IsTrue(portBox.Enabled,
                    "After the service stops and the port probe confirms it is free, the port field must enable without reopening Settings.");

                phaseField.SetValue(app, Phase.Starting);
                update.Invoke(app, new object[] { form, false });
                Assert.IsFalse(portBox.Enabled,
                    "Starting the service again must disable the port field immediately.");

                phaseField.SetValue(app, Phase.PortConflict);
                update.Invoke(app, new object[] { form, false });
                Assert.IsTrue(portBox.Enabled,
                    "PortConflict must allow changing the port immediately.");
                formField.SetValue(app, null);
                form.Close();
            }
        }

        [TestMethod]
        public void SettingsRestoreDefaultResetsInstallTag()
        {
            Config config = new Config();
            config.Port = 30141;
            config.InstallTag = "0.1.0";
            config.ConfiguredInstallTag = "0.1.0";
            using (SettingsForm form = new SettingsForm(config))
            {
                Button reset = FindControls<Button>(form).Find(
                    delegate (Button b) { return b.Text == L.T("settings.restoreDefault"); });
                Assert.IsNotNull(reset, "Settings must offer a restore-default button for the service version.");
                // Consistent with the Browse/Test buttons: compact auto-sized, not stretched.
                Assert.IsTrue(reset.AutoSize, "The restore button must be auto-sized like Browse/Test.");
                Assert.AreEqual(DockStyle.None, reset.Dock, "The restore button must not stretch full-width.");
                TextBox tag = (TextBox)typeof(SettingsForm).GetField("_installTag",
                    BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
                Assert.AreEqual("0.1.0", tag.Text);
                // Raise Click directly (like RaiseFormClosing): PerformClick is a no-op
                // on a control whose form has not been shown.
                typeof(Button).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(reset, new object[] { EventArgs.Empty });
                Assert.AreEqual("latest", tag.Text, "Restore default must set the service version to latest.");
            }
        }

        [TestMethod]
        public void SettingsFormDisablesShellBrowsersWhenElevated()
        {
            Config config = new Config();
            config.Port = 30141;
            config.Language = L.Auto;
            config.InstallTag = "latest";

            using (SettingsForm form = new SettingsForm(config, true, true))
            {
                List<Button> browse = FindControls<Button>(form).FindAll(
                    delegate (Button button) { return button.Text == L.T("settings.browse"); });
                Assert.AreEqual(1, browse.Count, "Settings should have one Browse button.");
                foreach (Button button in browse)
                    Assert.IsFalse(button.Enabled,
                        "Elevated Settings must not open shell file pickers.");

                bool restricted = false;
                RichTextBox noteBox = null;
                foreach (RichTextBox note in FindControls<RichTextBox>(form))
                {
                    if (note.Text.Contains(L.T("settings.nodePath")))
                    {
                        restricted = true;
                        noteBox = note;
                    }
                }
                Assert.IsTrue(restricted,
                    "Elevated Settings must explain the restricted settings policy.");
                Assert.IsNotNull(noteBox);
                Assert.IsTrue(noteBox.Height > 20,
                    "The formatted settings note must get a usable height.");
                int nodePathIndex = noteBox.Text.IndexOf(L.T("settings.nodePath"),
                    StringComparison.Ordinal);
                Assert.IsTrue(nodePathIndex >= 0);
                noteBox.Select(nodePathIndex, L.T("settings.nodePath").Length);
                Assert.IsTrue(noteBox.SelectionFont.Bold,
                    "Option labels in the settings note must be bold.");
                noteBox.Select(0, 0);

                foreach (string fieldName in new string[]
                    { "_nodePath" })
                {
                    FieldInfo field = typeof(SettingsForm).GetField(fieldName,
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    Assert.IsNotNull(field, fieldName + " must exist.");
                    Assert.IsTrue(((TextBox)field.GetValue(form)).ReadOnly,
                        fieldName + " must be read-only while elevated.");
                }
                foreach (string fieldName in new string[] { "_autoInstall", "_installPi" })
                {
                    FieldInfo field = typeof(SettingsForm).GetField(fieldName,
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    Assert.IsNotNull(field, fieldName + " must exist.");
                    Assert.IsTrue(((CheckBox)field.GetValue(form)).Enabled,
                        fieldName + " must remain editable while elevated.");
                }
                foreach (string fieldName in new string[] { "_installTag", "_npmRegistry" })
                {
                    FieldInfo field = typeof(SettingsForm).GetField(fieldName,
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    Assert.IsNotNull(field, fieldName + " must exist.");
                    Assert.IsFalse(((TextBox)field.GetValue(form)).ReadOnly,
                        fieldName + " must remain editable while elevated.");
                }
            }
        }

        [TestMethod]
        public void SettingsFormPreservesUnknownConfiguredLanguage()
        {
            Config config = new Config();
            config.Language = "fr";
            config.InstallTag = "latest";

            using (SettingsForm form = new SettingsForm(config))
            {
                List<ComboBox> combos = FindControls<ComboBox>(form);
                Assert.AreEqual(1, combos.Count);
                Assert.IsNotNull(combos[0].SelectedItem);
                object selected = combos[0].SelectedItem;
                FieldInfo value = selected.GetType().GetField("Value",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                Assert.IsNotNull(value, "Language options must expose a selectable value.");
                Assert.AreEqual("fr", Convert.ToString(value.GetValue(selected)),
                    "Saving Settings must not silently replace an installed/configured language.");
            }
        }

        [TestMethod]
        public void SettingsSaveAndRestartRequestsRestart()
        {
            string ini = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-settings-" + Guid.NewGuid().ToString("N") + ".ini");
            try
            {
                Config config = new Config();
                config.IniPath = ini;
                config.OutputDir = Path.GetTempPath();
                config.Port = 30141;
                config.Language = L.Auto;
                config.InstallTag = "latest";

                using (SettingsForm form = new SettingsForm(config, false))
                {
                    Button restart = null;
                    foreach (Button button in FindControls<Button>(form))
                    {
                        if (button.Text == L.T("settings.saveRestart")) restart = button;
                    }
                    Assert.IsNotNull(restart, "Settings must expose the save-and-restart action.");
                    MethodInfo save = typeof(SettingsForm).GetMethod("SaveSettings",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    Assert.IsNotNull(save, "Settings must expose the save implementation.");
                    Assert.AreEqual(true, save.Invoke(form, new object[] { true }),
                        "The save-and-restart path must save successfully.");
                    Assert.IsTrue(form.RestartRequested,
                        "Save and restart must ask the tray to restart.");
                    Assert.IsTrue(form.Saved,
                        "A successful save must be visible to the tray after the form closes.");
                    Assert.AreEqual(DialogResult.OK, form.DialogResult);
                }
            }
            finally
            {
                try { File.Delete(ini); } catch (Exception) { }
            }
        }

        [TestMethod]
        public void SettingsPortProbeSaveRunsInBackground()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-settings-async-" + Guid.NewGuid().ToString("N"));
            string ini = Path.Combine(root, "pi-web-tray.ini");
            try
            {
                Directory.CreateDirectory(root);
                int freePort;
                TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                try { freePort = ((IPEndPoint)listener.LocalEndpoint).Port; }
                finally { listener.Stop(); }
                if (freePort == 30141) freePort = freePort == 65535 ? 65534 : freePort + 1;

                Config config = new Config();
                config.IniPath = ini;
                config.OutputDir = root;
                config.Port = 30141;
                config.ConfiguredPort = 30141;
                config.Language = L.Auto;
                config.InstallTag = "latest";

                using (SettingsForm form = new SettingsForm(config, true))
                {
                    IntPtr handle = form.Handle;
                    Assert.AreNotEqual(IntPtr.Zero, handle, "The form needs a handle for the async callback.");
                    FieldInfo portField = typeof(SettingsForm).GetField("_port",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    NumericUpDown port = (NumericUpDown)portField.GetValue(form);
                    port.Value = freePort;

                    MethodInfo save = typeof(SettingsForm).GetMethod("SaveSettings",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    Stopwatch elapsed = Stopwatch.StartNew();
                    object first = save.Invoke(form, new object[] { false });
                    elapsed.Stop();
                    Assert.AreEqual(false, first,
                        "A changed port must start an occupancy probe instead of saving synchronously.");
                    Assert.IsFalse(form.Saved, "The form must not close before the probe completes.");
                    Assert.IsTrue(elapsed.ElapsedMilliseconds < 1000,
                        "Starting the occupancy probe must not block the UI thread.");
                    Assert.IsFalse(port.Enabled, "The port field must be locked while probing.");
                    Button saveButton = FindControls<Button>(form).Find(
                        delegate (Button button) { return button.Text == L.T("settings.save"); });
                    Assert.IsNotNull(saveButton);
                    Assert.IsFalse(saveButton.Enabled, "Save must be locked while probing.");

                    Stopwatch wait = Stopwatch.StartNew();
                    while (!form.Saved && wait.ElapsedMilliseconds < 5000)
                    {
                        Application.DoEvents();
                        Thread.Sleep(10);
                    }
                    Assert.IsTrue(form.Saved, "The background probe must resume and finish the save.");
                    Assert.IsFalse(form.RestartRequested, "A plain Save must not request a restart.");
                    Assert.AreEqual(freePort, config.ConfiguredPort);
                    Assert.IsTrue(File.ReadAllText(ini).Contains("Port=" + freePort),
                        "The probed port must be written to the ini.");
                }
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        [TestMethod]
        public void QuotedNodePathIsAuthoritativeAcrossConfigAndSettings()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "pi-web-tray-nodepath-" + Guid.NewGuid().ToString("N"));
            string[] envNames = new string[]
            {
                "PI_WEB_TRAY_HOME", "PI_WEB_TRAY_INSTANCE", "PI_WEB_TRAY_PORT",
                "PI_WEB_TRAY_LANG", "PI_WEB_TRAY_PORTABLE", "PI_WEB_TRAY_TEST_QUOTED_NODE"
            };
            string[] originals = new string[envNames.Length];
            try
            {
                for (int i = 0; i < envNames.Length; i++)
                    originals[i] = Environment.GetEnvironmentVariable(envNames[i]);
                Directory.CreateDirectory(root);
                string nodeDir = Path.Combine(root, "node js");
                Directory.CreateDirectory(nodeDir);
                string node = Path.Combine(nodeDir, "node.exe");
                File.WriteAllBytes(node, new byte[] { 0x4D, 0x5A });
                string quoted = "\"" + node + "\"";

                Environment.SetEnvironmentVariable("PI_WEB_TRAY_TEST_QUOTED_NODE", quoted);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_HOME", root);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_INSTANCE", null);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_PORT", null);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_LANG", null);
                Environment.SetEnvironmentVariable("PI_WEB_TRAY_PORTABLE", null);
                string ini = Path.Combine(root, "pi-web-tray.ini");
                File.WriteAllText(ini,
                    "Port=30141\nNodePath=%PI_WEB_TRAY_TEST_QUOTED_NODE%\n",
                    new UTF8Encoding(false));

                Config loaded = Config.Load(false);
                Assert.IsTrue(string.Equals(node, loaded.NodePath, StringComparison.OrdinalIgnoreCase),
                    "A quoted %ENV% NodePath must expand to the absolute executable path.");
                Assert.IsFalse(loaded.NodePathInvalid,
                    "A quoted and expanded existing NodePath must not be marked invalid.");
                Assert.AreEqual("%PI_WEB_TRAY_TEST_QUOTED_NODE%", loaded.ConfiguredNodePath);
                Assert.IsTrue(EnvironmentProbe.HasUsableConfiguredNodePath(loaded),
                    "A quoted configured NodePath must stay authoritative.");
                Assert.IsTrue(EnvironmentProbe.NodeCandidates(loaded).Exists(
                    delegate (string candidate)
                    {
                        return string.Equals(candidate, node, StringComparison.OrdinalIgnoreCase);
                    }), "The quoted configured path must be the first Node candidate.");

                string invalid;
                Assert.IsFalse(Config.TryResolveNodePath(root, "C:nodejs", out invalid),
                    "A drive-relative path must not be treated as fully qualified.");

                Config settingsConfig = new Config();
                settingsConfig.IniPath = ini;
                settingsConfig.OutputDir = root;
                settingsConfig.BaseDir = root;
                settingsConfig.Port = 30141;
                settingsConfig.ConfiguredPort = 30141;
                settingsConfig.Language = L.Auto;
                settingsConfig.InstallTag = "latest";
                using (SettingsForm form = new SettingsForm(settingsConfig, true))
                {
                    TextBox nodeBox = (TextBox)typeof(SettingsForm).GetField("_nodePath",
                        BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
                    nodeBox.Text = quoted;
                    MethodInfo save = typeof(SettingsForm).GetMethod("SaveSettings",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    Assert.AreEqual(true, save.Invoke(form, new object[] { false }),
                        "Settings must accept a quoted existing NodePath.");
                    Assert.IsTrue(form.Saved);
                }
                Assert.IsTrue(string.Equals(node, settingsConfig.NodePath, StringComparison.OrdinalIgnoreCase));
                Assert.AreEqual(quoted, settingsConfig.ConfiguredNodePath);

                Config reloaded = Config.Load(false);
                Assert.IsTrue(string.Equals(node, reloaded.NodePath, StringComparison.OrdinalIgnoreCase),
                    "Reloading Settings must keep the quoted NodePath usable.");
                Assert.AreEqual(quoted, reloaded.ConfiguredNodePath,
                    "Reloading Settings must preserve the raw quoted NodePath template.");
                Assert.IsFalse(reloaded.NodePathInvalid);
                Assert.IsTrue(EnvironmentProbe.HasUsableConfiguredNodePath(reloaded));

                File.WriteAllText(ini,
                    "Port=30141\nNodePath=C:nodejs\nNodePath=\"" + node + "\"\n",
                    new UTF8Encoding(false));
                Config duplicateKeys = Config.Load(false);
                Assert.IsFalse(duplicateKeys.NodePathInvalid,
                    "A later valid duplicate NodePath key must clear an earlier invalid key.");
                Assert.IsTrue(string.Equals(node, duplicateKeys.NodePath, StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                for (int i = 0; i < envNames.Length; i++)
                    Environment.SetEnvironmentVariable(envNames[i], originals[i]);
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        [TestMethod]
        public void CheckFormReportsUnknownPortOwnerWithoutClaimingNone()
        {
            Config config = NewReportConfig();
            ProbeResult probe = new ProbeResult();
            using (CheckForm form = new CheckForm(config, probe, false, false))
            {
                Assert.IsTrue(form.ProbeIsFresh,
                    "A form opened with an existing probe already has a usable result.");
                form.ApplyProbe(probe, true, null, true);

                DataGridView software = null;
                foreach (DataGridView table in FindControls<DataGridView>(form))
                {
                    if (table.Columns.Count == 2 && table.Rows.Count == 9)
                    {
                        software = table;
                        break;
                    }
                }
                Assert.IsNotNull(software, "The software table must exist.");

                string portValue = null;
                foreach (DataGridViewRow row in software.Rows)
                {
                    if (Convert.ToString(row.Cells[0].Value) == L.T("check.port"))
                    {
                        portValue = Convert.ToString(row.Cells[1].Value);
                        break;
                    }
                }
                Assert.IsNotNull(portValue, "The port row must exist.");
                Assert.IsTrue(portValue.Contains(L.T("check.ownerUnavailable")),
                    "A failed owner probe must be shown as unknown, not as no owner.");
            }
        }

        [TestMethod]
        public void CheckFormTracksWhetherTheRefreshCompleted()
        {
            Config config = NewReportConfig();
            using (CheckForm form = new CheckForm(config, new ProbeResult(), false, true))
            {
                Assert.IsFalse(form.ProbeIsFresh,
                    "A refreshing form must not expose the placeholder as a fresh result.");
                form.ApplyProbe(new ProbeResult(), false, null);
                Assert.IsTrue(form.ProbeIsFresh,
                    "A completed refresh must mark the probe as usable.");
            }
        }

        private static Config NewReportConfig()
        {
            Config config = new Config();
            config.IniPath = "pi-web-tray.ini";
            config.OutputDir = ".";
            config.LogFile = "server.log";
            config.InstallLogFile = "install.log";
            config.UpdateLogFile = "update.log";
            return config;
        }

        [TestMethod]
        public void CheckFormLayoutFitsContent()
        {
            Config config = new Config();
            config.IniPath = "pi-web-tray.ini";
            config.OutputDir = ".";
            config.LogFile = "server.log";
            config.InstallLogFile = "install.log";
            config.UpdateLogFile = "update.log";
            ProbeResult probe = new ProbeResult();

            using (CheckForm form = new CheckForm(config, probe, false))
            {
                form.CreateControl();
                form.FitForDisplay();
                foreach (DataGridView table in FindControls<DataGridView>(form))
                {
                    Assert.IsTrue(table.Height > 0, "A report table must have a visible height.");
                    Assert.IsTrue(table.Parent != null, "A report table must live inside a group.");
                    Assert.IsTrue(table.Parent.Bottom <= form.ClientSize.Height + 1,
                        "A report table must remain inside the client area.");
                }

                // Both tables are content-sized; resizing the form must not
                // stretch the software table into an empty area.
                DataGridView softwareTable = null;
                foreach (DataGridView table in FindControls<DataGridView>(form))
                {
                    if (table.Columns.Count == 2 && table.Rows.Count == 9)
                    {
                        softwareTable = table;
                        break;
                    }
                }
                Assert.IsNotNull(softwareTable, "The software table must exist.");
                GroupBox softwareGroup = softwareTable.Parent as GroupBox;
                Assert.IsNotNull(softwareGroup, "The software table must be in a group.");

                // The default window must fit the report instead of opening with a
                // large empty strip between the last table row and the buttons.
                int contentHeight = softwareTable.ColumnHeadersHeight
                    + softwareTable.Rows.GetRowsHeight(DataGridViewElementStates.Visible) + 4;
                Assert.IsTrue(softwareTable.Height - contentHeight <= 8,
                    "The software table must not open with a large empty strip below its rows.");

                Button firstButton = FindControls<Button>(form)[0];
                FlowLayoutPanel buttonRow = firstButton.Parent as FlowLayoutPanel;
                Assert.IsNotNull(buttonRow, "The buttons must live in a button row.");
                Assert.IsTrue(buttonRow.Top - softwareGroup.Bottom <= 10,
                    "The table and the button row must not be separated by a large gap.");
                Assert.IsTrue(form.ClientSize.Height - buttonRow.Bottom <= 20,
                    "The form must not open with a large gap below the buttons.");

                // Refreshing replaces the rows and summary. It must not turn the
                // software group into an AutoSize control again.
                form.ApplyProbe(probe, false, null);
                form.FitForDisplay();
                Assert.IsTrue(softwareTable.Height - contentHeight <= 8,
                    "A refreshed report must not leave a large empty strip.");
                Assert.IsTrue(buttonRow.Top - softwareGroup.Bottom <= 10,
                    "A refreshed report must not leave a gap above the buttons.");

                form.ClientSize = new Size(1000, 800);
                form.PerformLayout();
                Assert.IsTrue(softwareTable.Height - contentHeight <= 8,
                    "Resizing the form must not stretch the software table.");
                foreach (Button button in FindControls<Button>(form))
                {
                    Assert.IsTrue(button.Parent != null, "A button must have a parent.");
                    Assert.IsTrue(button.Parent.Bottom <= form.ClientSize.Height + 1,
                        "The button row must remain inside the client area.");
                }
            }
        }

        [TestMethod]
        public void FitClientHeightCapsMinimumAndContentToShortWorkArea()
        {
            int chrome = 39;
            int available = 300 - chrome - 20;
            Assert.AreEqual(available, FormLayout.FitClientHeight(1000, 600, chrome, 300));
            Assert.AreEqual(available, FormLayout.FitClientHeight(100, 600, chrome, 300));
            Assert.AreEqual(400, FormLayout.FitClientHeight(400, 300, chrome, 1000));
        }

        [TestMethod]
        public void CheckAndSettingsRemainUsableInShortWorkArea()
        {
            Rectangle shortArea = new Rectangle(0, 0, 800, 300);
            Config checkConfig = NewReportConfig();
            using (CheckForm form = new CheckForm(checkConfig, new ProbeResult(), false))
            {
                form.CreateControl();
                form.FitForDisplay(shortArea);
                Assert.IsTrue(form.Height <= shortArea.Height,
                    "The check form must not exceed the injected work area.");
                Assert.IsTrue(form.MinimumSize.Height <= form.Height);

                Button firstButton = FindControls<Button>(form)[0];
                FlowLayoutPanel buttonRow = firstButton.Parent as FlowLayoutPanel;
                TableLayoutPanel root = (TableLayoutPanel)typeof(CheckForm).GetField("_root",
                    BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
                Assert.IsTrue(root.AutoScroll);
                Assert.IsNotNull(buttonRow);
                Assert.IsTrue(buttonRow.Bottom <= root.PreferredSize.Height,
                    "The buttons must remain reachable inside the scrollable extent.");
            }

            Config settingsConfig = NewReportConfig();
            settingsConfig.Port = 30141;
            settingsConfig.ConfiguredPort = 30141;
            settingsConfig.Language = L.Auto;
            settingsConfig.InstallTag = "latest";
            using (SettingsForm form = new SettingsForm(settingsConfig))
            {
                form.CreateControl();
                form.ApplyInitialLayout(shortArea);
                Assert.IsTrue(form.Height <= shortArea.Height,
                    "The settings form must not exceed the injected work area.");
                Assert.IsTrue(form.MinimumSize.Height <= form.Height);
                FlowLayoutPanel buttons = (FlowLayoutPanel)typeof(SettingsForm).GetField("_buttons",
                    BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
                Assert.IsTrue(buttons.Bottom <= form.ClientSize.Height,
                    "The bottom button row must remain visible.");
                foreach (Button button in buttons.Controls)
                {
                    Assert.IsTrue(button.Bottom <= form.ClientSize.Height,
                        "Every settings action must remain visible.");
                }
            }
        }

        [TestMethod]
        public void UpdateFormCanBeConstructed()
        {
            using (UpdateForm form = new UpdateForm(null))
            {
                Assert.AreEqual(L.T("update.progressTitle"), form.Text);
                AssertStandardWindowChrome(form);
                AssertDpiScaling(form);

                List<ProgressBar> bars = FindControls<ProgressBar>(form);
                Assert.AreEqual(1, bars.Count);
                Assert.AreEqual(ProgressBarStyle.Continuous, bars[0].Style,
                    "The update bar must not loop forever like a marquee.");
                form.SetState("download", 50, true);
                Assert.AreEqual(50, bars[0].Value);
                form.SetState("apply", -1, false);
                Assert.AreEqual(50, bars[0].Value,
                    "Unknown progress must preserve the last known download value.");
                Assert.IsFalse(form.ControlBox,
                    "Applying an update must remove the caption buttons.");
            }
        }

        [TestMethod]
        public void UpdateFormLayoutFitsContent()
        {
            using (UpdateForm form = new UpdateForm(null))
            {
                form.CreateControl();
                form.FitForDisplay();

                List<ProgressBar> bars = FindControls<ProgressBar>(form);
                Assert.AreEqual(1, bars.Count);
                Button cancel = FindControls<Button>(form)[0];
                FlowLayoutPanel buttonRow = cancel.Parent as FlowLayoutPanel;
                Assert.IsNotNull(buttonRow, "The cancel button must live in a button row.");
                TableLayoutPanel root = buttonRow.Parent as TableLayoutPanel;
                Assert.IsNotNull(root, "The button row must live in the root layout.");

                // The empty Percent row exists so the button row stays at the bottom
                // when the user resizes the window. At the fitted default height it
                // must collapse to zero; otherwise it shows as a blank strip between
                // the progress bar and the buttons.
                int gap = buttonRow.Top - bars[0].Bottom;
                int expectedGap = bars[0].Margin.Bottom + buttonRow.Margin.Top;
                Assert.IsTrue(gap <= expectedGap + 1,
                    "The update dialog must not open with a blank strip below the progress bar (gap "
                    + gap + "px, expected at most " + (expectedGap + 1) + "px).");
                Assert.IsTrue(form.ClientSize.Height - buttonRow.Bottom
                        <= root.Padding.Bottom + buttonRow.Margin.Bottom + 1,
                    "The update dialog must not open with a large gap below the buttons.");
                Assert.IsTrue(form.MinimumSize.Height <= form.Height,
                    "The fitted minimum must not force the empty filler row open.");
            }
        }

        // Progress ticks must not touch the window geometry. Rewriting MinimumSize or
        // ClientSize on a visible form activates it, which steals focus from another
        // window and aborts a drag; the update dialog then keeps jumping to the front.
        [TestMethod]
        public void UpdateFormProgressTicksKeepTheWindowGeometry()
        {
            using (UpdateForm form = new UpdateForm(null))
            {
                form.CreateControl();
                form.FitForDisplay();
                Size client = form.ClientSize;
                Size minimum = form.MinimumSize;
                for (int i = 0; i < 12; i++)
                {
                    form.SetState(L.T("update.status.downloadingPercent", i * 8), i * 8, true);
                    form.PerformLayout();
                }
                Assert.AreEqual(client, form.ClientSize,
                    "Progress ticks must not resize the update dialog.");
                Assert.AreEqual(minimum, form.MinimumSize,
                    "Progress ticks must not rewrite the update dialog minimum size.");
            }
        }

        [TestMethod]
        public void NodePromptLayoutFitsContent()
        {
            using (NodePromptForm form = new NodePromptForm("Node.js is required", "A short body.", false))
            {
                form.CreateControl();
                form.FitForDisplay();
                AssertNoFillerSpace(form, "_content", "_buttons");
            }
        }

        [TestMethod]
        public void AdminAutostartWarningLayoutFitsContent()
        {
            using (AdminAutostartWarningForm form = new AdminAutostartWarningForm(
                "Administrator start-at-login refused", "A short body."))
            {
                form.CreateControl();
                form.FitToContent();
                AssertNoFillerSpace(form, "_content", "_buttons");
            }
        }

        [TestMethod]
        public void InstallFormCanBeConstructed()
        {
            using (InstallForm form = new InstallForm())
            {
                Assert.AreEqual(L.T("install.progressTitle"), form.Text);
                AssertStandardWindowChrome(form);
                AssertDpiScaling(form);
            }
        }

        [TestMethod]
        public void InstallFormCompletionBlocksLateCancel()
        {
            // A close that arrives after the worker result is final must not turn a
            // completed install into a cancelled one; the owner still controls the
            // close itself.
            using (InstallForm form = new InstallForm())
            {
                form.MarkCompleted();
                FormClosingEventArgs e = new FormClosingEventArgs(CloseReason.UserClosing, false);
                RaiseFormClosing(form, e);
                Assert.IsTrue(e.Cancel, "The owner still controls the close.");
                Assert.IsFalse(form.Cancelled,
                    "A close after completion must not mark the install cancelled.");
            }

            // A close before completion still cancels the install.
            using (InstallForm form = new InstallForm())
            {
                FormClosingEventArgs e = new FormClosingEventArgs(CloseReason.UserClosing, false);
                RaiseFormClosing(form, e);
                Assert.IsTrue(e.Cancel);
                Assert.IsTrue(form.Cancelled,
                    "A close before completion cancels the install.");
            }
            Installer.ResetAbort();

            // Windows shutdown is never blocked by the install form.
            using (InstallForm form = new InstallForm())
            {
                FormClosingEventArgs e = new FormClosingEventArgs(CloseReason.WindowsShutDown, false);
                RaiseFormClosing(form, e);
                Assert.IsFalse(e.Cancel, "Windows shutdown must not be blocked.");
            }
            Installer.ResetAbort();
        }

        private static void RaiseFormClosing(Form form, FormClosingEventArgs e)
        {
            typeof(Form).GetMethod("OnFormClosing",
                BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(form, new object[] { e });
        }

        [TestMethod]
        public void LogsSubmenuPlaceholderMatchesCheckboxLayout()
        {
            Size scaling = TrayMenuCheckBoxImages.ImageSize();
            const string text = "查看服务运行日志";

            // The placeholder must be checkbox-sized and fully transparent.
            using (Image blank = TrayMenuCheckBoxImages.CreateBlank())
            {
                Assert.AreEqual(scaling, blank.Size);
                using (Bitmap bmp = new Bitmap(blank))
                {
                    Assert.AreEqual(0, bmp.GetPixel(0, 0).A, "Placeholder must be invisible.");
                    Assert.AreEqual(0, bmp.GetPixel(scaling.Width / 2, scaling.Height / 2).A,
                        "Placeholder must be invisible at its center.");
                }
            }

            // With identical text, a placeholder-image item must reserve the same
            // layout as a checkbox-image item. The logs submenu sizes its image
            // margin and row height from the images its items carry, so this is what
            // makes it align with the main menu instead of collapsing to a narrower,
            // shorter image-less row.
            using (Image checkbox = TrayMenuCheckBoxImages.Create(true))
            using (Image blank = TrayMenuCheckBoxImages.CreateBlank())
            {
                ToolStripMenuItem withCheckbox = new ToolStripMenuItem(text);
                withCheckbox.Image = checkbox;
                withCheckbox.ImageScaling = ToolStripItemImageScaling.None;
                ToolStripMenuItem withBlank = new ToolStripMenuItem(text);
                withBlank.Image = blank;
                withBlank.ImageScaling = ToolStripItemImageScaling.None;
                ToolStripMenuItem noImage = new ToolStripMenuItem(text);

                Size checkboxSize = withCheckbox.GetPreferredSize(Size.Empty);
                Size blankSize = withBlank.GetPreferredSize(Size.Empty);
                Size plainSize = noImage.GetPreferredSize(Size.Empty);

                Assert.AreEqual(checkboxSize, blankSize,
                    "A placeholder must reserve the same layout as a checkbox image.");
                Assert.IsTrue(blankSize.Height > plainSize.Height,
                    "The placeholder must restore the taller image-bearing row height.");
                Assert.IsTrue(blankSize.Width > plainSize.Width,
                    "The placeholder must reserve the image-margin column.");
            }
        }

        [TestMethod]
        public void LogFilterHandlesTextAndBraces()
        {
            string filtered = LogForm.FilterLines(
                "line one" + Environment.NewLine + "line two" + Environment.NewLine + "line three",
                "two");
            Assert.AreEqual("line two", filtered);

            string noMatch = LogForm.FilterLines("line one", "{");
            Assert.AreEqual(L.T("log.noMatches", "{"), noMatch);
        }

        [TestMethod]
        public void LogFormCanBeConstructed()
        {
            string path = Path.Combine(Path.GetTempPath(), "pi-web-tray-log-form-" + Guid.NewGuid().ToString("N") + ".log");
            try
            {
                File.WriteAllText(path, "line one" + Environment.NewLine);
                using (LogForm form = new LogForm(path, "log"))
                {
                    Assert.AreEqual("log", form.Text);
                    Assert.AreEqual(2, FindControls<TextBox>(form).Count);
                    Assert.AreEqual(L.T("log.refresh"), ((Button)form.AcceptButton).Text,
                        "Enter in the filter box must refresh, not close the viewer.");
                    AssertStandardWindowChrome(form);
                    AssertDpiScaling(form);
                }
            }
            finally
            {
                try { File.Delete(path); } catch (Exception) { }
            }
        }

        private static void AssertStandardWindowChrome(Form form)
        {
            Assert.AreEqual(FormBorderStyle.Sizable, form.FormBorderStyle,
                "Every tray window must be resizable.");
            Assert.IsTrue(form.ControlBox, "Every tray window must keep its caption buttons.");
            Assert.IsTrue(form.MinimizeBox, "Every tray window must minimize.");
            Assert.IsTrue(form.MaximizeBox, "Every tray window must maximize.");
            Assert.IsTrue(form.ShowInTaskbar, "Every tray window must appear in the taskbar.");
            Assert.IsTrue(form.MinimumSize.Width > 0 && form.MinimumSize.Height > 0,
                "A resizable tray window needs a minimum size.");
        }

        private static void AssertDpiScaling(Form form)
        {
            Assert.AreEqual(AutoScaleMode.Dpi, form.AutoScaleMode,
                "Forms must scale with the real DPI, not a font baseline.");
            Assert.AreEqual(form.CurrentAutoScaleDimensions, form.AutoScaleDimensions,
                "DPI scaling must be armed after all controls are created.");
        }

        private static void AssertNoFillerSpace(Form form, string contentFieldName,
            string buttonsFieldName)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            FieldInfo contentField = form.GetType().GetField(contentFieldName, flags);
            FieldInfo buttonsField = form.GetType().GetField(buttonsFieldName, flags);
            Assert.IsNotNull(contentField, "The content panel must exist.");
            Assert.IsNotNull(buttonsField, "The button row must exist.");
            Control content = (Control)contentField.GetValue(form);
            Control buttons = (Control)buttonsField.GetValue(form);
            Assert.IsNotNull(content);
            Assert.IsNotNull(buttons);

            int lastBottom = 0;
            foreach (Control child in content.Controls)
            {
                // Controls inside a form that has never been shown report
                // Visible=false, but their bounds are still laid out and are
                // exactly what the production window displays once shown.
                lastBottom = Math.Max(lastBottom, child.Bottom + child.Margin.Bottom);
            }

            // A content-fitted dialog must not leave the empty filler row open:
            // the only space between the last child and the button row is their
            // layout margin.
            int gap = buttons.Top - (content.Top + lastBottom);
            int expectedGap = content.Margin.Bottom + buttons.Margin.Top;
            Assert.IsTrue(gap <= expectedGap + 1,
                "The dialog must not open with a blank strip between its content and buttons (gap "
                + gap + "px, expected at most " + (expectedGap + 1) + "px).");

            TableLayoutPanel root = buttons.Parent as TableLayoutPanel;
            Assert.IsNotNull(root, "The button row must live in the root layout.");
            Assert.IsTrue(form.ClientSize.Height - buttons.Bottom
                    <= root.Padding.Bottom + buttons.Margin.Bottom + 1,
                "The dialog must not open with a large gap below the buttons.");
            Assert.IsTrue(form.MinimumSize.Height <= form.Height,
                "The fitted minimum must not force the empty filler row open.");
        }

        private static List<T> FindControls<T>(Control parent) where T : Control
        {
            List<T> controls = new List<T>();
            foreach (Control child in parent.Controls)
            {
                if (child is T) controls.Add((T)child);
                controls.AddRange(FindControls<T>(child));
            }
            return controls;
        }
    }
}
