// Pi Web Tray — path safety helpers
//
// Elevated code must not follow a junction or symlink out of a directory that the
// caller was allowed to use. These helpers walk the existing components of a path
// and fail closed when the attributes cannot be read.

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PiWebTray
{
    internal static class PathSafety
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct ByHandleFileInformation
        {
            public uint FileAttributes;
            public uint CreationTimeLow;
            public uint CreationTimeHigh;
            public uint LastAccessTimeLow;
            public uint LastAccessTimeHigh;
            public uint LastWriteTimeLow;
            public uint LastWriteTimeHigh;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file,
            out ByHandleFileInformation information);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string fileName,
            uint desiredAccess, uint shareMode, IntPtr securityAttributes,
            uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file,
            StringBuilder path, uint pathLength, uint flags);

        private const uint FileShareReadWriteDelete = 0x00000007;
        private const uint OpenExisting = 3;
        private const uint FileFlagBackupSemantics = 0x02000000;

        internal static bool ContainsReparsePoint(string path)
        {
            try
            {
                // A remote/device path must be refused before any attribute query:
                // File.GetAttributes on a UNC share or device namespace could contact
                // a server or open a device. Treat it as unsafe (fail closed).
                if (IsRemoteOrDevice(path)) return true;
                string current = Path.GetFullPath(path);
                while (!string.IsNullOrEmpty(current))
                {
                    // Query attributes directly. File.Exists/Directory.Exists return
                    // false for some dangling reparse points, which would skip the
                    // link and let a later write follow it.
                    try
                    {
                        FileAttributes attributes = File.GetAttributes(current);
                        if ((attributes & FileAttributes.ReparsePoint) != 0) return true;
                    }
                    catch (FileNotFoundException)
                    {
                        // This component does not exist yet; check its parent.
                    }
                    catch (DirectoryNotFoundException)
                    {
                        // This component does not exist yet; check its parent.
                    }

                    string parent = Path.GetDirectoryName(current);
                    if (string.IsNullOrEmpty(parent)
                        || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                    current = parent;
                }
                return false;
            }
            catch (Exception)
            {
                // A path that cannot be inspected must not be used for an elevated write.
                return true;
            }
        }


        // Resolve a local path to the spelling Windows uses for the same file
        // object. This expands 8.3 names and follows junctions, so two aliases of
        // one installation share an update lock and a system-directory decision.
        // Missing or remote paths fall back to Path.GetFullPath: opening a network
        // path here could hang Explorer or contact a server unexpectedly.
        internal static string CanonicalPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            string full;
            try { full = Path.GetFullPath(path); }
            catch (Exception) { return path; }
            try
            {
                if (IsRemoteOrDevice(full)) return full;
                using (SafeFileHandle handle = CreateFileW(full, 0,
                    FileShareReadWriteDelete, IntPtr.Zero, OpenExisting,
                    FileFlagBackupSemantics, IntPtr.Zero))
                {
                    if (handle.IsInvalid) return full;
                    StringBuilder buffer = new StringBuilder(1024);
                    uint length = GetFinalPathNameByHandleW(handle, buffer,
                        (uint)buffer.Capacity, 0);
                    if (length == 0) return full;
                    if (length >= buffer.Capacity)
                    {
                        buffer = new StringBuilder((int)length + 1);
                        length = GetFinalPathNameByHandleW(handle, buffer,
                            (uint)buffer.Capacity, 0);
                        if (length == 0) return full;
                    }
                    string final = buffer.ToString();
                    if (final.StartsWith(@"\\?\UNC\",
                            StringComparison.OrdinalIgnoreCase))
                        final = @"\\" + final.Substring(8);
                    else if (final.StartsWith(@"\\?\",
                                 StringComparison.OrdinalIgnoreCase))
                        final = final.Substring(4);
                    return Path.GetFullPath(final);
                }
            }
            catch (Exception)
            {
                return full;
            }
        }

        // A hard link is not a reparse point but is still another directory entry
        // for the same file. Refuse operations that could act on the other name.
        internal static bool HasMultipleLinks(SafeFileHandle handle)
        {
            try
            {
                ByHandleFileInformation information;
                if (!GetFileInformationByHandle(handle, out information)) return true;
                return information.NumberOfLinks > 1;
            }
            catch (Exception)
            {
                return true;
            }
        }

        // Read the attributes of an already-opened object. The handle is bound to the
        // object it opened, so a name substituted afterwards cannot change the answer.
        private static bool HandleAttributes(SafeFileHandle handle, out uint attributes)
        {
            attributes = 0;
            try
            {
                ByHandleFileInformation information;
                if (!GetFileInformationByHandle(handle, out information)) return false;
                attributes = information.FileAttributes;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // A rotation/rename root must be a plain directory: the handle itself proves
        // the type, so a junction planted at the path after the open cannot pass.
        internal static bool IsPlainDirectoryHandle(SafeFileHandle handle)
        {
            if (handle == null || handle.IsInvalid) return false;
            uint attributes;
            if (!HandleAttributes(handle, out attributes)) return false;
            return (attributes & FileAttributeDirectory) != 0
                && (attributes & FileAttributeReparsePoint) == 0;
        }

        // Directory identity for an already-opened, verified directory handle. The
        // handle side cannot be redirected by a later spelling swap; the path side is
        // re-checked for reparse points and opened with backup semantics. Used by the
        // log rotation to accept an 8.3/subst alias of the verified parent directory.
        internal static bool SameDirectory(SafeFileHandle handle, string path)
        {
            if (handle == null || handle.IsInvalid || string.IsNullOrEmpty(path)) return false;
            if (IsRemoteOrDevice(path)) return false;
            if (ContainsReparsePoint(path)) return false;
            SafeFileHandle other = null;
            try
            {
                other = CreateFileW(path, 0, FileShareReadWriteDelete, IntPtr.Zero,
                    OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
                if (other.IsInvalid) return false;
                return SameFile(handle, other);
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (other != null) other.Dispose();
            }
        }

        // Directory identity is used where an 8.3 alias or the same local spelling
        // should be accepted. Junction aliases are rejected conservatively by the
        // reparse check below; a hard link to the executable in a different directory
        // must not be accepted either.
        internal static bool SameDirectory(string left, string right)
        {
            if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) return false;
            try
            {
                if (string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
            if (IsRemoteOrDevice(left) || IsRemoteOrDevice(right)) return false;
            // Do not follow a junction to a network/device location just to
            // compare directory identities. Normal local directories are unaffected.
            if (ContainsReparsePoint(left) || ContainsReparsePoint(right)) return false;

            SafeFileHandle first = null;
            SafeFileHandle second = null;
            try
            {
                first = CreateFileW(left, 0, FileShareReadWriteDelete, IntPtr.Zero,
                    OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
                second = CreateFileW(right, 0, FileShareReadWriteDelete, IntPtr.Zero,
                    OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
                if (first.IsInvalid || second.IsInvalid) return false;

                ByHandleFileInformation a;
                ByHandleFileInformation b;
                if (!GetFileInformationByHandle(first, out a)
                    || !GetFileInformationByHandle(second, out b))
                {
                    return false;
                }
                return a.VolumeSerialNumber == b.VolumeSerialNumber
                    && a.FileIndexHigh == b.FileIndexHigh
                    && a.FileIndexLow == b.FileIndexLow;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (first != null) first.Dispose();
                if (second != null) second.Dispose();
            }
        }

        internal static bool IsRemoteOrDevice(string path)
        {
            try
            {
                string full = Path.GetFullPath(path);
                if (full.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
                {
                    if (full.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
                        || full.StartsWith(@"\\?\GLOBALROOT",
                            StringComparison.OrdinalIgnoreCase))
                        return true;
                    return false;
                }
                if (full.StartsWith(@"\\", StringComparison.Ordinal)) return true;
                if (full.StartsWith(@"\??\", StringComparison.Ordinal)) return true;
                try
                {
                    string root = Path.GetPathRoot(full);
                    if (!string.IsNullOrEmpty(root) && root.Length >= 2 && root[1] == ':')
                    {
                        DriveInfo drive = new DriveInfo(root);
                        if (drive.DriveType == DriveType.Network) return true;
                    }
                }
                catch (Exception)
                {
                    // An unreadable drive is not a safe local path.
                    return true;
                }
                return false;
            }
            catch (Exception)
            {
                return true;
            }
        }

        // Compares two names for the same file object. A process image path can be
        // reported through a short 8.3 name, a junction, or a UNC alias, so a plain
        // string comparison can mistake our own process for a foreign executable.
        internal static bool SameFile(string left, string right)
        {
            if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) return false;
            try
            {
                if (string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
            // A task or state file can supply a UNC/device path. Never turn a
            // comparison into an implicit network/device open.
            if (IsRemoteOrDevice(left) || IsRemoteOrDevice(right)) return false;

            try
            {
                using (FileStream first = new FileStream(left, FileMode.Open, FileAccess.Read,
                           FileShare.ReadWrite | FileShare.Delete))
                using (FileStream second = new FileStream(right, FileMode.Open, FileAccess.Read,
                           FileShare.ReadWrite | FileShare.Delete))
                {
                    ByHandleFileInformation a;
                    ByHandleFileInformation b;
                    if (!GetFileInformationByHandle(first.SafeFileHandle, out a) ||
                        !GetFileInformationByHandle(second.SafeFileHandle, out b))
                    {
                        return false;
                    }
                    return a.VolumeSerialNumber == b.VolumeSerialNumber &&
                        a.FileIndexHigh == b.FileIndexHigh &&
                        a.FileIndexLow == b.FileIndexLow;
                }
            }
            catch (Exception)
            {
                // The caller must fall back to a conservative path comparison.
                return false;
            }
        }

        // Resolve the parent directory and keep the final file name. This is the
        // fallback for a newly created file opened with FileShare.None, where a
        // second handle cannot be opened for the identity check but the parent
        // directory can still be resolved through a subst drive or an 8.3 alias.
        internal static string CanonicalParentPath(string path)
        {
            try
            {
                string full = Path.GetFullPath(path);
                string parent = Path.GetDirectoryName(full);
                if (string.IsNullOrEmpty(parent)) return full;
                string canonical = CanonicalPath(parent);
                if (string.IsNullOrEmpty(canonical)) return full;
                return Path.Combine(canonical, Path.GetFileName(full));
            }
            catch (Exception)
            {
                return "";
            }
        }

        // Compares an already-opened handle with a path. This is used where the
        // caller has proved that the path is the intended name (for example a subst
        // drive or an 8.3 alias) and only the spelling differs from the final path.
        // The caller must still reject reparse points and hard links where those
        // matter; this helper only establishes file identity.
        internal static bool SameFile(SafeFileHandle handle, string path)
        {
            if (handle == null || handle.IsInvalid || string.IsNullOrEmpty(path)) return false;
            try
            {
                using (FileStream other = new FileStream(path, FileMode.Open,
                    FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    return SameFile(handle, other.SafeFileHandle);
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static bool SameFile(SafeFileHandle first, SafeFileHandle second)
        {
            if (first == null || first.IsInvalid || second == null || second.IsInvalid)
                return false;
            try
            {
                ByHandleFileInformation a;
                ByHandleFileInformation b;
                if (!GetFileInformationByHandle(first, out a)
                    || !GetFileInformationByHandle(second, out b))
                {
                    return false;
                }
                return a.VolumeSerialNumber == b.VolumeSerialNumber
                    && a.FileIndexHigh == b.FileIndexHigh
                    && a.FileIndexLow == b.FileIndexLow;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Like SameFile, but refuses reparse-point paths. Used for paths supplied by
        // task/state/command-line data where opening a junction could escape to a
        // network or device location.
        internal static bool SameLocalFile(string left, string right)
        {
            if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) return false;
            // The same spelling is the same file object, even for a redirected profile
            // or a junctioned installation path: refusing it would make the tray unable
            // to recognise its own service or its own executable. Only the identity
            // comparison below refuses to follow a link to another location.
            try
            {
                if (string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
            if (IsRemoteOrDevice(left) || IsRemoteOrDevice(right)) return false;
            if (ContainsReparsePoint(left) || ContainsReparsePoint(right)) return false;
            return SameFile(left, right);
        }

        // A task command is a trust identity, not merely a check that two names
        // resolve to one file object. A hard link is another directory entry a user
        // can replace while the original file remains trusted, so reject it here.
        internal static bool SameSingleLinkLocalFile(string left, string right)
        {
            if (!SameLocalFile(left, right)) return false;
            return HasSingleLink(left) && HasSingleLink(right);
        }

        private static bool HasSingleLink(string path)
        {
            try
            {
                using (FileStream stream = new FileStream(path, FileMode.Open,
                    FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    return !HasMultipleLinks(stream.SafeFileHandle);
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        // A recursive icacls operation follows hard links because they are just
        // additional directory entries for the same file object. Such a link can
        // redirect an elevated ACL reset/owner change to a protected file, and it is
        // not visible as a reparse point. Refuse the repair when any file has more
        // than one link, or when the tree cannot be inspected.
        internal static bool ContainsHardLinkInTree(string directory)
        {
            try
            {
                string root = Path.GetFullPath(directory);
                if (!Directory.Exists(root)) return true;

                foreach (string file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
                {
                    FileAttributes attributes = File.GetAttributes(file);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) return true;
                    using (FileStream stream = new FileStream(file, FileMode.Open,
                        FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        if (HasMultipleLinks(stream.SafeFileHandle)) return true;
                    }
                }
                return false;
            }
            catch (Exception)
            {
                return true;
            }
        }
        // ---- Win7 NT native filesystem access (no *Ex / POSIX variants) ----
        // These open, enumerate and delete through opened handles so a name swapped
        // after a check can never redirect the operation to another object.

        [DllImport("ntdll.dll")]
        private static extern int NtCreateFile(out IntPtr fileHandle, uint desiredAccess,
            ref ObjectAttributes objectAttributes, out IoStatusBlock ioStatusBlock,
            IntPtr allocationSize, uint fileAttributes, uint shareAccess,
            uint createDisposition, uint createOptions, IntPtr eaBuffer, uint eaLength);

        [DllImport("ntdll.dll")]
        private static extern int NtQueryDirectoryFile(SafeFileHandle fileHandle,
            IntPtr eventHandle, IntPtr apcRoutine, IntPtr apcContext,
            out IoStatusBlock ioStatusBlock, IntPtr fileInformation, uint length,
            uint fileInformationClass,
            [MarshalAs(UnmanagedType.U1)] bool returnSingleEntry,
            IntPtr fileName,
            [MarshalAs(UnmanagedType.U1)] bool restartScan);

        [DllImport("ntdll.dll")]
        private static extern int NtSetInformationFile(SafeFileHandle fileHandle,
            out IoStatusBlock ioStatusBlock, IntPtr fileInformation,
            uint bufferSize, int informationClass);

        [StructLayout(LayoutKind.Sequential)]
        private struct IoStatusBlock
        {
            public int Status;
            public IntPtr Information;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct UnicodeString
        {
            public ushort Length;
            public ushort MaximumLength;
            public IntPtr Buffer;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ObjectAttributes
        {
            public uint Length;
            public IntPtr RootDirectory;
            public IntPtr ObjectName;
            public uint Attributes;
            public IntPtr SecurityDescriptor;
            public IntPtr SecurityQualityOfService;
        }

        private const uint FileAttributeDirectory = 0x10;
        private const uint FileAttributeReparsePoint = 0x400;
        private const uint DeleteAccess = 0x00010000;
        private const uint SynchronizeAccess = 0x00100000;
        private const uint FileListDirectory = 0x0001; // FILE_READ_DATA for a file
        private const uint FileTraverse = 0x0020;      // FILE_EXECUTE for a file
        private const uint FileReadAttributes = 0x0080;
        private const uint FileOpen = 1;               // CreateDisposition
        private const uint FileSynchronousIoNonAlert = 0x00000020;
        private const uint FileOpenReparsePoint = 0x00200000;
        private const uint ObjCaseInsensitive = 0x00000040;
        private const int FileDispositionInformation = 13;
        private const uint FileFullDirectoryInformation = 2;
        private const int StatusNoMoreFiles = unchecked((int)0x80000006);
        private const int StatusNoSuchFile = unchecked((int)0xC000000F);

        // NtCreateFile takes an object-manager path. Remote/device roots are rejected
        // before this point, so only local drive spellings (optionally \\?\-prefixed)
        // reach here.
        private static string NativePath(string path)
        {
            string full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
                full = full.Substring(4);
            return @"\??\" + full;
        }

        // Open a filesystem object without following a final-component reparse point.
        // A child is opened relative to its verified parent handle, so a spelling
        // substituted after enumeration cannot redirect the open. Returns null on any
        // failure (sharing violation, missing name, planted link target, ...).
        private static SafeFileHandle OpenEntry(SafeFileHandle parent, string name)
        {
            IntPtr nameBuffer = IntPtr.Zero;
            IntPtr nameStruct = IntPtr.Zero;
            try
            {
                nameBuffer = Marshal.StringToHGlobalUni(name);
                UnicodeString unicode = new UnicodeString();
                unicode.Length = (ushort)(name.Length * sizeof(char));
                unicode.MaximumLength = (ushort)(unicode.Length + sizeof(char));
                unicode.Buffer = nameBuffer;
                nameStruct = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(UnicodeString)));
                Marshal.StructureToPtr(unicode, nameStruct, false);

                ObjectAttributes attributes = new ObjectAttributes();
                attributes.Length = (uint)Marshal.SizeOf(typeof(ObjectAttributes));
                attributes.RootDirectory = parent != null && !parent.IsInvalid
                    ? parent.DangerousGetHandle() : IntPtr.Zero;
                attributes.ObjectName = nameStruct;
                attributes.Attributes = ObjCaseInsensitive;

                IntPtr raw;
                IoStatusBlock status;
                int result = NtCreateFile(out raw,
                    DeleteAccess | FileListDirectory | FileTraverse | FileReadAttributes
                        | SynchronizeAccess,
                    ref attributes, out status, IntPtr.Zero, 0,
                    FileShareReadWriteDelete, FileOpen,
                    FileSynchronousIoNonAlert | FileOpenReparsePoint,
                    IntPtr.Zero, 0);
                if (result < 0)
                {
                    if (raw != IntPtr.Zero && raw != new IntPtr(-1))
                    {
                        using (SafeFileHandle leak = new SafeFileHandle(raw, true)) { }
                    }
                    return null;
                }
                if (raw == IntPtr.Zero || raw == new IntPtr(-1)) return null;
                return new SafeFileHandle(raw, true);
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                if (nameStruct != IntPtr.Zero) Marshal.FreeHGlobal(nameStruct);
                if (nameBuffer != IntPtr.Zero) Marshal.FreeHGlobal(nameBuffer);
            }
        }

        // Mark the opened object for deletion; the entry is removed when the handle
        // closes. A reparse point is removed as a link; its target is never touched.
        private static bool DeleteHandle(SafeFileHandle handle)
        {
            IntPtr information = IntPtr.Zero;
            try
            {
                information = Marshal.AllocHGlobal(4);
                Marshal.WriteByte(information, 0, 1); // FILE_DISPOSITION_INFORMATION.DeleteFile
                IoStatusBlock status;
                return NtSetInformationFile(handle, out status, information, 4,
                    FileDispositionInformation) >= 0;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (information != IntPtr.Zero) Marshal.FreeHGlobal(information);
            }
        }

        // Enumerate a directory through its open handle. Names are collected before any
        // child is opened or deleted, so the enumeration context is never mutated
        // mid-scan. Returns null on any failure (fail closed). FILE_FULL_DIR_INFORMATION
        // has no pointer fields, so its layout is identical on x64 and x86.
        private static List<string> EnumerateNames(SafeFileHandle directory)
        {
            const int BufferSize = 65536;
            IntPtr buffer = IntPtr.Zero;
            try
            {
                buffer = Marshal.AllocHGlobal(BufferSize);
                List<string> names = new List<string>();
                bool restart = true;
                while (true)
                {
                    IoStatusBlock status;
                    int result = NtQueryDirectoryFile(directory, IntPtr.Zero, IntPtr.Zero,
                        IntPtr.Zero, out status, buffer, BufferSize,
                        FileFullDirectoryInformation, false, IntPtr.Zero, restart);
                    restart = false;
                    if (result == StatusNoMoreFiles || result == StatusNoSuchFile) break;
                    if (result < 0) return null;
                    long offset = 0;
                    while (true)
                    {
                        if (offset < 0 || offset + 68 > BufferSize) return null;
                        IntPtr entry = new IntPtr(buffer.ToInt64() + offset);
                        uint next = (uint)Marshal.ReadInt32(entry, 0);
                        int nameLength = Marshal.ReadInt32(entry, 60);
                        if (nameLength < 0 || nameLength % 2 != 0
                            || offset + 68 + nameLength > BufferSize) return null;
                        string name = Marshal.PtrToStringUni(
                            new IntPtr(entry.ToInt64() + 68), nameLength / sizeof(char));
                        if (name != "." && name != "..") names.Add(name);
                        if (next == 0) break;
                        offset += next;
                    }
                }
                return names;
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            }
        }

        // Only a bare leaf is a valid relative object name. A rooted or
        // separator-containing name from a malicious directory response must never
        // escape the parent handle.
        private static bool IsSafeEntryName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (name == "." || name == "..") return false;
            foreach (char c in name)
            {
                if (c == '\\' || c == '/' || c == ':' || c < ' ') return false;
            }
            return true;
        }

        private sealed class DeleteFrame
        {
            internal SafeFileHandle Handle;
            internal string Path;
            internal bool Enumerated;
            internal readonly List<DeleteFrame> Children = new List<DeleteFrame>();
        }

        // Recursively delete a directory without ever following a reparse point and
        // without ever re-resolving a path after the root is opened. Every child is
        // opened relative to its verified parent handle and deleted through its own
        // handle (iterative post-order), so a junction or directory substituted at any
        // point after the open cannot redirect the deletion into another tree. A
        // junction/symlink entry is removed as a link; its target is untouched.
        // Returns false when anything could not be removed; the caller keeps any
        // recovery markers and retries on a later cleanup pass.
        internal static bool DeleteTreeSafe(string directory)
        {
            return DeleteTreeSafe(directory, null);
        }

        // afterDirectoryOpen runs after a directory handle is opened and verified,
        // before its children are enumerated. Tests use it to substitute the directory
        // spelling at exactly that race window; production callers pass nothing.
        internal static bool DeleteTreeSafe(string directory, Action<string> afterDirectoryOpen)
        {
            if (string.IsNullOrEmpty(directory)) return false;
            string root;
            try
            {
                root = Path.GetFullPath(directory);
            }
            catch (Exception)
            {
                return false;
            }
            // A remote/device root must never be queried: opening it could contact a
            // server or a device namespace. Reject before any filesystem access.
            if (IsRemoteOrDevice(root)) return false;

            // Every handle opened during the walk is tracked so an abort (exception or
            // a throwing callback) still disposes all of them. Handles are also closed
            // eagerly at the correct post-order point; a second Dispose is a no-op.
            List<SafeFileHandle> openHandles = new List<SafeFileHandle>();
            try
            {
                SafeFileHandle rootHandle = OpenEntry(null, NativePath(root));
                if (rootHandle == null || rootHandle.IsInvalid) return false;
                openHandles.Add(rootHandle);

                uint rootAttributes;
                if (!HandleAttributes(rootHandle, out rootAttributes)) return false;
                if ((rootAttributes & FileAttributeReparsePoint) != 0)
                {
                    // The root itself is a link: remove only the link entry.
                    return DeleteHandle(rootHandle);
                }
                if ((rootAttributes & FileAttributeDirectory) == 0) return false;

                if (afterDirectoryOpen != null) afterDirectoryOpen(root);

                bool success = true;
                Stack<DeleteFrame> pending = new Stack<DeleteFrame>();
                DeleteFrame rootFrame = new DeleteFrame();
                rootFrame.Handle = rootHandle;
                rootFrame.Path = root;
                pending.Push(rootFrame);

                while (pending.Count > 0)
                {
                    DeleteFrame frame = pending.Peek();
                    if (!frame.Enumerated)
                    {
                        frame.Enumerated = true;
                        List<string> names = EnumerateNames(frame.Handle);
                        if (names == null)
                        {
                            success = false;
                        }
                        else
                        {
                            foreach (string name in names)
                            {
                                if (!IsSafeEntryName(name)) { success = false; continue; }
                                SafeFileHandle child = OpenEntry(frame.Handle, name);
                                if (child == null || child.IsInvalid)
                                {
                                    success = false;
                                    continue;
                                }
                                openHandles.Add(child);
                                uint attributes;
                                if (!HandleAttributes(child, out attributes))
                                {
                                    success = false;
                                    child.Dispose();
                                    continue;
                                }
                                if ((attributes & FileAttributeReparsePoint) != 0)
                                {
                                    // A link is removed as a link; never recurse into it.
                                    if (!DeleteHandle(child)) success = false;
                                    child.Dispose();
                                    continue;
                                }
                                if ((attributes & FileAttributeDirectory) != 0)
                                {
                                    string childPath = Path.Combine(frame.Path, name);
                                    if (afterDirectoryOpen != null) afterDirectoryOpen(childPath);
                                    DeleteFrame childFrame = new DeleteFrame();
                                    childFrame.Handle = child;
                                    childFrame.Path = childPath;
                                    frame.Children.Add(childFrame);
                                    continue;
                                }
                                if (!DeleteHandle(child)) success = false;
                                child.Dispose();
                            }
                        }
                        // Descend into child directories after this directory's files
                        // and links are gone. Push in reverse so they pop in order.
                        for (int i = frame.Children.Count - 1; i >= 0; i--)
                            pending.Push(frame.Children[i]);
                    }
                    else
                    {
                        // Post-order: every child subtree is finished and its handles
                        // are closed, so this directory is empty. Remove it through its
                        // own handle, then close it so its parent can be removed.
                        if (!DeleteHandle(frame.Handle)) success = false;
                        frame.Handle.Dispose();
                        pending.Pop();
                    }
                }
                return success;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                foreach (SafeFileHandle handle in openHandles)
                {
                    try { if (handle != null) handle.Dispose(); } catch (Exception) { }
                }
            }
        }

        // Recursive ACL repair must never walk through a junction. A standard user can
        // create a child junction in a user-writable installation directory and redirect
        // an elevated icacls /t operation into a protected directory. Fail closed if any
        // entry below the root is a reparse point, or if the tree cannot be inspected.
        internal static bool ContainsReparsePointInTree(string directory)
        {
            try
            {
                string root = Path.GetFullPath(directory);
                if (!Directory.Exists(root)) return true;

                Stack<string> pending = new Stack<string>();
                pending.Push(root);
                while (pending.Count > 0)
                {
                    string current = pending.Pop();
                    FileAttributes currentAttributes = File.GetAttributes(current);
                    if ((currentAttributes & FileAttributes.ReparsePoint) != 0) return true;

                    foreach (string entry in Directory.GetFileSystemEntries(current))
                    {
                        FileAttributes attributes = File.GetAttributes(entry);
                        if ((attributes & FileAttributes.ReparsePoint) != 0) return true;
                        if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                    }
                }
                return false;
            }
            catch (Exception)
            {
                return true;
            }
        }
    }
}
