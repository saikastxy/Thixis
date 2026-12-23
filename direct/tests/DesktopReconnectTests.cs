#if !THIXIS_CHECKS
#error DesktopReconnectTests requires isolated test pipes and keys.
#endif
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using LanDesktop.Controller;
using LanDesktop.Direct;

// Simulate just the local routes and discovery. All TLS, control-code proof,
// window, heartbeat, teardown and MCP handling runs against the real viewer.
internal static class DesktopReconnectTests
{
    private const string Initial = "192.168.2.125", Next = "192.168.2.145", Code = "fixture-reconnect";
    private static int checks;

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
        Interlocked.Increment(ref checks);
    }

    private static void Until(Func<bool> ready, string name, int timeout = 8000)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (!ready() && watch.ElapsedMilliseconds < timeout)
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }
        Check(ready(), name);
    }

    private sealed class Routes : DesktopRoutes, IDisposable
    {
        private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        public volatile bool Online, NoDiscovery, FailNextHandshake;
        public int Lookups, Attempts;
        public volatile string Target;
        public Routes() { listener.Start(); }
        public override string Connect(TcpClient tcp, string target, DesktopReconnect identity)
        {
            Target = target;
            Interlocked.Increment(ref Attempts);
            if (FailNextHandshake)
            {
                FailNextHandshake = false;
                throw new AuthenticationException("Temporary TLS failure before receiving a certificate.");
            }
            tcp.Connect((IPEndPoint)listener.LocalEndpoint);
            return "fixture-network";
        }
        public override List<DiscoveredHost> Find(DesktopReconnect identity)
        {
            Interlocked.Increment(ref Lookups);
            if (!Online) return null;
            if (NoDiscovery) return new List<DiscoveredHost>();
            return new List<DiscoveredHost> {
                new DiscoveredHost("SUPERPC", IPAddress.Parse(Initial), false),
                new DiscoveredHost("SUPERPC", IPAddress.Parse(Next), false) };
        }
        public Task<SslStream> Accept(X509Certificate2 cert)
        {
            return Task.Run(delegate {
                TcpClient tcp = listener.AcceptTcpClient();
                tcp.ReceiveTimeout = 6000;
                try
                {
                    var tls = ControlCode.OpenHost(tcp.GetStream(), cert, Code);
                    DesktopProtocol.WriteDecision(tls, true);
                    Check(DesktopProtocol.ReadTag(tls) == DesktopProtocol.EnableHeartbeat, "negotiated heartbeat");
                    Check(DesktopProtocol.ReadTag(tls) == DesktopProtocol.EnableControlStatus, "negotiated role");
                    DesktopProtocol.WriteTag(tls, DesktopProtocol.Heartbeat);
                    DesktopProtocol.WriteControlStatus(tls, true, 1);
                    return tls;
                }
                catch { tcp.Close(); throw; }
            });
        }
        public void Dispose() { listener.Stop(); }
    }

    private static SslStream Ready(Task<SslStream> accepted, DesktopViewer viewer, string target)
    {
        Until(() => accepted.IsCompleted, "handshake completed");
        SslStream wire = accepted.GetAwaiter().GetResult();
        Until(() => viewer.Text.Contains("桌面已连接") && viewer.Text.Contains(target) &&
            viewer.SupportsAttachedTerminal && DesktopPipe.Sessions().Length == 1, "approved window and Agent " + target);
        return wire;
    }

    [STAThread]
    public static void Main()
    {
        using (var share = DesktopDeviceIdentity.CreateCertificate())
        using (var restarted = DesktopDeviceIdentity.CreateCertificate())
        using (var legacy = DesktopProtocol.CreateCertificate())
        using (var routes = new Routes())
        using (var viewer = new DesktopViewer(Initial, Code, false, delegate { }))
        {
            Check(DesktopReconnect.Remember(null, share, false) == null &&
                DesktopReconnect.Remember("test", share, true) == null &&
                DesktopReconnect.Remember("test", legacy, false) == null, "no implicit upgrade");
            var pinned = DesktopReconnect.Remember("test", share, false);
            Check(pinned.Matches(share) && !pinned.Matches(restarted) && !pinned.Matches(legacy) &&
                !pinned.Matches(null), "pin the complete share, not just the persistent device key");
            Check(DesktopReconnect.DelayMs(0) == 0 && DesktopReconnect.DelayMs(3) == 5000 &&
                DesktopReconnect.DelayMs(100) == 5000, "bounded backoff");
            IntPtr handle = viewer.Handle;
            var first = routes.Accept(share);
            var reader = Task.Run(() => viewer.Receive(routes));
            string previous;
            DesktopAttachment oldTerminal;
            using (Ready(first, viewer, Initial))
            {
                previous = DesktopPipe.Sessions().Single();
                oldTerminal = viewer.TerminalService;
                Check(routes.Target == Initial, "initial address");
            }
            Until(() => routes.Lookups > 0 && viewer.Text.Contains("正在重连") &&
                !viewer.Text.Contains("已连接") && DesktopPipe.Sessions().Length == 0, "no stale title or MCP pipe");
            Check(routes.Attempts == 1 && !viewer.SupportsAttachedTerminal && viewer.ClipboardService == null,
                "no connection or grants on an unknown network");
            var wrong = routes.Accept(restarted);
            routes.Online = true;
            Until(() => wrong.IsCompleted, "same device, new share was checked");
            Check(wrong.IsFaulted && (wrong.Exception.GetBaseException() is AuthenticationException ||
                wrong.Exception.GetBaseException() is IOException), "different share rejected before approval");
            using (var resumed = Ready(routes.Accept(share), viewer, Next))
            {
                string current = DesktopPipe.Sessions().Single();
                var info = (Dictionary<string, object>)DesktopPipe.Call(current, "desktop_info", new Dictionary<string, object>());
                Check(current != previous && (string)info["device_id"] == pinned.Device &&
                    !(bool)info["terminal_authorized"], "new session ID, stable device, no terminal grant");
                Check(routes.Target == Next && viewer.Handle == handle && viewer.Text.Contains("已恢复连接"),
                    "same window switched to a verified new address");
                bool revoked = false;
                try { oldTerminal.Acquire(); } catch (IOException) { revoked = true; }
                Check(revoked && oldTerminal != viewer.TerminalService, "old terminal cannot borrow a new grant");
                routes.NoDiscovery = true;
                routes.FailNextHandshake = true;
                var ping = Task.Run(delegate {
                    for (;;)
                    {
                        int tag = DesktopProtocol.ReadTag(resumed);
                        if (tag == DesktopProtocol.Heartbeat) return true;
                        if (tag == DesktopProtocol.EnablePresence || tag == DesktopProtocol.EnablePointer ||
                            tag == DesktopProtocol.EnableFrameDelta || tag == DesktopProtocol.EnableFileTransfer ||
                            tag == DesktopProtocol.EnableTerminalShortcut) continue;
                        if (DesktopProtocol.ReadInput(resumed, tag).Kind != InputKind.Viewport) return false;
                    }
                });
                Until(() => ping.IsCompleted, "idle client heartbeat delivered");
                Check(ping.Result, "idle heartbeat was not input or Agent activity");
                // Keep TLS open but stop all traffic. This must be detected even
                // without a FIN, a reset, mouse movement or a new screen frame.
                Until(() => routes.Attempts >= 4 && viewer.Text.Contains("正在重连"),
                    "silent peer timed out", DesktopProtocol.HeartbeatTimeoutMs + 5000);
            }
            using (Ready(routes.Accept(share), viewer, Next))
            {
                Check(routes.Target == Next && routes.Attempts == 5,
                    "without UDP a transient handshake failure does not blacklist the last address");
                routes.Online = false;
            }
            Until(() => viewer.Text.Contains("正在重连"), "second loss is recoverable");
            viewer.Dispose();
            Check(reader.Wait(3000) && DesktopPipe.Sessions().Length == 0, "close cancels retries and removes MCP pipe");
        }
        Console.WriteLine("Passed {0} desktop reconnect checks.", checks);
    }
}
