// Pi Web Tray — Node.js setup prompt
//
// A modal warning shown when Node.js is unavailable. The tray may keep running
// and detect a later installation instead of exiting.
// It uses the same custom-window styling as the other tray dialogs
// instead of a native MessageBox.

using System;
using System.Drawing;
using System.Windows.Forms;

namespace PiWebTray
{
    internal sealed class NodePromptForm : Form
    {
        private Icon _formIcon;
        private Font _headingFont;
        private readonly TableLayoutPanel _root;
        private readonly FlowLayoutPanel _content;
        private readonly FlowLayoutPanel _buttons;
        private Control _initialFocus;

        internal NodePromptForm(string title, string body, bool canDownload)
            : this(title, body, canDownload, true, L.T("node.exit"))
        {
        }

        internal NodePromptForm(string title, string body, bool canDownload,
            bool canContinue, string closeText)
        {
            SuspendLayout();
            Text = title;
            WindowChrome.Apply(this);
            ClientSize = new Size(560, 300);
            MinimumSize = new Size(460, 260);
            try
            {
                Icon cached = Icons.Create(Icons.SetupColor);
                _formIcon = (Icon)cached.Clone();
                Icon = _formIcon;
            }
            catch (Exception)
            {
                Icon = SystemIcons.Warning;
            }

            TableLayoutPanel root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.Padding = new Padding(18);
            root.ColumnCount = 1;
            root.RowCount = 2;
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _root = root;

            FlowLayoutPanel content = new FlowLayoutPanel();
            content.Dock = DockStyle.Fill;
            content.FlowDirection = FlowDirection.TopDown;
            content.WrapContents = false;
            content.AutoScroll = true;
            _content = content;

            Label heading = FormHelpers.CreateLabel(title);
            heading.Font = new Font(Font.FontFamily, 16f, FontStyle.Bold);
            _headingFont = heading.Font;
            heading.Margin = new Padding(0, 0, 0, 16);

            Label message = FormHelpers.CreateLabel(body);
            message.MaximumSize = new Size(500, 0);
            message.Margin = new Padding(0, 0, 0, 14);

            content.Controls.Add(heading);
            content.Controls.Add(message);

            FlowLayoutPanel buttons = new FlowLayoutPanel();
            buttons.Dock = DockStyle.Fill;
            buttons.FlowDirection = FlowDirection.RightToLeft;
            buttons.AutoSize = true;
            // Match the other tray dialogs: compact auto-sized buttons aligned to
            // the bottom-right rather than full-width bars. Wrapping (instead of
            // clipping) keeps every button visible if a high-DPI Windows 7 layout
            // makes the row wider than the dialog.
            buttons.WrapContents = true;
            _buttons = buttons;

            Button exit = CreateButton(closeText);
            exit.DialogResult = DialogResult.No;

            Button keep = null;
            if (canContinue)
            {
                keep = CreateButton(L.T("node.continue"));
                keep.DialogResult = DialogResult.Ignore;
            }

            Button download = null;
            if (canDownload)
            {
                download = CreateButton(L.T("node.download"));
                download.DialogResult = DialogResult.Yes;
                // Do not make an unsigned community download the default action.
                // Enter should keep the tray running (or exit when there is no
                // "keep running" option), not open a binary download page.
                AcceptButton = keep != null ? keep : exit;
                _initialFocus = keep != null ? keep : exit;
            }
            else
            {
                // A continue button is still the safe default even when download is
                // not offered. Enter must not exit the tray in that case.
                AcceptButton = keep != null ? keep : exit;
                _initialFocus = keep != null ? keep : exit;
            }

            // RightToLeft flow: the first control added is rightmost. Keep Exit
            // rightmost (the close action), then Keep running, then Download, so
            // the visual order matches the other dialogs (actions left, close right).
            buttons.Controls.Add(exit);
            if (keep != null) buttons.Controls.Add(keep);
            if (download != null) buttons.Controls.Add(download);
            // Esc should dismiss the prompt without exiting the tray. When a
            // "continue" action exists, make it the cancel button; the explicit
            // Exit button remains the only way to shut the tray down.
            CancelButton = keep != null ? keep : exit;

            root.Controls.Add(content, 0, 0);
            root.Controls.Add(buttons, 0, 1);
            Controls.Add(root);

            ResumeLayout(false);
            PerformLayout();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (_initialFocus != null) _initialFocus.Select();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FitForDisplay();
        }

        // Separated from OnLoad so layout tests do not need an interactive desktop.
        internal void FitForDisplay()
        {
            try
            {
                // Fit before the first paint, using the same content-based sizing as
                // About and the other custom dialogs.
                int contentHeight = _content.Padding.Vertical;
                foreach (Control child in _content.Controls)
                    contentHeight = Math.Max(contentHeight, child.Bottom + child.Margin.Bottom);
                int desired = contentHeight + _content.Margin.Vertical
                    + _root.Padding.Vertical + _buttons.PreferredSize.Height
                    + _buttons.Margin.Vertical;
                FormLayout.FitContentHeight(this, desired);
            }
            catch (Exception)
            {
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _formIcon != null)
            {
                try { _formIcon.Dispose(); } catch (Exception) { }
                _formIcon = null;
            }
            if (disposing && _headingFont != null)
            {
                try { _headingFont.Dispose(); } catch (Exception) { }
                _headingFont = null;
            }
            base.Dispose(disposing);
        }

        private static Button CreateButton(string text)
        {
            Button button = new Button();
            button.Text = text;
            // Compact auto-sized buttons like the other tray dialogs; the flow
            // panel aligns them to the bottom-right.
            button.AutoSize = true;
            button.MinimumSize = new Size(88, 0);
            return button;
        }
    }
}
