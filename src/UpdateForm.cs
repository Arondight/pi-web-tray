// Pi Web Tray — update progress and cancel
//
// Checking and downloading can be cancelled. Applying the update (the elevated helper)
// cannot be cancelled safely, so the button is disabled in that stage.

using System;
using System.Drawing;
using System.Windows.Forms;

namespace PiWebTray
{
    internal sealed class UpdateForm : Form
    {
        private readonly TableLayoutPanel _root;
        private readonly Label _status;
        private readonly ProgressBar _progress;
        private readonly Button _cancel;
        private readonly Action _onCancel;
        private bool _allowClose;
        private bool _userResized;

        internal bool Cancelled { get; private set; }

        internal UpdateForm(Action onCancel)
        {
            SuspendLayout();
            _onCancel = onCancel;

            Text = L.T("update.progressTitle");
            WindowChrome.Apply(this);
            ClientSize = new Size(560, 190);
            MinimumSize = new Size(480, 220);
            Icon = Icons.WindowIcon();

            TableLayoutPanel root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.Padding = new Padding(14);
            root.ColumnCount = 1;
            root.RowCount = 4;
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            // The button row stays at the bottom when the window is resized.
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _root = root;

            _status = new Label();
            _status.AutoSize = true;
            _status.Margin = new Padding(0, 0, 0, 10);

            _progress = new ProgressBar();
            _progress.Dock = DockStyle.Fill;
            _progress.Height = 18;
            // A marquee bar restarts forever, which looks like an update that never
            // completes. Keep one continuous bar: checking starts at 0, download
            // advances it, and applying leaves it at 100.
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Margin = new Padding(0, 0, 0, 10);

            FlowLayoutPanel buttons = new FlowLayoutPanel();
            buttons.Dock = DockStyle.Fill;
            buttons.FlowDirection = FlowDirection.RightToLeft;
            buttons.AutoSize = true;
            buttons.WrapContents = false;

            _cancel = new Button();
            _cancel.Text = L.T("update.cancel");
            _cancel.AutoSize = true;
            _cancel.MinimumSize = new Size(88, 0);
            _cancel.Click += delegate { CancelUpdate(); };

            buttons.Controls.Add(_cancel);

            root.Controls.Add(_status, 0, 0);
            root.Controls.Add(_progress, 0, 1);
            root.Controls.Add(buttons, 0, 3);
            Controls.Add(root);

            // A content-based fit must not undo a size the user chose.
            ResizeBegin += delegate { _userResized = true; };

            ResumeLayout(false);
            PerformLayout();

            CancelButton = _cancel;
            SetState(L.T("update.status.checking"), -1, true);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FitForDisplay();
        }

        // Separated from OnLoad so layout tests do not need an interactive desktop.
        internal void FitForDisplay()
        {
            // Fit before the first paint; OnShown would show the default height
            // for one frame and then visibly shrink the window.
            FitHeight();
        }

        // Status messages can grow after the dialog is shown. Re-fit the initial
        // height so the button row is not clipped by a wrapped message; a user
        // resize or a maximized window wins over this content-based height.
        private void FitHeight()
        {
            // A user resize wins over the content-based default height; a
            // maximized window must not be restored by a status update.
            if (_userResized || WindowState != FormWindowState.Normal) return;
            try
            {
                PerformLayout();
                // The constructor minimum is a safe fallback while the controls
                // are not laid out yet, but it is taller than the content. Lower
                // it so the empty Percent row collapses instead of showing a
                // blank strip below the progress bar.
                FormLayout.FitContentHeight(this, _root.PreferredSize.Height);
            }
            catch (Exception)
            {
            }
        }

        internal void SetState(string status, int percent, bool cancellable)
        {
            if (IsDisposed) return;
            string text = status ?? "";
            bool statusChanged = !string.Equals(_status.Text, text, StringComparison.Ordinal);
            if (statusChanged) _status.Text = text;

            // Unknown progress keeps the last known value. This also keeps the
            // completed download at 100% while the update is being applied.
            if (percent >= 0)
            {
                if (_progress.Style != ProgressBarStyle.Continuous)
                    _progress.Style = ProgressBarStyle.Continuous;
                int value = Math.Max(0, Math.Min(100, percent));
                if (value < _progress.Minimum) value = _progress.Minimum;
                _progress.Value = value;
            }

            bool canCancel = cancellable && !Cancelled;
            _cancel.Enabled = canCancel;
            _cancel.Text = Cancelled ? L.T("update.cancelling") : L.T("update.cancel");
            // Applying an update cannot be cancelled safely. Remove the caption
            // buttons during that stage instead of leaving an ineffective close
            // button visible.
            if (ControlBox != canCancel) ControlBox = canCancel;
            // Only a message that actually changed can need a new height. Refitting
            // on every progress tick would keep activating the window.
            if (statusChanged && IsHandleCreated && Visible) FitHeight();
        }

        internal void CloseFromOwner()
        {
            _allowClose = true;
            Close();
        }

        private void CancelUpdate()
        {
            if (IsDisposed) return;
            if (Cancelled || !_cancel.Enabled) return;
            Cancelled = true;
            _cancel.Enabled = false;
            _cancel.Text = L.T("update.cancelling");
            if (_onCancel != null)
            {
                try { _onCancel(); } catch (Exception) { }
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_allowClose && e.CloseReason != CloseReason.WindowsShutDown)
            {
                // Use the Cancel button so the tray can stop the worker and ignore a
                // late result; closing the window directly would race the worker.
                e.Cancel = true;
                // Cancel through the message loop: CancelUpdate closes this form via the
                // tray, and re-entering Close() from inside FormClosing is not safe.
                if (_cancel.Enabled)
                {
                    try { BeginInvoke(new Action(CancelUpdate)); } catch (Exception) { }
                }
                return;
            }
            base.OnFormClosing(e);
        }
    }
}
