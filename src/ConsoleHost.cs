// Pi Web Tray — console attachment for a WinExe.

using System;
using System.Runtime.InteropServices;
using System.Text;

namespace PiWebTray
{
    internal static class ConsoleHost
    {
        private const int AttachParentProcess = -1;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetStdHandle(int standardHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetStdHandle(int standardHandle, IntPtr handle);

        private const int StdOutputHandle = -11;
        private const int StdErrorHandle = -12;

        private static bool _attached;

        // Attach to the parent console when started from cmd/PowerShell; otherwise return false
        internal static bool TryAttach()
        {
            if (_attached) return true;
            try
            {
                // Windows 7 AttachConsole can replace already-redirected standard
                // handles with the attached console's handles, silently sending
                // `pi-web-tray --check > log.txt` output to the console window
                // instead of the file. Remember the launcher's handles and restore
                // them; on newer Windows this is a no-op because they survive.
                IntPtr savedOut = GetStdHandle(StdOutputHandle);
                IntPtr savedError = GetStdHandle(StdErrorHandle);
                if (AttachConsole(AttachParentProcess))
                {
                    _attached = true;
                    RestoreStdHandle(StdOutputHandle, savedOut);
                    RestoreStdHandle(StdErrorHandle, savedError);
                    // The console defaults to a local code page such as 936, so raw UTF-8 output is mojibake.
                    // Switching to 65001 makes CJK render correctly (the same thing pi itself does on Windows).
                    try { Console.OutputEncoding = new UTF8Encoding(false); }
                    catch (Exception) { }
                    return true;
                }
            }
            catch (Exception)
            {
            }
            return false;
        }

        private static void RestoreStdHandle(int which, IntPtr saved)
        {
            if (saved == IntPtr.Zero || saved == new IntPtr(-1)) return;
            try
            {
                if (GetStdHandle(which) != saved) SetStdHandle(which, saved);
            }
            catch (Exception)
            {
            }
        }

        internal static void WriteLine(string text)
        {
            try { Console.Out.WriteLine(text); } catch (Exception) { }
        }

        internal static void WriteError(string text)
        {
            try { Console.Error.WriteLine(text); } catch (Exception) { }
        }
    }
}
