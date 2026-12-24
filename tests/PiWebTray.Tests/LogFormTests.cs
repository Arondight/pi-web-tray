using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PiWebTray
{

    [TestClass]
    public sealed class LogFormTests
    {
        private static string TempDir(string name)
        {
            string dir = Path.Combine(Path.GetTempPath(), "PiWebTrayTests", name + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void DeleteTree(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        private static TextBox View(LogForm form)
        {
            return (TextBox)typeof(LogForm).GetField("_text", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(form);
        }

        private static void Append(string path, params byte[] bytes)
        {
            using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete))
            {
                stream.Write(bytes, 0, bytes.Length);
            }
        }

        [TestMethod]
        public void IncrementalReadsPreserveSplitBomCjkAndEmoji()
        {
            string dir = TempDir("log-split");
            string log = Path.Combine(dir, "server.log");
            try
            {
                File.WriteAllBytes(log, Array.Empty<byte>());
                using (var form = new LogForm(log, "Log"))
                {
                    Append(log, 0xEF);
                    form.RefreshLog(true);
                    Assert.IsFalse(View(form).Text.Contains("\uFFFD"));
                    Append(log, 0xBB);
                    form.RefreshLog(true);
                    Assert.IsFalse(View(form).Text.Contains("\uFFFD"));
                    Append(log, 0xBF, (byte)'a', 0xE4);
                    form.RefreshLog(true);
                    Assert.AreEqual("a", View(form).Text);
                    Assert.IsFalse(View(form).Text.Contains("\uFFFD"));

                    Append(log, 0xBD, 0xA0, (byte)'b', 0xF0, 0x9F);
                    form.RefreshLog(true);
                    Assert.AreEqual("a你b", View(form).Text);
                    Assert.IsFalse(View(form).Text.Contains("\uFFFD"));

                    Append(log, 0x98, 0x80);
                    form.RefreshLog(true);
                    Assert.AreEqual("a你b😀", View(form).Text);
                    Assert.IsFalse(View(form).Text.Contains("\uFFFD"));
                }
            }
            finally { DeleteTree(dir); }
        }

        [TestMethod]
        public void IncrementalReaderResetsAfterRewriteDeleteAndRecreate()
        {
            string dir = TempDir("log-reset");
            string log = Path.Combine(dir, "server.log");
            try
            {
                File.WriteAllBytes(log, new byte[] { (byte)'a', 0xE4 });
                using (var form = new LogForm(log, "Log"))
                {
                    Assert.IsFalse(View(form).Text.Contains("\uFFFD"));
                    File.WriteAllBytes(log, Encoding.UTF8.GetBytes("x中"));
                    form.RefreshLog(true);
                    Assert.AreEqual("x中", View(form).Text);
                    Assert.IsFalse(View(form).Text.Contains("\uFFFD"));

                    File.Delete(log);
                    form.RefreshLog(true);
                    Assert.AreEqual("", View(form).Text);
                    File.WriteAllBytes(log, Encoding.UTF8.GetBytes("新😀"));
                    form.RefreshLog(true);
                    Assert.AreEqual("新😀", View(form).Text);
                }
            }
            finally { DeleteTree(dir); }
        }

        [TestMethod]
        public void TailStartsAtUtf8BoundaryAndCapPreservesSurrogatePairs()
        {
            string dir = TempDir("log-tail");
            string log = Path.Combine(dir, "server.log");
            try
            {
                string content = new string('a', 9) + "你" + new string('b', 128 * 1024 - 2);
                File.WriteAllBytes(log, Encoding.UTF8.GetBytes(content));
                using (var form = new LogForm(log, "Log"))
                {
                    string tail = (string)typeof(LogForm).GetMethod("ReadTail",
                        BindingFlags.Instance | BindingFlags.NonPublic)
                        .Invoke(form, new object[] { 0L });
                    StringAssert.Contains(tail, "你");
                    Assert.IsFalse(tail.Contains("\uFFFD"));
                }

                string capped = "a😀" + new string('b', 128 * 1024 - 1);
                string result = (string)typeof(LogForm).GetMethod("CapTail",
                    BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { capped });
                Assert.IsTrue(result.StartsWith("😀", StringComparison.Ordinal));
                Assert.IsFalse(char.IsHighSurrogate(result[result.Length - 1]));
            }
            finally { DeleteTree(dir); }
        }
    }
}
