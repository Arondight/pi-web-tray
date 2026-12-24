// Pi Web Tray — rotating log host for the service
//
// cmd keeps its redirected file handle open for the whole life of node, so the tray
// cannot rotate server.log while the service runs. The service output is piped to this
// mode instead: it owns the file handle and can rotate the log at any time.

using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

namespace PiWebTray
{
    internal static class LogHost
    {
        internal static int Run(string[] args)
        {
            int index = Array.FindIndex(args, delegate (string item)
            {
                return string.Equals(item, "--log-host", StringComparison.OrdinalIgnoreCase);
            });
            if (index < 0 || index + 1 >= args.Length) return 2;

            string path = args[index + 1];
            if (string.IsNullOrEmpty(path)) return 2;

            // This process can be started by an elevated tray. Never let a forged
            // --log-host argument append to an arbitrary protected file.
            if (!IsExpectedLogPath(path)) return 2;

            long maxBytes = 4 * 1024 * 1024;
            if (index + 2 < args.Length)
            {
                if (!long.TryParse(args[index + 2], NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out maxBytes)
                    || maxBytes < 1024 * 1024 || maxBytes > 64L * 1024 * 1024)
                {
                    return 2;
                }
            }

            // Do not pretend to host a log that cannot be opened. The tray's
            // --log-host-check already probes this, but a direct invocation must
            // fail visibly instead of silently discarding service output.
            if (!CanOpenForAppend(path)) return 2;
            try
            {
                using (Stream input = Console.OpenStandardInput())
                {
                    Append(input, path, maxBytes);
                }
                return 0;
            }
            catch (Exception)
            {
                return 1;
            }
        }

        // The log file may be locked by a viewer, so a failed rotation is ignored and the
        // host keeps consuming its input instead of stalling the service.
        internal static void Append(Stream input, string path, long maxBytes)
        {
            FileStream output = Open(path);
            using (StreamReader reader = new StreamReader(input, Encoding.UTF8, true, 81920, true))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (output == null)
                    {
                        output = Open(path);
                        if (output == null) continue;
                    }

                    try
                    {
                        // Format service output through the same timestamp/redaction
                        // rules as the tray and helper logs. Use the Windows line ending:
                        // the tray's TextBox and Notepad only treat CRLF as a line break.
                        byte[] bytes = Encoding.UTF8.GetBytes(
                            LogWriter.FormatLine(line) + Environment.NewLine);
                        if (output.Length > 0 && output.Length + bytes.Length > maxBytes)
                        {
                            output.Dispose();
                            output = null;
                            Rotate(path);
                            output = Open(path);
                        }
                        if (output == null) continue;
                        output.Write(bytes, 0, bytes.Length);
                        output.Flush();
                    }
                    catch (Exception)
                    {
                        try { output.Dispose(); } catch (Exception) { }
                        output = null;
                    }
                }
            }

