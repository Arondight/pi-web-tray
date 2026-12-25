using System;
using System.Collections.Generic;
using System.Reflection;
using System.Windows.Forms;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PiWebTray
{
    [TestClass]
    public sealed class AboutFormKeyboardTests
    {
        [TestMethod]
        public void ProjectUrlCellIsKeyboardReachable()
        {
            using (AboutForm form = new AboutForm())
            {
                DataGridView table = FindSingleTable(form);
                Assert.IsTrue(table.TabStop,
                    "The About table must be a tab stop so the project URL is keyboard reachable.");
                int projectRow = FindProjectRow(table);
                Assert.IsTrue(projectRow >= 0, "The project URL row must exist.");

                table.CurrentCell = null;
                typeof(Control).GetMethod("OnEnter", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(table, new object[] { EventArgs.Empty });

                Assert.IsNotNull(table.CurrentCell, "Entering the About table must set a current cell.");
                Assert.AreEqual(projectRow, table.CurrentCell.RowIndex,
                    "Entering the About table must focus the project URL row.");
                Assert.AreEqual(1, table.CurrentCell.ColumnIndex,
                    "Entering the About table must focus the URL value cell.");
            }
        }

        [TestMethod]
        public void ProjectUrlKeyRoutingTargetsOnlyUnmodifiedActivationKeys()
        {
            using (AboutForm form = new AboutForm())
            {
                DataGridView table = FindSingleTable(form);
                int projectRow = FindProjectRow(table);
                Assert.IsTrue(projectRow >= 0, "The project URL row must exist.");
                MethodInfo route = typeof(AboutForm).GetMethod("TryHandleProjectCellKey",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(route, "About must route activation keys for the project cell.");

                table.CurrentCell = table.Rows[projectRow].Cells[1];
                AssertActivation(route, form, Keys.Enter, true);
                AssertActivation(route, form, Keys.Space, true);
                AssertActivation(route, form, Keys.Control | Keys.Space, false);
                AssertActivation(route, form, Keys.Shift | Keys.Enter, false);
                AssertActivation(route, form, Keys.A, false);

                table.CurrentCell = table.Rows[projectRow].Cells[0];
                AssertActivation(route, form, Keys.Enter, false);
                table.CurrentCell = table.Rows[projectRow == 0 ? 1 : 0].Cells[1];
                AssertActivation(route, form, Keys.Enter, false);
                table.CurrentCell = null;
                AssertActivation(route, form, Keys.Enter, false);
            }
        }

        private static void AssertActivation(
            MethodInfo route, AboutForm form, Keys key, bool expected)
        {
            KeyEventArgs args = new KeyEventArgs(key);
            Assert.AreEqual(expected, (bool)route.Invoke(form, new object[] { args }),
                "Unexpected key routing for " + key + ".");
            Assert.AreEqual(expected, args.Handled, "Unexpected Handled state for " + key + ".");
            Assert.AreEqual(expected, args.SuppressKeyPress,
                "Unexpected SuppressKeyPress state for " + key + ".");
        }

        private static DataGridView FindSingleTable(AboutForm form)
        {
            List<DataGridView> tables = FindControls<DataGridView>(form);
            Assert.AreEqual(1, tables.Count, "About should contain the information table.");
            return tables[0];
        }

        private static int FindProjectRow(DataGridView table)
        {
            for (int row = 0; row < table.Rows.Count; row++)
            {
                if (table.Rows[row].Cells.Count > 1
                    && Program.ProjectUrl.Equals(table.Rows[row].Cells[1].Value))
                    return row;
            }
            return -1;
        }

        private static List<T> FindControls<T>(Control parent) where T : Control
        {
            List<T> controls = new List<T>();
            foreach (Control child in parent.Controls)
            {
                if (child is T) controls.Add((T)(object)child);
                controls.AddRange(FindControls<T>(child));
            }
            return controls;
        }
    }
}
