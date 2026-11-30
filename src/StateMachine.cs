// Pi Web Tray — state-machine safeguards
//
// Layer-1 guards for the tray state machine: a bounded phase-transition trace
// (an audit trail for the implicit state machine) and pure invariant checks.
// Keeping these as small standalone helpers makes them unit-testable without
// constructing the full TrayApp, and gives future refactors a regression net.

using System;
using System.Collections.Generic;

namespace PiWebTray
{
    // Bounded ring of recent phase transitions, oldest first.
    internal sealed class PhaseTrace
    {
        private readonly Queue<string> _entries = new Queue<string>();
        private readonly int _capacity;

        internal PhaseTrace(int capacity)
        {
            _capacity = capacity < 1 ? 1 : capacity;
        }

        internal void Record(Phase from, Phase to)
        {
            lock (_entries)
            {
                _entries.Enqueue(from + " -> " + to);
                while (_entries.Count > _capacity) _entries.Dequeue();
            }
        }

        internal string[] Snapshot()
        {
            lock (_entries) { return _entries.ToArray(); }
        }
    }

    // A start request held while an external update owns the installation lock,
    // together with its retry / warn / give-up schedule. Consolidates five parallel
    // fields into one unit so the request is set, cleared and consumed as a whole.
    internal sealed class PendingStartAfterUpdate
    {
        internal bool Active;
        internal bool Open;
        internal DateTime At = DateTime.MinValue;
        internal DateTime WarnAt = DateTime.MinValue;
        internal DateTime Deadline = DateTime.MinValue;

        internal void Clear()
        {
            Active = false;
            Open = false;
            At = DateTime.MinValue;
            WarnAt = DateTime.MinValue;
            Deadline = DateTime.MinValue;
        }
    }

    internal static class StateInvariants
    {
        // Pure consistency rules that must hold whenever the poll loop is idle.
        // Returns human-readable violations (empty = consistent). New rules should
        // be added only once they are verified to hold in every legitimate state,
        // so a failure always indicates a real regression rather than a false alarm.
        internal static List<string> Check(int modalDepth, int autoRestartAttempts, Phase phase)
        {
            List<string> violations = new List<string>();
            if (modalDepth < 0)
                violations.Add("modalDepth is negative (" + modalDepth + ")");
            if (autoRestartAttempts < 0 || autoRestartAttempts > 3)
                violations.Add("autoRestartAttempts out of [0,3] (" + autoRestartAttempts + ")");
            if (!Enum.IsDefined(typeof(Phase), phase))
                violations.Add("phase is not a defined value (" + phase + ")");
            return violations;
        }
    }
}
