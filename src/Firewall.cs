// Pi Web Tray — Windows Firewall support
//
// Network access is opt-in. The tray binds Pi Web to all interfaces only while
// this mode is enabled, and keeps one inbound TCP rule for the service port.
// Standard-user trays ask for UAC to run the system netsh tool; an already
// elevated tray updates the rule directly.

using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace PiWebTray
{
    internal enum FirewallRuleState
    {
        Missing,
        Present,
        Unknown
    }

    internal static class Firewall
    {
        // Firewall rules are machine-wide. Keep one rule per Windows user and
        // named instance so one user cannot overwrite or delete another user's
        // network-access rule.
        internal static string RuleName()
        {
            return Autostart.ScopedName(
                "Pi Web Tray-" + Autostart.CurrentUserKey(), Instance.Suffix);
        }

        internal static string BuildAddRuleArguments(int port)
        {
            return "advfirewall firewall add rule name=" + Shell.Quote(RuleName())
                + " dir=in action=allow protocol=TCP localport=" + port
                + " profile=domain,private,public";
        }

        internal static string BuildSetRuleArguments(int port)
        {
            return "advfirewall firewall set rule name=" + Shell.Quote(RuleName())
                + " new dir=in action=allow protocol=TCP localport=" + port
                + " profile=domain,private,public enable=yes";
        }

        internal static string BuildDeleteRuleArguments()
        {
            return "advfirewall firewall delete rule name=" + Shell.Quote(RuleName());
        }

        // Apply the rule without launching another process. Used by a tray that
        // already has the administrator token.
        internal static bool ApplyDirect(bool enabled, int port, out string error)
        {
            error = "";
            if (enabled && (port <= 0 || port > 65535))
            {
                error = L.T("network.invalidPort");
                return false;
            }

            if (!enabled)
            {
                // Try the delete even when the query says there is no rule. A
                // failed query must not turn a stale allow rule into a false
                // success; the follow-up query distinguishes "no rule" from a
                // delete that did not happen.
                if (RunNetsh(BuildDeleteRuleArguments(), out error)) return true;
                if (QueryRuleState() == FirewallRuleState.Missing)
                {
                    error = "";
                    return true;
                }
                if (string.IsNullOrEmpty(error)) error = L.T("network.firewallFailed");
                return false;
            }

            FirewallRuleState state = QueryRuleState();
            if (state == FirewallRuleState.Unknown)
            {
                error = L.T("network.firewallFailed");
                return false;
            }

            // Update an existing rule in place instead of deleting it first. If
            // netsh fails, the previous rule remains in force and a port change
            // can be rolled back without losing network access.
            bool exists = state == FirewallRuleState.Present;
            if (exists)
            {
                if (!RunNetsh(BuildSetRuleArguments(port), out error)) return false;
            }
            else if (!RunNetsh(BuildAddRuleArguments(port), out error))
            {
                // Do not leave a half-applied rule behind. There is no previous
                // rule in this branch, so deleting the new one is safe.
                RunNetsh(BuildDeleteRuleArguments(), out error);
                return false;
            }
            if (QueryRuleState() != FirewallRuleState.Present)
            {
                // Only a newly added rule can be rolled back safely. If updating
                // an existing rule succeeded but verification is inconclusive,
                // deleting it would turn a query failure into a configuration change.
                if (!exists) RunNetsh(BuildDeleteRuleArguments(), out error);
                error = L.T("network.firewallFailed");
                return false;
            }
            return true;
        }

        // A standard-user tray cannot change Windows Firewall directly. Run the
        // system netsh executable through UAC instead of elevating the tray
        // executable itself, so portable installs work and no application code
        // from a user-writable folder is loaded with an administrator token.
        internal static bool Configure(bool enabled, int port, bool elevated, out string error)
        {
            error = "";
            if (enabled && (port <= 0 || port > 65535))
            {
                error = L.T("network.invalidPort");
                return false;
            }
            if (elevated) return ApplyDirect(enabled, port, out error);

            FirewallRuleState state = QueryRuleState();
            if (!enabled)
            {
                if (state == FirewallRuleState.Missing) return true;
                // An unknown state is not proof of absence. Try the elevated
                // delete so a stale allow rule is not left behind just because
                // the local firewall query failed.
                if (!RunNetshElevated(BuildDeleteRuleArguments(), out error))
                {
                    // The rule may have disappeared between the query and the
                    // elevated command. Only an explicit missing result is success.
                    if (QueryRuleState() == FirewallRuleState.Missing)
                    {
                        error = "";
                        return true;
                    }
                    return false;
                }
                if (QueryRuleState() != FirewallRuleState.Missing)
                {
                    error = L.T("network.firewallFailed");
                    return false;
                }
                return true;
            }

            if (state == FirewallRuleState.Unknown)
            {
                error = L.T("network.firewallFailed");
                return false;
            }
            string arguments = state == FirewallRuleState.Present
                ? BuildSetRuleArguments(port)
                : BuildAddRuleArguments(port);
            if (!RunNetshElevated(arguments, out error)) return false;
            if (QueryRuleState() != FirewallRuleState.Present)
            {
                error = L.T("network.firewallFailed");
                return false;
            }
            return true;
        }

        private static bool RunNetshElevated(string arguments, out string error)
        {
            error = "";
            string netsh;
            try { netsh = Sys.SystemExecutable("netsh.exe"); }
            catch (Exception)
            {
                error = L.T("network.firewallFailed");
                return false;
            }

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = netsh;
                psi.Arguments = arguments;
                psi.WorkingDirectory = Sys.SystemDirectory;
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                using (Process child = Process.Start(psi))
                {
                    if (child == null)
                    {
                        error = L.T("network.firewallFailed");
                        return false;
                    }
                    // A hung netsh (stalled firewall/RPC service, security software) must
                    // not block the caller forever. Bound the wait and kill the tree on
                    // timeout, mirroring Autostart.RunRepairCommand. The UAC consent itself
                    // is waited inside Process.Start and stays user-paced.
                    if (!child.WaitForExit(60000))
                    {
                        try { Sys.KillTree(child.Id, Sys.ProcessStartTime(child), child); }
                        catch (Exception) { try { child.Kill(); } catch (Exception) { } }
                        try { child.WaitForExit(5000); } catch (Exception) { }
                        error = L.T("network.firewallFailed");
                        return false;
                    }
                    if (child.ExitCode == 0) return true;
                    error = L.T("network.firewallFailed");
                    return false;
                }
            }
            catch (Exception)
            {
                error = L.T("network.elevationCanceled");
                return false;
            }
        }

        private const int ErrorFileNotFound = unchecked((int)0x80070002);

        // INetFwRules.Item reports ERROR_FILE_NOT_FOUND only when the named rule is
        // absent. The interop layer surfaces that HRESULT as FileNotFoundException
        // rather than COMException, so classify by HRESULT and unwrap reflection
        // wrappers instead of testing the exception type. Any other failure means the
        // state is unknown: it is not proof that no rule exists, so it must not
        // authorize adding a rule or reporting that one was removed.
        internal static FirewallRuleState ClassifyRuleQueryError(Exception error)
        {
            for (Exception current = error; current != null; current = current.InnerException)
            {
                if (current.HResult == ErrorFileNotFound) return FirewallRuleState.Missing;
            }
            return FirewallRuleState.Unknown;
        }

        // INetFwPolicy2 exists from Windows Vista on and a standard user may read the
        // rule list, so this works before and after elevation. Its Item property takes
        // a name; Type.InvokeMember cannot reach a parameterized COM property (the late
        // binder raises a parameter-count or member-not-found error), so the call goes
        // through an IDispatch invoke performed by the C# runtime binder.
        private static FirewallRuleState QueryRuleState()
        {
            object policy = null;
            try
            {
                Type type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
                if (type == null) return FirewallRuleState.Unknown;
                policy = Activator.CreateInstance(type);
                if (policy == null) return FirewallRuleState.Unknown;
                dynamic rules = policy.GetType().InvokeMember("Rules",
                    BindingFlags.GetProperty, null, policy, null);
                if (rules == null) return FirewallRuleState.Unknown;
                dynamic rule = rules.Item(RuleName());
                return rule == null ? FirewallRuleState.Unknown : FirewallRuleState.Present;
            }
            catch (Exception ex)
            {
                return ClassifyRuleQueryError(ex);
            }
            finally
            {
                ReleaseComObject(policy);
            }
        }

        private static void ReleaseComObject(object value)
        {
            if (value == null) return;
            try
            {
                if (Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value);
            }
            catch (Exception) { }
        }

        private static bool RunNetsh(string arguments, out string error)
        {
            error = "";
            string netsh;
            try { netsh = Sys.SystemExecutable("netsh.exe"); }
            catch (Exception) { netsh = ""; }
            if (string.IsNullOrEmpty(netsh))
            {
                error = L.T("network.firewallFailed");
                return false;
            }

            ProcessResult result;
            try
            {
                result = ProcessRunner.Run(netsh, arguments, Sys.SystemDirectory,
                    15000, null, null);
            }
            catch (Exception)
            {
                error = L.T("network.firewallFailed");
                return false;
            }
            if (result == null || !result.Started || result.ExitCode != 0)
            {
                error = L.T("network.firewallFailed");
                return false;
            }
            return true;
        }
    }
}
