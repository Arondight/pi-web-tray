using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PiWebTray
{
    [TestClass]
    public sealed class HttpProbeRegressionTests
    {
        [TestMethod]
        public void IsHttpOkAcceptsSuccessfulLoopbackResponse()
        {
            int port = StartHttpResponseServer(200, "ok");
            Assert.IsTrue(Net.IsHttpOk("http://127.0.0.1:" + port + "/", 2000));
        }

        [TestMethod]
        public void IsHttpOkRejectsNotFound()
        {
            int port = StartHttpResponseServer(404, "not found");
            Assert.IsFalse(Net.IsHttpOk("http://127.0.0.1:" + port + "/", 2000));
        }

        [TestMethod]
        public void IsHttpOkTimesOutWhenServerDoesNotRespond()
        {
            using (ManualResetEvent release = new ManualResetEvent(false))
            using (ManualResetEvent requestReceived = new ManualResetEvent(false))
            {
                int port = StartSilentHttpServer(release, requestReceived);
                try
                {
                    Assert.IsFalse(Net.IsHttpOk("http://127.0.0.1:" + port + "/", 100));
                    Assert.IsTrue(requestReceived.WaitOne(0),
                        "The server must receive the request and withhold its response.");
                }
                finally
                {
                    release.Set();
                }
            }
        }

        [TestMethod]
        public void IsPiWebHttpAcceptsMarker()
        {
            int port = StartHttpResponseServer(200, "pi-web fixture");
            Assert.IsTrue(Net.IsPiWebHttp(port, 2000));
        }

        [TestMethod]
        public void IsPiWebHttpRejectsUnrelatedService()
        {
            int port = StartHttpResponseServer(200, "unrelated service");
            Assert.IsFalse(Net.IsPiWebHttp(port, 2000));
        }

        private static int StartHttpResponseServer(int statusCode, string body)
        {
            TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            byte[] payload = Encoding.UTF8.GetBytes(body);
            string reason = statusCode == 200 ? "OK" : statusCode == 404 ? "Not Found" : "Error";
            Thread worker = new Thread(delegate ()
            {
                try
                {
                    using (TcpClient client = listener.AcceptTcpClient())
                    using (NetworkStream stream = client.GetStream())
                    {
                        if (ReadRequestHeaders(stream) == null) return;
                        byte[] headers = Encoding.ASCII.GetBytes(
                            "HTTP/1.1 " + statusCode.ToString(CultureInfo.InvariantCulture) + " " + reason + "\r\n"
                            + "Content-Type: text/plain; charset=utf-8\r\n"
                            + "Content-Length: " + payload.Length.ToString(CultureInfo.InvariantCulture) + "\r\n"
                            + "Connection: close\r\n\r\n");
                        stream.Write(headers, 0, headers.Length);
                        stream.Write(payload, 0, payload.Length);
                        stream.Flush();
                    }
                }
                catch (Exception) { }
                finally { listener.Stop(); }
            });
            worker.IsBackground = true;
            worker.Start();
            return port;
        }

        private static int StartSilentHttpServer(ManualResetEvent release, ManualResetEvent requestReceived)
        {
            TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Thread worker = new Thread(delegate ()
            {
                try
                {
                    using (TcpClient client = listener.AcceptTcpClient())
                    using (NetworkStream stream = client.GetStream())
                    {
                        if (ReadRequestHeaders(stream) == null) return;
                        requestReceived.Set();
                        release.WaitOne(5000);
                    }
                }
                catch (Exception) { }
                finally { listener.Stop(); }
            });
            worker.IsBackground = true;
            worker.Start();
            return port;
        }

        private static string ReadRequestHeaders(Stream stream)
        {
            MemoryStream data = new MemoryStream();
            int state = 0;
            while (data.Length < 8192)
            {
                int value = stream.ReadByte();
                if (value < 0) break;
                data.WriteByte((byte)value);
                if ((state == 0 && value == '\r') || (state == 1 && value == '\n')
                    || (state == 2 && value == '\r') || (state == 3 && value == '\n'))
                {
                    state++;
                    if (state == 4) break;
                }
                else
                {
                    state = value == '\r' ? 1 : 0;
                }
            }
            return data.Length == 0 ? null : Encoding.ASCII.GetString(data.ToArray());
        }
    }
}