            if (output != null)
            {
                try { output.Dispose(); } catch (Exception) { }
            }
        }

        // Only the two locations the tray actually configures are accepted, and only
        // for the fixed server.log name. This prevents --log-host from creating or
        // rotating arbitrary files even when the process is elevated.
        internal static bool IsExpectedLogPath(string path)
        {
            try
            {
                string full = Path.GetFullPath(path)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!string.Equals(Path.GetFileName(full), "server.log",
                        StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                if (PathSafety.ContainsReparsePoint(full)) return false;

                string dataLog = Path.Combine(
                    Path.GetFullPath(TrayState.Folder).TrimEnd(
                        Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    "server.log");
                string baseLog = Path.Combine(
                    Path.GetFullPath(Path.GetDirectoryName(Application.ExecutablePath))
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    "server.log");
                return string.Equals(full, dataLog, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(full, baseLog, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        // The log path can be swapped for a reparse point after the initial check
        // (or between rotations). Revalidate every open so an elevated log host never
        // follows a link planted in the user-writable data directory.
        internal static bool CanOpenForAppend(string path)
        {
            using (FileStream stream = Open(path))
            {
                return stream != null;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle file,
            StringBuilder path, uint pathLength, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string fileName,
            uint desiredAccess, uint shareMode, IntPtr securityAttributes,
            uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("ntdll.dll")]
        private static extern int NtSetInformationFile(SafeFileHandle file,
            out IoStatusBlock ioStatusBlock, IntPtr fileInformation,
            uint bufferSize, int informationClass);

        [StructLayout(LayoutKind.Sequential)]
        private struct IoStatusBlock
        {
            public int Status;
            public IntPtr Information;
        }

        private const uint GenericRead = 0x80000000;
        private const uint GenericWrite = 0x40000000;
        private const uint Delete = 0x00010000;
        private const uint FileShareReadWriteDelete = 0x00000007;
        private const uint OpenExisting = 3;
        private const uint FileFlagBackupSemantics = 0x02000000;
        private const uint FileFlagOpenReparsePoint = 0x00200000;
        private const int FileRenameInformation = 10;

        private static FileStream Open(string path)
        {
            FileStream stream = null;
            try
            {
                if (!IsExpectedLogPath(path)) return null;
                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                // The path can be replaced by a reparse point between the check above
                // and CreateFile. Ask the opened handle for its final path: a handle
                // cannot be redirected afterwards, and an elevated log host must not
                // append to a target outside the expected user log directory.
                if (!HandleMatchesExpectedPath(stream, path))
                {
                    stream.Dispose();
                    return null;
                }
                if (PathSafety.HasMultipleLinks(stream.SafeFileHandle))
                {
                    stream.Dispose();
                    return null;
                }
                return stream;
            }
            catch (Exception)
            {
                try { if (stream != null) stream.Dispose(); } catch (Exception) { }
                return null;
            }
        }

        internal static bool HandleMatchesExpectedPath(FileStream stream, string expected)
        {
            try
            {
                if (stream == null) return false;
                string final = FinalPath(stream.SafeFileHandle);
                if (string.IsNullOrEmpty(final)) return false;
                expected = Path.GetFullPath(expected);
                if (!string.Equals(final, expected, StringComparison.OrdinalIgnoreCase))
                {
                    // A subst drive, an 8.3 alias or a mapped drive can name the
                    // same file with a different spelling. Compare the opened
                    // handle with the expected path, but still reject a reparse
                    // point at the expected name before opening it again.
                    if (PathSafety.ContainsReparsePoint(expected)) return false;
                    if (!PathSafety.SameFile(stream.SafeFileHandle, expected))
                    {
                        // A file created with FileShare.None cannot be opened a
                        // second time for the identity check. Resolve its parent
                        // directory instead; the reparse check above still applies.
                        string canonicalExpected = PathSafety.CanonicalParentPath(expected);
                        if (string.IsNullOrEmpty(canonicalExpected)
                            || !string.Equals(final, canonicalExpected,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            return false;
                        }
                    }
                }
                return !PathSafety.ContainsReparsePoint(final);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string FinalPath(SafeFileHandle handle)
        {
            try
            {
                if (handle == null || handle.IsInvalid) return "";
                StringBuilder buffer = new StringBuilder(32768);
                uint length = GetFinalPathNameByHandle(handle, buffer,
                    (uint)buffer.Capacity, 0);
                if (length == 0 || length >= buffer.Capacity) return "";
                string final = buffer.ToString();
                if (final.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                    final = @"\\" + final.Substring(8);
                else if (final.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
                    final = final.Substring(4);
                return Path.GetFullPath(final);
            }
            catch (Exception)
            {
                return "";
            }
        }

        // Rename through an opened source handle into an opened, verified parent
        // directory. The destination is only the backup leaf relative to that parent
        // handle, so a directory spelling swapped after the checks cannot redirect the
        // backup: the kernel resolves the name against the handle, never the path.
        internal static bool Rotate(string path)
        {
            return Rotate(path, null);
        }

        // beforeRename runs after every check and handle open, immediately before the
        // native rename. Tests use it to substitute the parent directory at exactly
        // that race window; production callers pass nothing and behave as before.
        internal static bool Rotate(string path, Action beforeRename)
        {
            SafeFileHandle sourceHandle = null;
            FileStream source = null;
            SafeFileHandle parent = null;
            IntPtr information = IntPtr.Zero;
            try
            {
                if (string.IsNullOrEmpty(path)) return false;
                string full = Path.GetFullPath(path);
                string directory = Path.GetDirectoryName(full);
                string leaf = Path.GetFileName(full);
                if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(leaf)) return false;
                string backupLeaf = leaf + ".1";
                string backup = Path.Combine(directory, backupLeaf);
                if (PathSafety.ContainsReparsePoint(full)
                    || PathSafety.ContainsReparsePoint(backup)) return false;

                // DELETE is requested only for rotation. Normal log appenders retain
                // their existing sharing behavior when a viewer holds the log open.
                sourceHandle = CreateFileW(full, GenericRead | GenericWrite | Delete,
                    FileShareReadWriteDelete, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
                if (sourceHandle.IsInvalid) return false;
                source = new FileStream(sourceHandle, FileAccess.ReadWrite, 4096, false);
                sourceHandle = null; // The FileStream now owns the handle.
                if (!HandleMatchesExpectedPath(source, full)
                    || PathSafety.HasMultipleLinks(source.SafeFileHandle)) return false;

                // Open the destination's parent and verify it before the rename.
                // OPEN_REPARSE_POINT opens a junction planted at the parent as the
                // link itself, so the attribute check rejects it instead of following
                // it into another directory.
                parent = CreateFileW(directory, GenericRead | GenericWrite,
                    FileShareReadWriteDelete, IntPtr.Zero, OpenExisting,
                    FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
                if (parent.IsInvalid) return false;
                if (!HandleMatchesExpectedDirectory(parent, directory)) return false;

                // FILE_RENAME_INFORMATION has a variable-length UTF-16 filename. Its
                // native layout uses an 8-byte HANDLE on x64 and a 4-byte HANDLE on x86.
                // RootDirectory is the verified parent handle and FileName is only the
                // relative backup leaf, so no absolute destination is re-resolved.
                int rootOffset = IntPtr.Size == 8 ? 8 : 4;
                int lengthOffset = rootOffset + IntPtr.Size;
                int nameOffset = lengthOffset + sizeof(uint);
                int structureSize = IntPtr.Size == 8 ? 24 : 16;
                int size = structureSize + backupLeaf.Length * sizeof(char);
                information = Marshal.AllocHGlobal(size);
                Marshal.Copy(new byte[size], 0, information, size);
                Marshal.WriteByte(information, 0, 1); // ReplaceIfExists = TRUE
                Marshal.WriteIntPtr(information, rootOffset, parent.DangerousGetHandle());
                Marshal.WriteInt32(information, lengthOffset, backupLeaf.Length * sizeof(char));
                Marshal.Copy(backupLeaf.ToCharArray(), 0,
                    IntPtr.Add(information, nameOffset), backupLeaf.Length);

                if (beforeRename != null) beforeRename();

                IoStatusBlock statusBlock;
                int status = NtSetInformationFile(source.SafeFileHandle, out statusBlock,
                    information, (uint)size, FileRenameInformation);
                return status >= 0;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (information != IntPtr.Zero) Marshal.FreeHGlobal(information);
                if (source != null) source.Dispose();
                if (sourceHandle != null) sourceHandle.Dispose();
                if (parent != null) parent.Dispose();
            }
        }

        // The rename destination is resolved against this handle, so it must be the
        // intended plain directory: not a link, and the same directory object the
        // verified source path names as its parent.
        internal static bool HandleMatchesExpectedDirectory(SafeFileHandle handle, string expected)
        {
            try
            {
                if (handle == null || handle.IsInvalid) return false;
                if (!PathSafety.IsPlainDirectoryHandle(handle)) return false;
                string final = FinalPath(handle);
                if (string.IsNullOrEmpty(final)) return false;
                expected = Path.GetFullPath(expected);
                if (!string.Equals(final, expected, StringComparison.OrdinalIgnoreCase))
                {
                    // A subst drive or an 8.3 alias can spell the same directory
                    // differently. Re-check for a planted link before accepting the
                    // identity match, exactly like the source-path check above.
                    if (PathSafety.ContainsReparsePoint(expected)) return false;
                    if (!PathSafety.SameDirectory(handle, expected)) return false;
                }
                return !PathSafety.ContainsReparsePoint(final);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
