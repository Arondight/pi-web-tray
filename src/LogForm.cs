// Pi Web Tray — live log viewer
//
// Opens service/install/update logs without taking a snapshot, so the view keeps
// following a running service. Only the last part of a large file is read. The view
// can be paused and filtered without losing the scroll position.

using System;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace PiWebTray
{
    internal sealed class LogForm : Form
    {
        private const int TailBytes = 128 * 1024;

        private readonly string _path;
        private readonly TextBox _text;
        private Font _textFont;
        private readonly TextBox _filter;
        private readonly Button _pause;
        private readonly Label _state;
        private readonly Timer _timer;
        private long _lastLength = -1;
        private DateTime _lastWriteUtc = DateTime.MinValue;
        private bool _paused;
        private bool _initialScrollDone;
        // Incremental reader state: the normalized tail of the file and how many bytes
        // of it have already been consumed. Re-reading the whole tail every second made
        // a busy log with a filter re-split the whole buffer on each tick.
        private string _tailText = "";
        private long _readOffset = -1;
        private string _appliedFilter = null;
        // Identity of the file the offset belongs to. An append keeps both, a rotation
        // (rename + new file) or an in-place rewrite changes at least one of them.
        private DateTime _creationUtc = DateTime.MinValue;
        private byte[] _headBytes;
        private FileStream _reader;
        private StreamReader _textReader;

        internal LogForm(string path, string title)
        {
            SuspendLayout();
            _path = path;

            Text = title;
            WindowChrome.Apply(this);
            ClientSize = new Size(760, 520);
            MinimumSize = new Size(560, 360);
            Icon = Icons.WindowIcon();

            TableLayoutPanel root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.Padding = new Padding(10);
            root.ColumnCount = 1;
            root.RowCount = 3;
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            FlowLayoutPanel toolbar = new FlowLayoutPanel();
            toolbar.Dock = DockStyle.Fill;
            toolbar.AutoSize = true;
            toolbar.WrapContents = true;
            toolbar.Margin = new Padding(0, 0, 0, 6);

            Label filterLabel = new Label();
            filterLabel.Text = L.T("log.filter");
            filterLabel.AutoSize = true;
            filterLabel.Margin = new Padding(0, 7, 6, 0);

            _filter = new TextBox();
            _filter.Width = 240;
            _filter.Margin = new Padding(0, 3, 10, 0);
            _filter.TextChanged += delegate
            {
                if (_paused) RefreshFilteredBuffer();
                else RefreshLog(true);
            };

            _pause = new Button();
            _pause.Text = L.T("log.pause");
            _pause.AutoSize = true;
            _pause.MinimumSize = new Size(88, 0);
            _pause.Margin = new Padding(0, 2, 10, 0);
            _pause.Click += delegate { TogglePause(); };

            _state = new Label();
            _state.AutoSize = true;
            _state.Margin = new Padding(0, 7, 0, 0);
            _state.Text = L.T("log.live");

            toolbar.Controls.Add(filterLabel);
            toolbar.Controls.Add(_filter);
            toolbar.Controls.Add(_pause);
            toolbar.Controls.Add(_state);

            _text = new TextBox();
            _text.Dock = DockStyle.Fill;
            _text.Multiline = true;
            _text.ReadOnly = true;
            _text.ScrollBars = ScrollBars.Both;
            _text.WordWrap = false;
            _text.BackColor = SystemColors.Window;
            _text.Font = new Font("Consolas", 9f);
            _textFont = _text.Font;

            FlowLayoutPanel buttons = new FlowLayoutPanel();
            buttons.Dock = DockStyle.Fill;
            buttons.FlowDirection = FlowDirection.RightToLeft;
            buttons.AutoSize = true;
            buttons.WrapContents = false;

            Button close = new Button();
            close.Text = L.T("log.close");
            close.AutoSize = true;
            close.MinimumSize = new Size(88, 0);
            close.Click += delegate { Close(); };

            Button refresh = new Button();
            refresh.Text = L.T("log.refresh");
            refresh.AutoSize = true;
            refresh.MinimumSize = new Size(88, 0);
            refresh.Click += delegate { RefreshLog(true); };

            buttons.Controls.Add(close);
            buttons.Controls.Add(refresh);

            root.Controls.Add(toolbar, 0, 0);
            root.Controls.Add(_text, 0, 1);
            root.Controls.Add(buttons, 0, 2);
            Controls.Add(root);

            ResumeLayout(false);
            PerformLayout();

            // Enter in the filter box should apply/refresh the view, not close the
            // log window.
            AcceptButton = refresh;
            CancelButton = close;

            _timer = new Timer();
            _timer.Interval = 1000;
            _timer.Tick += delegate { RefreshLog(false); };
            _timer.Start();

            RefreshLog(true);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            // The 96-DPI default is larger than a 200% 1080p work area.
            FormLayout.FitToWorkingArea(this);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // RefreshLog runs in the constructor before the TextBox has a window
            // handle, so ScrollToCaret there does not reliably position the view.
            // Scroll once after the control is visible, then let the timer follow.
            if (_initialScrollDone) return;
            _initialScrollDone = true;
            ScrollToBottom();
        }

        private void TogglePause()
        {
            _paused = !_paused;
            _pause.Text = _paused ? L.T("log.resume") : L.T("log.pause");
            UpdateState();
            if (!_paused) RefreshLog(true);
        }

        private void UpdateState()
        {
            string state = _paused ? L.T("log.paused") : L.T("log.live");
            if ((_filter.Text ?? "").Trim().Length > 0) state += " · " + L.T("log.filtered");
            _state.Text = state;
        }

        internal void RefreshLog(bool force)
        {
            if (_paused && !force) return;

            try
            {
                if (!File.Exists(_path))
                {
                    _lastLength = -1;
                    _lastWriteUtc = DateTime.MinValue;
                    _readOffset = -1;
                    _tailText = "";
                    _appliedFilter = null;
                    _creationUtc = DateTime.MinValue;
                    _headBytes = null;
                    CloseReader();
                    if (force)
                    {
                        _text.Text = "";
                        UpdateState();
                    }
                    return;
                }

                FileInfo info = new FileInfo(_path);
                if (!force && info.Length == _lastLength && info.LastWriteTimeUtc == _lastWriteUtc)
                    return;
                long newLength = info.Length;
                DateTime newWriteUtc = info.LastWriteTimeUtc;

                bool atBottom = IsScrolledToBottom();
                int firstLine = 0;
                if (!atBottom && _text.TextLength > 0)
                {
                    int firstChar = _text.GetCharIndexFromPosition(new Point(1, 1));
                    firstLine = Math.Max(0, _text.GetLineFromCharIndex(firstChar));
                }

                string filter = (_filter.Text ?? "").Trim();
                bool filterChanged = !string.Equals(filter, _appliedFilter, StringComparison.Ordinal);

                // Read only what was appended since the last refresh. A truncated or
                // replaced file (log rotation) and the first read fall back to the tail.
                bool reset;
                long nextOffset;
                string chunk = ReadAppended(newLength, info.CreationTimeUtc, out reset,
                    out nextOffset);
                string added = "";
                if (reset)
                {
                    string tail = ReadTail(out nextOffset);
                    if (tail == null)
                    {
                        if (force) _text.Text = L.T("update.error.unsafePath");
                        return;
                    }
                    _tailText = tail;
                    _readOffset = nextOffset;
                    _creationUtc = info.CreationTimeUtc;
                    filterChanged = true;
                }
                else
                {
                    _readOffset = nextOffset;
                    if (chunk.Length > 0)
                    {
                        string oldTail = _tailText ?? "";
                        string joined = JoinChunk(oldTail, NormalizeLineEndings(chunk));
                        if (joined.Length >= oldTail.Length)
                            added = joined.Substring(oldTail.Length);
                        _tailText = CapTail(joined);
                    }
                }

                // Appending to the control is much cheaper than rebuilding the text, so
                // use that path while the view is unfiltered and scrolled to the end.
                bool appendOnly = !filterChanged && filter.Length == 0 && atBottom
                    && added.Length > 0;
                if (appendOnly)
                {
                    _text.AppendText(added);
                    if (_text.TextLength > TailBytes)
                    {
                        // Keep the control bounded like the file tail; rare.
                        _text.Text = _tailText;
                        filterChanged = true;
                    }
                    ScrollToBottom();
                }
                if (!appendOnly || filterChanged)
                {
                    string text = filter.Length > 0 ? FilterLines(_tailText, filter) : _tailText;
                    _text.Text = text;
                    if (atBottom) ScrollToBottom();
                    else RestoreLine(firstLine);
                }

                _appliedFilter = filter;
                UpdateState();
                _lastLength = _readOffset;
                _lastWriteUtc = newWriteUtc;
            }
            catch (Exception ex)
            {
                if (force) _text.Text = ex.Message;
            }
        }

        // Open the log through a verified handle: the path is user-writable and a
        // planted link must not redirect this read.
        private FileStream OpenVerified()
        {
            FileStream stream = null;
            try
            {
                stream = new FileStream(_path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                if (!LogHost.HandleMatchesExpectedPath(stream, _path)
                    || PathSafety.HasMultipleLinks(stream.SafeFileHandle))
                {
                    stream.Dispose();
                    return null;
                }
                return stream;
            }
            catch (Exception)
            {
                if (stream != null) { try { stream.Dispose(); } catch (Exception) { } }
                return null;
            }
        }

        // Re-render the already buffered tail when the filter changes while paused;
        // editing the filter must not pull new lines while the view is paused.
        private void RefreshFilteredBuffer()
        {
            try
            {
                bool atBottom = IsScrolledToBottom();
                int firstLine = 0;
                if (!atBottom && _text.TextLength > 0)
                {
                    int firstChar = _text.GetCharIndexFromPosition(new Point(1, 1));
                    firstLine = Math.Max(0, _text.GetLineFromCharIndex(firstChar));
                }
                string filter = (_filter.Text ?? "").Trim();
                _appliedFilter = filter;
                _text.Text = filter.Length > 0
                    ? FilterLines(_tailText, filter) : _tailText;
                if (atBottom) ScrollToBottom();
                else RestoreLine(firstLine);
                UpdateState();
            }
            catch (Exception)
            {
            }
        }

        // Bytes appended since the last refresh. reset is set when the file shrank, was
        // replaced, or was rewritten in place, and the caller must read the tail again.
        // nextOffset is the file position actually consumed so a write racing the
        // snapshot length cannot make the next refresh append the same bytes twice.
        private string ReadAppended(long length, DateTime creationUtc, out bool reset,
            out long nextOffset)
        {
            reset = false;
            nextOffset = _readOffset;
            if (_reader == null || _textReader == null || _readOffset < 0
                || length < _readOffset
                || (_creationUtc != DateTime.MinValue && creationUtc != _creationUtc))
            {
                reset = true;
                CloseReader();
                return "";
            }
            if (length == _readOffset) return "";
            using (FileStream stream = OpenVerified())
            {
                if (stream == null || stream.Length < _readOffset || !HeadMatches(stream))
                {
                    reset = true;
                    CloseReader();
                    return "";
                }
            }
            try
            {
                // This reader belongs to the verified file identity and preserves the
                // decoder/BOM state when a character spans two refreshes.
                string text = _textReader.ReadToEnd();
                nextOffset = _reader.Position;
                return text;
            }
            catch (Exception)
            {
                reset = true;
                CloseReader();
                return "";
            }
        }

        private void CloseReader()
        {
            if (_textReader != null) _textReader.Dispose();
            if (_reader != null) _reader.Dispose();
            _textReader = null;
            _reader = null;
        }

        // The first bytes of a log never change unless the file was replaced or
        // truncated and rewritten. Comparing them catches an in-place rewrite whose new
        // content happens to be longer than the previous read offset.
        private bool HeadMatches(FileStream stream)
        {
            byte[] head = ReadHead(stream);
            if (head == null) return false;
            byte[] expected = _headBytes;
            if (expected == null || expected.Length == 0) return true;
            // The fingerprint stores the first min(64, file length) bytes. A small
            // file that later grows keeps that prefix at the start of the longer
            // head, so compare only the stored prefix instead of requiring the
            // head read length to stay identical.
            if (head.Length < expected.Length) return false;
            for (int i = 0; i < expected.Length; i++)
            {
                if (expected[i] != head[i]) return false;
            }
            return true;
        }

        private static byte[] ReadHead(FileStream stream)
        {
            try
            {
                long restore = stream.Position;
                stream.Seek(0, SeekOrigin.Begin);
                byte[] buffer = new byte[64];
                int read = stream.Read(buffer, 0, buffer.Length);
                stream.Seek(restore, SeekOrigin.Begin);
                if (read <= 0) return new byte[0];
                byte[] head = new byte[read];
                Array.Copy(buffer, head, read);
                return head;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // Last part of the log, normalized. Null means the path is not readable through
        // a verified handle.
        private string ReadTail(out long nextOffset)
        {
            nextOffset = _readOffset;
            CloseReader();
            _reader = OpenVerified();
            if (_reader == null) return null;
            try
            {
                long length = _reader.Length;
                long start = Math.Max(0, length - TailBytes);
                bool truncated = start > 0;
                // Capture the identity bytes before the persistent reader starts.
                _headBytes = ReadHead(_reader);
                if (!truncated && length < 3)
                {
                    // StreamReader decides whether a BOM exists during its first read.
                    // If the file was empty, or a BOM prefix is still split, defer the
                    // reader so the next refresh can make that decision with enough bytes.
                    _reader.Seek(0, SeekOrigin.Begin);
                    int first = _reader.ReadByte();
                    if (first < 0 || first == 0xEF)
                    {
                        bool prefix = first < 0;
                        if (first == 0xEF)
                        {
                            int second = _reader.ReadByte();
                            prefix = second < 0 || second == 0xBB;
                        }
                        if (prefix)
                        {
                            nextOffset = 0;
                            return "";
                        }
                    }
                }
                if (truncated)
                {
                    // A byte cap may land inside a UTF-8 sequence. Move back over
                    // continuation bytes so the whole character remains in the tail.
                    for (int moved = 0; moved < 3 && start > 0; moved++)
                    {
                        _reader.Seek(start, SeekOrigin.Begin);
                        if ((_reader.ReadByte() & 0xC0) != 0x80) break;
                        start--;
                    }
                }
                _reader.Seek(start, SeekOrigin.Begin);
                _textReader = new StreamReader(_reader, Encoding.UTF8, true);
                string text = _textReader.ReadToEnd();
                nextOffset = _reader.Position;
                text = NormalizeLineEndings(text);
                if (truncated) text = L.T("log.truncated") + Environment.NewLine + text;
                return text;
            }
            catch (Exception)
            {
                CloseReader();
                return null;
            }
        }

        // A chunk can start with the second half of a CRLF pair that was split between
        // two reads; dropping it keeps the joined text free of blank lines.
        private static string JoinChunk(string tail, string chunk)
        {
            if (string.IsNullOrEmpty(chunk)) return tail ?? "";
            string head = tail ?? "";
            if (head.Length > 0 && head[head.Length - 1] == (char)10
                && (chunk[0] == (char)13 || chunk[0] == (char)10))
            {
                chunk = chunk.TrimStart((char)13, (char)10);
            }
            return head + chunk;
        }

        // Keep the buffered tail bounded, cutting at a line boundary when possible.
        private static string CapTail(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            if (text.Length <= TailBytes) return text;
            int cut = text.Length - TailBytes;
            int newline = text.IndexOf((char)10, cut);
            if (newline >= 0 && newline + 1 < text.Length) cut = newline + 1;
            if (cut > 0 && cut < text.Length && char.IsLowSurrogate(text[cut])) cut--;
            return text.Substring(cut);
        }

        private void RestoreLine(int firstLine)
        {
            int lineCount = _text.GetLineFromCharIndex(_text.TextLength);
            if (firstLine > lineCount) firstLine = lineCount;
            int index = _text.GetFirstCharIndexFromLine(firstLine);
            if (index < 0) index = Math.Min(_text.TextLength, firstLine);
            _text.SelectionStart = Math.Min(index, _text.TextLength);
            _text.SelectionLength = 0;
            _text.ScrollToCaret();
        }

        // SelectionStart does not move when the user scrolls with the wheel or the
        // scrollbar. Use the last visible character instead, and preserve a selection
        // rather than yanking the view to the end when new lines arrive.
        private bool IsScrolledToBottom()
        {
            if (_text.TextLength == 0) return true;
            if (_text.SelectionLength > 0) return false;

            try
            {
                int lastChar = _text.TextLength - 1;
                int y = Math.Max(1, _text.ClientSize.Height - 2);
                int lastVisible = _text.GetCharIndexFromPosition(new Point(1, y));
                // GetCharIndexFromPosition returns the character at the start of the
                // last visible line, not the last character of the document. Compare
                // line numbers instead; comparing character indexes reported "not at
                // bottom" even when the final line was fully visible.
                int lastVisibleLine = _text.GetLineFromCharIndex(lastVisible);
                int lastLine = _text.GetLineFromCharIndex(lastChar);
                return IsLastLineVisible(lastVisibleLine, lastLine);
            }
            catch (Exception)
            {
                return _text.SelectionStart >= Math.Max(0, _text.TextLength - 2);
            }
        }

        internal static bool IsLastLineVisible(int lastVisibleLine, int lastLine)
        {
            return lastVisibleLine >= lastLine;
        }

        private void ScrollToBottom()
        {
            if (_text.IsDisposed) return;
            _text.SelectionStart = _text.TextLength;
            _text.SelectionLength = 0;
            _text.ScrollToCaret();
        }

        internal static string NormalizeLineEndings(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            return text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", Environment.NewLine);
        }

        internal static string FilterLines(string text, string filter)
        {
            StringBuilder sb = new StringBuilder();
            int matches = 0;
            string[] lines = text.Split(new string[] { "\r\n", "\n" }, StringSplitOptions.None);
            foreach (string line in lines)
            {
                if (line.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (matches > 0) sb.AppendLine();
                sb.Append(line);
                matches++;
            }

            if (matches == 0) return L.T("log.noMatches", filter);
            return sb.ToString();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _timer.Stop(); _timer.Dispose(); } catch (Exception) { }
                CloseReader();
                if (_textFont != null)
                {
                    try { _textFont.Dispose(); } catch (Exception) { }
                    _textFont = null;
                }
            }
            base.Dispose(disposing);
        }
    }
}
