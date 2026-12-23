using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using LanDesktop.Controller;
using LanDesktop.Direct;

// The optional TCP regression uses a loopback-only fixture. No OS screen or input is accessed.
namespace LanDesktop.Controller
{
    internal sealed class LanSubnet
    {
        public readonly uint Address;
        public LanSubnet(uint address = 0x7f000001) { Address = address; }
    }
    internal static class Ipv4
    {
        public static byte[] Bytes(uint address) { return new byte[] { 127, 0, 0, (byte)address }; }
        public static bool TryParse(string text, out uint address) { address = 0x7f000001u; return text == "127.0.0.1"; }
        public static string Format(uint address) { return "127.0.0.1"; }
        public static uint Read(IPAddress address) { return IPAddress.IsLoopback(address) ? 0x7f000001u : 0; }
    }
    internal sealed class NetworkSnapshot
    {
        public static NetworkSnapshot Read() { return new NetworkSnapshot(); }
        public bool CanConnect(uint target) { return target == 0x7f000001u; }
        public bool CanConnectVia(uint address, LanSubnet local) { return address == 0x7f000001u; }
    }
}

namespace LanDesktop.Direct
{
    internal static class TrustedNetwork
    {
        public static volatile LanSubnet Active = new LanSubnet();
        public static volatile string Profile = "test";
        public static readonly AutoResetEvent Rejected = new AutoResetEvent(false);
        public static string Read(LanSubnet local)
        {
            LanSubnet active = Active;
            return active != null && local.Address == active.Address ? Profile : null;
        }
        public static LanSubnet Resolve(string identity, NetworkSnapshot snapshot)
        {
            if (identity != null && identity == Profile) return Active;
            Rejected.Set();
            return null;
        }
    }
    internal enum DiscoveryMode { CurrentDesktop }
    internal static class LanDiscovery
    {
        public static IDisposable Listen(LanSubnet local, DiscoveryMode mode, byte[] reconnectHint)
        {
            return new MemoryStream();
        }
    }
    internal sealed class HostWindow
    {
        public readonly AutoResetEvent Waiting = new AutoResetEvent(false);
        public readonly ManualResetEvent Ended = new ManualResetEvent(false);
        public readonly AutoResetEvent FilesReady = new AutoResetEvent(false);
        public FileTransfer Files;
        public IntPtr TransferWindowHandle { get { return IntPtr.Zero; } }
        public int Connected, Requests, Viewers;
        public string TerminalCode, ClipboardCode;
        public MemoryStream Terminal, Clipboard;
        public TaskCompletionSource<bool> TerminalFault;
        public void RefreshTerminals(HostShare source) { }
        public IDisposable StartAttachedService(HostShare source, uint local, uint remote, string code, bool clip, IntPtr owner,
            out Task exited)
        {
            exited = null;
            if (clip)
            {
                ClipboardCode = code;
                return Clipboard = new MemoryStream();
            }
            TerminalCode = code;
            TerminalFault = new TaskCompletionSource<bool>();
            exited = TerminalFault.Task;
            return Terminal = new MemoryStream();
        }
        public void ShowRequest(HostShare source, string address) { Interlocked.Increment(ref Requests); }
        public void ShowConnected(HostShare source, string address, int count, bool changed, FileTransfer transfer)
        {
            if (changed) Interlocked.Increment(ref Connected);
            Files = transfer;
            Volatile.Write(ref Viewers, count);
        }
        public void ShowFiles(HostShare source, FileTransfer files) { Files = files; FilesReady.Set(); }
        public void ShowWaiting(HostShare source) { Waiting.Set(); }
        public void Finished(HostShare source, string message) { Ended.Set(); }
    }
    internal static class HostDesktop
    {
        internal static readonly string SharePrefix = @"Local\Thixis.Tests." + Guid.NewGuid().ToString("N") + ".";
        public static volatile bool Unlocked = true;
        public static bool Available() { return Unlocked; }
        public static void RequireAvailable()
        {
            if (!Available()) throw new InvalidOperationException("Fixture is locked");
        }
    }
    internal sealed class DesktopCapture : IDisposable
    {
        public static volatile bool StaticScreen;
        private bool clean;
        private static int sources;
        private bool started;
        public static int Sources { get { return Volatile.Read(ref sources); } }
        public void RequestFrame() { clean = false; }
        private int sample;
        private readonly PointerShape shape = new PointerShape(1, 1, 0, 0, new byte[] { 0, 0, 0, 255 });

        public DesktopPointer SamplePointer(IntPtr transferWindow)
        {
            HostDesktop.RequireAvailable();
            return new DesktopPointer(sample++ % 1920, 1, 1920, 1080, shape);
        }

        public bool Capture(MemoryStream jpeg, Size viewport, out int width, out int height, IntPtr transferWindow,
            int pressure, bool pointerLayer)
        {
            HostDesktop.RequireAvailable();
            if (!started) { started = true; Interlocked.Increment(ref sources); }
            width = viewport.IsEmpty ? 8 : Math.Min(8, viewport.Width);
            height = viewport.IsEmpty ? 8 : Math.Min(8, viewport.Height);
            if (clean) return false;
            clean = pointerLayer || StaticScreen;
            jpeg.SetLength(0);
            using (Bitmap image = new Bitmap(width, height))
            using (Graphics graphics = Graphics.FromImage(image))
            {
                graphics.Clear(clean ? Color.White : Color.Black);
                image.Save(jpeg, ImageFormat.Jpeg);
            }
            return true;
        }
        public void Dispose() { }
    }
    internal sealed class HostInput
    {
        public static IntPtr RemoteMessageTag() { return IntPtr.Zero; }
        private static int nextTag;
        public readonly IntPtr MessageTag = (IntPtr)Interlocked.Increment(ref nextTag);
        public static IntPtr LastMessageTag, Released;
        public static InputKind LastKind;
        public static readonly AutoResetEvent Received = new AutoResetEvent(false);
        public static readonly AutoResetEvent Closed = new AutoResetEvent(false);
        public static readonly AutoResetEvent Ignored = new AutoResetEvent(false);
        private readonly HashSet<int> held = new HashSet<int>();
        private bool paused;
        public void SetPaused(bool value)
        {
            lock (held)
            {
                if (value && held.Count != 0)
                {
                    Released = MessageTag;
                    held.Clear();
                }
                paused = value;
            }
        }
        public void Apply(DesktopInput value)
        {
            lock (held)
            {
                if (paused && value.Kind != InputKind.ReleaseAll) { Ignored.Set(); return; }
                switch (value.Kind)
                {
                    case InputKind.KeyDown: held.Add(value.Value); break;
                    case InputKind.KeyUp: held.Remove(value.Value); break;
                    case InputKind.ButtonDown: held.Add(-value.Value); break;
                    case InputKind.ButtonUp: held.Remove(-value.Value); break;
                    case InputKind.ReleaseAll: held.Clear(); break;
                }
                LastKind = value.Kind;
                LastMessageTag = MessageTag;
                Received.Set();
            }
        }
        public void Close() { SetPaused(true); Closed.Set(); }
    }
}

internal static class HostShareTests
{
    private const string Code = "fixture-working-code";
    private static int checks;
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
        checks++;
    }

    private static void RateLimit()
    {
        FailedAttempts failures = new FailedAttempts();
        for (uint i = 1; i <= 5; i++)
        {
            Check(failures.CanTry(1, i), "initial attempts");
            Check(!failures.CanTry(1, i, 6 - (int)i, 6 - (int)i), "concurrent handshake reservations");
            failures.Record(1, i);
        }
        Check(!failures.CanTry(1, 60000) && failures.CanTry(2, 60000), "per-source throttle");
        Check(failures.CanTry(1, 60001), "rolling timeout");
        for (uint i = 2; i <= 27; i++) failures.Record(i, 60001);
        Check(!failures.CanTry(31, 60001), "global bound across sources");
        Check(failures.CanTry(1, 120001), "global recovery");
        Check(!failures.CanTry(1, 120001, 30), "global handshake reservations");
    }

    private static void TestFrameHandoff()
    {
        var fast = new FrameDelivery();
        var slow = new FrameDelivery();
        long ms = Stopwatch.Frequency / 1000;
        slow.Observe(800000, 0, 35 * ms);
        Check(slow.Pressure == 0, "one delayed write does not cause a resize");
        slow.Observe(800000, 35 * ms, 70 * ms);
        Check(slow.Pressure == 1 && fast.Pressure == 0, "one slower viewer gets its own motion tier");
        slow.Observe(500000, 70 * ms, 150 * ms);
        slow.Observe(500000, 150 * ms, 230 * ms);
        Check(slow.Pressure == 3, "sustained congestion reaches the smallest preview");
        for (int i = 0; i < 100; i++) slow.Observe(1024, (230 + i) * ms, (231 + i) * ms);
        Check(slow.Pressure == 3, "tiny patches do not indicate available bandwidth");
        for (int i = 0; i < 36; i++) slow.Observe(80000, (330 + i * 12) * ms, (334 + i * 12) * ms);
        Check(slow.Pressure == 2, "sustained headroom restores detail incrementally");
        DesktopOutputQueue latest = new DesktopOutputQueue();
        CapturedFrame capture = new CapturedFrame(), sending = new CapturedFrame();
        PerformanceSample sample;
        capture.Width = 1;
        latest.Publish(ref capture);
        capture.Width = 2;
        latest.Publish(ref capture);
        Check(latest.Take(ref sending, out sample) == DesktopOutput.Frame && sending.Width == 2, "send newest completed frame");
        for (int i = 3; i <= 30; i++)
        {
            capture.Width = i;
            latest.Publish(ref capture);
        }
        Check(sending.Width == 2, "slow network writer retains exclusive frame ownership");
        Check(latest.RequestTerminal() && latest.RequestTerminal(), "queue the viewer shortcut without blocking the UI");
        Check(latest.Take(ref sending, out sample) == DesktopOutput.OpenTerminal && sending.Width == 2, "shortcut precedes pending frame");
        latest.PublishPerformance(new PerformanceSample { RequestId = 1 });
        latest.PublishPerformance(new PerformanceSample { RequestId = 2 });
        Check(latest.Take(ref sending, out sample) == DesktopOutput.Performance && sample.RequestId == 2 &&
            sending.Width == 2, "coalesce readings without disturbing the frame");
        Check(latest.Take(ref sending, out sample) == DesktopOutput.Frame && sending.Width == 30 && sample == null,
            "one prompt, newest frame preserved");
        latest.RequestTerminal();
        Check(latest.Take(ref sending, out sample) == DesktopOutput.OpenTerminal, "a static desktop delivers the shortcut");
        latest.UpdateControl(false, 3);
        latest.UpdateControl(false, 2);
        latest.UpdateControl(true, 1);
        Check(latest.Take(ref sending, out sample) == DesktopOutput.ControlStatus && latest.SendingStatus == -2 &&
            latest.Take(ref sending, out sample) == DesktopOutput.ControlStatus && latest.SendingStatus == 1,
            "coalesce the count without losing a brief revocation");
        latest.UpdatePresence(new DesktopPresence(3, 1, 1, 0), 2);
        latest.UpdatePresence(new DesktopPresence(2, 0, 0, 0), 2);
        Check(latest.Take(ref sending, out sample) == DesktopOutput.Presence &&
            latest.SendingPresence.Connected == 2 && latest.SendingPresence.Self == 2 &&
            latest.SendingPresence.Active == 0, "slow writer sends only the most recent activity");
        Check(latest.EnableHeartbeat() && !latest.EnableHeartbeat(), "heartbeat negotiation is single-use");
        latest.Publish(ref capture);
        Check(latest.Take(ref sending, out sample) == DesktopOutput.Frame, "no stale presence packet before next frame");
        latest.PublishPerformance(new PerformanceSample { RequestId = 3 });
        latest.Stop();
        Check(!latest.RequestTerminal() && latest.Take(ref sending, out sample) == DesktopOutput.Stopped && sample == null,
            "closed session discards shortcuts and samples");
        var idle = new DesktopOutputQueue();
        Check(idle.EnableHeartbeat(), "enable idle heartbeats");
        Task<DesktopOutput> waiting = Task.Run(() => idle.Take(ref sending, out sample));
        Check(!waiting.Wait(50), "no immediate heartbeat");
        idle.Stop();
        Check(waiting.Wait(1500) && waiting.Result == DesktopOutput.Stopped && !idle.EnableHeartbeat(),
            "stop wakes a timed wait without sending a heartbeat");
    }

    private static void ActivityLifetime()
    {
        var activity = new DesktopActivity();
        Check(!activity.Manual(0) && !activity.Agent(0), "a new connection starts idle");
        activity.Observe(100, false);
        Check(activity.Manual(3099) && !activity.Manual(3100) && !activity.Agent(3100), "manual activity expires");
        activity.Observe(4000, true);
        Check(!activity.Manual(4000) && activity.Agent(4000), "an agent can work without manual input");
        activity.Observe(6000, false);
        Check(activity.Manual(8999) && activity.Agent(8999) && !activity.Manual(9000) &&
            activity.Agent(11999) && !activity.Agent(12000), "manual and agent activity expire independently");
        activity.Observe(13000, true, -1);
        activity.Observe(14000, false, 65);
        Check(activity.Manual(25000) && activity.Agent(25000) && activity.Release(-1) &&
            !activity.Agent(25000) && activity.Manual(25000), "held buttons stay active past the timeout");
        activity.ReleaseAll();
        Check(!activity.Manual(25000) && !activity.Agent(25000), "interrupted gestures no longer count as held");
    }

    private static TcpClient Connect(IPAddress target = null)
    {
        TcpClient client = new TcpClient();
        try
        {
            client.ReceiveTimeout = client.SendTimeout = 5000;
            client.Connect(target ?? IPAddress.Loopback, DesktopProtocol.Port);
            return client;
        }
        catch { client.Close(); throw; }
    }

    private static void AddressChange()
    {
        var window = new HostWindow();
        var original = new LanSubnet();
        var renewed = new LanSubnet(0x7f000002);
        var host = new HostShare(window, original, Code);
        host.Start();
        try
        {
            byte[] certificate;
            LanSubnet current;
            using (var client = Connect())
            using (var stream = ControlCode.OpenViewer(client.GetStream(), Code))
            {
                Check(DesktopProtocol.ReadDecision(stream) && DesktopProtocol.ReadFrame(stream).Width == 8,
                    "desktop on the original address");
                certificate = stream.RemoteCertificate.GetRawCertData();
                DesktopProtocol.WriteTag(stream, DesktopProtocol.StartSharedTerminal);
                ExpectPacket(stream, DesktopProtocol.TerminalReady);
                DesktopProtocol.ReadTerminalKey(stream);
                TrustedNetwork.Profile = "other";
                TrustedNetwork.Active = renewed;
                Check(TrustedNetwork.Rejected.WaitOne(8000) && host.TryGetBinding(out current) && current == null &&
                    !host.Discoverable && !window.Terminal.CanRead && host.PollPresence().Connected == 0,
                    "different network pauses TCP/UDP, revokes attached services and invalidates old viewers");
            }
            TrustedNetwork.Profile = "test";
            Check(SpinWait.SpinUntil(() => host.TryGetBinding(out current) && current == renewed, 8000) &&
                host.Discoverable && host.ProjectNetwork(original) == null && host.ProjectNetwork(renewed) == "test",
                "only the matching network resumes both listeners on the renewed address");
            using (var client = Connect(IPAddress.Parse("127.0.0.2")))
            using (var stream = ControlCode.OpenViewer(client.GetStream(), Code))
            {
                Check(DesktopProtocol.ReadDecision(stream) && DesktopProtocol.ReadFrame(stream).Width == 8 &&
                    stream.RemoteCertificate.GetRawCertData().SequenceEqual(certificate) && host.TerminalCount == 0,
                    "same share certificate, fresh authentication and no automatic terminal grant");
            }
            TrustedNetwork.Active = original;
            Check(SpinWait.SpinUntil(() => host.TryGetBinding(out current) && current == original, 8000),
                "a direct IP change on the same network also rebinds the listener");
            TrustedNetwork.Active = null;
            Check(SpinWait.SpinUntil(() => host.TryGetBinding(out current) && current == null, 6000),
                "disconnected adapter suspends the idle listener");
            host.Stop("manual stop");
            TrustedNetwork.Active = original;
            Check(window.Ended.WaitOne(5000) && !host.TryGetBinding(out current) && !host.Discoverable,
                "manual stop cancels a pending rebind");
        }
        finally
        {
            host.Stop("test complete");
            TrustedNetwork.Profile = "test";
            TrustedNetwork.Active = original;
        }
    }

    private static void TemporaryGuest(byte request)
    {
        var window = new HostWindow();
        var host = new HostShare(window, new LanSubnet(), null);
        LanSubnet ignored;
        Check(!host.TryGetBinding(out ignored), "temporary invitations never auto-rebind");
        host.Start();
        try
        {
            using (var client = Connect())
            using (var tls = DesktopProtocol.OpenViewer(client.GetStream(), host.Invitation))
            {
                Check(SpinWait.SpinUntil(() => Volatile.Read(ref window.Requests) == 1, 5000) &&
                    host.PollPresence().Connected == 0 && host.Answer(true) &&
                    DesktopProtocol.ReadDecision(tls), "temporary invite still needs initial approval");
                Refused("single-use invitation refuses a second viewer");
                CheckPerformance(tls, 31);
                DesktopProtocol.WriteTag(tls, DesktopProtocol.EnablePresence);
                Presence(tls, 1, 0, 0, 1);
                host.SetLocalDialogOpen(true);
                DesktopProtocol.WriteInput(tls, new DesktopInput(InputKind.Move, 10, 10), true);
                Check(HostInput.Ignored.WaitOne(5000) && host.PollPresence().Active == 0,
                    "a blocked invitation input is not agent activity");
                host.SetLocalDialogOpen(false);
                DesktopProtocol.WriteInput(tls, new DesktopInput(InputKind.Move, 10, 10));
                Check(HostInput.Received.WaitOne(5000) && host.IsCurrentInput(HostInput.LastMessageTag) &&
                    !host.IsTrustedInput(HostInput.LastMessageTag), "guest cannot manage projects");
                host.SetLocalDialogOpen(true);
                DesktopProtocol.WriteInput(tls, new DesktopInput(InputKind.ButtonDown, 12, 16, 1));
                Check(HostInput.Ignored.WaitOne(5000), "guest cannot approve a private dialog");
                DesktopProtocol.WriteTag(tls, request);
                Check(window.Ended.WaitOne(5000) && window.Terminal == null && window.Clipboard == null,
                    "guest cannot request control-code features");
            }
        }
        finally { host.Stop("test complete"); }
    }

    private static void Refused(string message)
    {
        using (TcpClient extra = Connect())
        {
            try { Check(extra.GetStream().ReadByte() == -1, message); }
            catch (IOException ex)
            {
                SocketException closed = ex.InnerException as SocketException;
                Check(closed != null && (closed.SocketErrorCode == SocketError.ConnectionReset ||
                    closed.SocketErrorCode == SocketError.ConnectionAborted), message);
            }
        }
    }

    private static void ExpectPacket(SslStream stream, int expected)
    {
        var clock = Stopwatch.StartNew();
        int tag;
        while ((tag = DesktopProtocol.ReadTag(stream)) == 'F')
        {
            DesktopProtocol.ReadFrame(stream, tag);
            if (clock.ElapsedMilliseconds > 5000) throw new TimeoutException("Missing desktop packet " + expected);
        }
        Check(tag == expected, "Expected packet " + expected + ", received " + tag);
    }

    private static void Role(SslStream stream, bool controlling, int count)
    {
        ExpectPacket(stream, DesktopProtocol.ControlStatus);
        bool owner;
        int total;
        DesktopProtocol.ReadControlStatus(stream, out owner, out total);
        Check(owner == controlling && total == count, "wrong role or viewer count, expected " + controlling + "/" + count);
    }

    private static void Presence(SslStream stream, int connected, int manual, int agents, int self)
    {
        ExpectPacket(stream, DesktopProtocol.PresenceUpdate);
        DesktopPresence state = DesktopProtocol.ReadPresence(stream);
        Check(state.Connected == connected && state.Manual == manual && state.Agents == agents &&
            state.Active == (manual | agents) &&
            state.Self == self && state.Addresses == null, "wrong presence masks for viewer " + self);
    }

    private static IntPtr Deliver(HostShare host, SslStream stream, DesktopInput input, bool agent = false)
    {
        DesktopProtocol.WriteInput(stream, input, agent);
        Check(HostInput.Received.WaitOne(3000) && HostInput.LastKind == input.Kind &&
            host.IsCurrentInput(HostInput.LastMessageTag) && host.IsTrustedInput(HostInput.LastMessageTag),
            "accepted input is attributed to the active operator: " + input.Kind);
        return HostInput.LastMessageTag;
    }

    private static IntPtr SendKey(HostShare host, SslStream stream)
    {
        IntPtr tag = Deliver(host, stream, new DesktopInput(InputKind.KeyDown, value: 65));
        Check(Deliver(host, stream, new DesktopInput(InputKind.KeyUp, value: 65)) == tag, "paired key release");
        return tag;
    }

    private static void Blocked(HostShare host, SslStream stream, DesktopInput input, IntPtr active, string message,
        bool agent = false)
    {
        DesktopProtocol.WriteInput(stream, input, agent);
        // A denied service reply on this stream proves the host consumed the
        // preceding input. Do not infer rejection from an arbitrary timeout.
        DesktopProtocol.WriteTag(stream, DesktopProtocol.StartAgentTerminal);
        ExpectPacket(stream, DesktopProtocol.TerminalReady);
        Check(DesktopProtocol.ReadTerminalKey(stream) == null && !HostInput.Received.WaitOne(0) &&
            host.IsCurrentInput(active), message);
    }

    private static void HeartbeatSession()
    {
        var window = new HostWindow();
        var host = new HostShare(window, new LanSubnet(), Code);
        host.Start();
        try
        {
            DesktopCapture.StaticScreen = true;
            using (var client = Connect())
            using (var tls = ControlCode.OpenViewer(client.GetStream(), Code))
            {
                Check(DesktopProtocol.ReadDecision(tls) && DesktopProtocol.SupportsReconnect(tls.RemoteCertificate) &&
                    DesktopProtocol.ReadFrame(tls).Width == 8, "control-code viewer has a static desktop");
                var clock = Stopwatch.StartNew();
                DesktopProtocol.WriteTag(tls, DesktopProtocol.EnableHeartbeat);
                DesktopProtocol.WriteTag(tls, DesktopProtocol.Heartbeat);
                ExpectPacket(tls, DesktopProtocol.Heartbeat);
                Check(clock.ElapsedMilliseconds >= DesktopProtocol.HeartbeatMs - 100 &&
                    host.PollPresence().Active == 0, "idle heartbeat does not count as viewer activity");
                DesktopProtocol.WriteTag(tls, DesktopProtocol.EnableHeartbeat);
                Check(window.Waiting.WaitOne(5000) && host.PollPresence().Connected == 0,
                    "reject repeated heartbeat negotiation");
            }
            using (var client = Connect())
            using (var tls = ControlCode.OpenViewer(client.GetStream(), Code))
            {
                Check(DesktopProtocol.ReadDecision(tls) && DesktopProtocol.ReadFrame(tls).Width == 8,
                    "second viewer joined for the silent-client test");
                var clock = Stopwatch.StartNew();
                DesktopProtocol.WriteTag(tls, DesktopProtocol.EnableHeartbeat);
                Check(window.Waiting.WaitOne(DesktopProtocol.HeartbeatTimeoutMs + 4000) &&
                    clock.ElapsedMilliseconds >= DesktopProtocol.HeartbeatTimeoutMs - 250 &&
                    host.PollPresence().Connected == 0, "a silent client releases its viewer slot without closing TCP");
            }
        }
        finally
        {
            DesktopCapture.StaticScreen = false;
            host.Stop("test complete");
            Check(window.Ended.WaitOne(5000), "heartbeat workers exit");
        }
    }

    private static void PresenceSession()
    {
        var window = new HostWindow();
        var host = new HostShare(window, new LanSubnet(), Code);
        host.Start();
        try
        {
            using (var first = Connect())
            using (var a = ControlCode.OpenViewer(first.GetStream(), Code))
            {
                Check(DesktopProtocol.ReadDecision(a) && DesktopProtocol.SupportsPresence(a.RemoteCertificate),
                    "first viewer can opt into presence");
                DesktopProtocol.WriteTag(a, DesktopProtocol.EnablePresence);
                Presence(a, 1, 0, 0, 1);
                using (var second = Connect())
                using (var b = ControlCode.OpenViewer(second.GetStream(), Code))
                {
                    Check(DesktopProtocol.ReadDecision(b), "second viewer admitted");
                    DesktopProtocol.WriteTag(b, DesktopProtocol.EnablePresence);
                    Presence(a, 3, 0, 0, 1);
                    Presence(b, 3, 0, 0, 2);
                    var idle = host.PollPresence();
                    Check(idle == host.PollPresence() && idle.Self == 0 && idle.Addresses.Length == 4 &&
                        idle.Addresses[0] == "127.0.0.1" && idle.Addresses[1] == idle.Addresses[0],
                        "two connections from the same address have distinct stable slots");
                    var key = Deliver(host, b, new DesktopInput(InputKind.KeyDown, value: 65));
                    var move = new DesktopInput(InputKind.Move, 234, 123);
                    Blocked(host, a, move, key, "agent cannot interrupt a higher-priority gesture", true);
                    Check(host.PollPresence().Active == 2, "suppressed input cannot activate a color");
                    Presence(a, 3, 2, 0, 1);
                    Presence(b, 3, 2, 0, 2);
                    DesktopProtocol.WriteTag(a, DesktopProtocol.AgentActivity);
                    CheckPerformance(a, 85);
                    Check(host.IsCurrentInput(key) && host.PollPresence().Agents == 1,
                        "a screenshot does not claim input priority");
                    Presence(a, 3, 2, 1, 1);
                    Presence(b, 3, 2, 1, 2);
                    Deliver(host, b, move, true);
                    var both = host.PollPresence();
                    Check(both.Manual == 2 && both.Agents == 3 && both.Active == 3,
                        "an operator and its agent can work on the same desktop while another agent is active");
                    Presence(a, 3, 2, 3, 1);
                    Presence(b, 3, 2, 3, 2);
                    first.Close();
                    Presence(b, 2, 2, 2, 2);
                    Check(host.PollPresence().Addresses[0] == null, "departed viewer removed from Host legend");
                    using (var replacement = Connect())
                    using (var c = ControlCode.OpenViewer(replacement.GetStream(), Code))
                    {
                        Check(DesktopProtocol.ReadDecision(c) && DesktopProtocol.ReadFrame(c).Width == 8,
                            "legacy viewer still sees a frame without presence");
                        Presence(b, 3, 2, 2, 2);
                        Deliver(host, c, move);
                        Check(host.PollPresence().Manual == 3 && host.PollPresence().Agents == 2,
                            "legacy input on a reused slot has no inherited agent activity");
                        Presence(b, 3, 3, 2, 2);
                        DesktopProtocol.WriteTag(c, DesktopProtocol.AgentActivity);
                        Presence(b, 2, 2, 2, 2);
                        Check(host.PollPresence().Connected == 2, "unnegotiated agent tag rejected");
                    }
                    host.Stop("test complete");
                    var empty = host.PollPresence();
                    Check(empty.Connected == 0 && empty.Active == 0 && empty.Agents == 0,
                        "stop clears the legend immediately");
                }
            }
        }
        finally
        {
            host.Stop("test complete");
            Check(window.Ended.WaitOne(5000), "all presence workers exit");
        }
    }

    private static void MultiViewer()
    {
        var window = new HostWindow();
        var host = new HostShare(window, new LanSubnet(), Code);
        host.Start();
        var clients = new TcpClient[4];
        var streams = new SslStream[4];
        var tags = new IntPtr[4];
        var terminals = new MemoryStream[4];
        var terminalCodes = new HashSet<string>();
        int sources = DesktopCapture.Sources;
        try
        {
            for (int i = 0; i < 4; i++)
            {
                clients[i] = Connect();
                SslStream stream = streams[i] = ControlCode.OpenViewer(clients[i].GetStream(), Code);
                Check(DesktopProtocol.ReadDecision(stream) && DesktopProtocol.SupportsControlStatus(stream.RemoteCertificate),
                    "four desktop viewers may authenticate independently");
                DesktopProtocol.WriteTag(stream, DesktopProtocol.EnableControlStatus);
                for (int j = 0; j <= i; j++) Role(streams[j], j == i, i + 1);
                Check(DesktopProtocol.ReadFrame(stream).Width == 8 && window.Viewers == i + 1, "new viewer receives a frame");
                if (i > 0)
                    Check(host.IsCurrentInput(tags[0]) && HostInput.Released != tags[0],
                        "joining without input never interrupts the first viewer's held key");
                if (i == 0)
                {
                    DesktopProtocol.WriteTag(stream, DesktopProtocol.EnableTerminalShortcut);
                    tags[0] = SendKey(host, stream);
                    DesktopProtocol.WriteFileTransferHello(stream);
                    Check(window.FilesReady.WaitOne(3000), "controller's transfer window available");
                    DesktopProtocol.WriteTag(stream, DesktopProtocol.StartClipboard);
                    ExpectPacket(stream, DesktopProtocol.ClipboardReady);
                    Check(DesktopProtocol.ReadTerminalKey(stream) != null, "first controller can borrow clipboard");
                    using (var pending = Connect())
                    {
                        Check(SendKey(host, stream) == tags[0], "a pending handshake has no control priority");
                    }
                    Deliver(host, stream, new DesktopInput(InputKind.KeyDown, value: 65));
                }
                if (i == 1)
                {
                    Check(!window.Clipboard.CanRead && window.Files == null, "detach previous owner's services and file window");
                    DesktopProtocol.WriteTag(streams[0], DesktopProtocol.StartAgentTerminal);
                    ExpectPacket(streams[0], DesktopProtocol.TerminalReady);
                    Check(DesktopProtocol.ReadTerminalKey(streams[0]) == null && window.Terminal == terminals[0],
                        "a legacy request cannot borrow the newest viewer's terminal");
                    Check(host.RequestViewerTerminal(tags[0]), "the terminal shortcut follows the actual keyboard operator");
                    ExpectPacket(streams[0], DesktopProtocol.OpenViewerTerminal);
                }
                DesktopProtocol.WriteTag(stream, DesktopProtocol.StartSharedTerminal);
                ExpectPacket(stream, DesktopProtocol.TerminalReady);
                string code = DesktopProtocol.ReadTerminalKey(stream);
                terminals[i] = window.Terminal;
                Check(code != null && code == window.TerminalCode && terminalCodes.Add(code) &&
                    host.TerminalCount == i + 1 && terminals.Take(i + 1).All(t => t.CanRead),
                    "each desktop receives a distinct live terminal, including viewers sharing one IP");
            }
            window.TerminalFault.SetResult(true);
            ExpectPacket(streams[3], DesktopProtocol.TerminalEnded);
            Check(!terminals[3].CanRead && host.TerminalCount == 3, "an unexpected helper exit invalidates its grant");
            DesktopProtocol.WriteTag(streams[3], DesktopProtocol.StartSharedTerminal);
            ExpectPacket(streams[3], DesktopProtocol.TerminalReady);
            Check(DesktopProtocol.ReadTerminalKey(streams[3]) == window.TerminalCode &&
                terminalCodes.Add(window.TerminalCode) && window.Terminal.CanRead,
                "a failed listener can be restarted with a fresh credential");
            terminals[3] = window.Terminal;
            DesktopProtocol.WriteTag(streams[0], DesktopProtocol.StopAgentTerminal);
            DesktopProtocol.WriteTag(streams[0], DesktopProtocol.StartSharedTerminal);
            ExpectPacket(streams[0], DesktopProtocol.TerminalReady);
            Check(DesktopProtocol.ReadTerminalKey(streams[0]) == window.TerminalCode &&
                terminalCodes.Add(window.TerminalCode) && !terminals[0].CanRead &&
                terminals.Skip(1).All(t => t.CanRead) && host.TerminalCount == 4,
                "a lower-priority desktop can close and reopen only its own terminal");
            terminals[0] = window.Terminal;
            Check(!FileTransfer.IsPacket(DesktopProtocol.StartSharedTerminal) &&
                !FileTransfer.IsPacket(DesktopProtocol.TerminalEnded), "terminal tags must not alias file transfer tags");
            Check(DesktopCapture.Sources == sources + 1, "one capture and encoder serve four matching viewers");
            Refused("fifth viewer refused immediately");
            Check(Deliver(host, streams[0], new DesktopInput(InputKind.KeyUp, value: 65)) == tags[0] &&
                SendKey(host, streams[0]) == tags[0], "A can type while B, C and D are connected but idle");
            CheckPerformance(streams[0], 102);

            var down = new DesktopInput(InputKind.ButtonDown, 100, 100, 1);
            var up = new DesktopInput(InputKind.ButtonUp, 110, 110, 1);
            var move = new DesktopInput(InputKind.Move, 110, 110);
            Deliver(host, streams[0], down);
            tags[2] = Deliver(host, streams[2], new DesktopInput(InputKind.KeyDown, value: 66));
            Check(HostInput.Released == tags[0] && !host.IsTrustedInput(tags[0]),
                "C immediately preempts A, releases the drag and invalidates stale host clicks");
            Blocked(host, streams[1], move, tags[2], "B cannot interrupt C's keystroke");
            tags[3] = Deliver(host, streams[3], down);
            Check(HostInput.Released == tags[2] && !host.IsCurrentInput(tags[2]), "D preempts C and releases C's key");
            int quiet = HostShare.InputQuietMilliseconds + 60;
            Thread.Sleep(quiet);
            Blocked(host, streams[1], move, tags[3], "a held drag remains protected beyond the 200 ms idle interval");
            Check(Deliver(host, streams[3], up) == tags[3], "D can release the drag");
            Blocked(host, streams[1], new DesktopInput(InputKind.KeyDown, value: 17), tags[3],
                "recent activity protects D just after release");
            Check(!HostInput.Received.WaitOne(quiet), "conflicting input is never replayed after the idle interval");
            // D's priority window has expired. Neither a stale release nor the
            // rest of a suppressed shortcut should start a new turn.
            Blocked(host, streams[0], up, tags[3], "A's late button release cannot reclaim the pointer");
            Blocked(host, streams[2], new DesktopInput(InputKind.KeyDown, value: 66), tags[3],
                "interrupted auto-repeat stays suppressed even while D is idle");
            Blocked(host, streams[2], new DesktopInput(InputKind.KeyUp, value: 66), tags[3],
                "C's late key release never reclaims input");
            Blocked(host, streams[1], move, tags[3], "B cannot inject the rest of a suppressed shortcut");
            Blocked(host, streams[1], new DesktopInput(InputKind.ReleaseAll), tags[3],
                "B's reset clears only its own suppressed keys");
            Check(SendKey(host, streams[0]) == tags[0], "A can resume typing once D is idle");
            Check(host.IsServiceOwner(tags[3]) && !host.IsServiceOwner(tags[0]), "services still belong to D");
            tags[1] = SendKey(host, streams[1]);
            Check(tags.Distinct().Count() == 4 && SendKey(host, streams[3]) == tags[3],
                "all four viewers can input and the fifth attempted join leaves priority intact");
            Deliver(host, streams[3], down);
            Deliver(host, streams[3], new DesktopInput(InputKind.ReleaseAll));
            Check(SendKey(host, streams[0]) == tags[0], "D's reset allows another viewer to type immediately");
            DesktopProtocol.WriteInput(streams[2], new DesktopInput(InputKind.Viewport, 5, 4));
            var timer = Stopwatch.StartNew();
            DesktopFrame small;
            do { small = DesktopProtocol.ReadFrame(streams[2]); }
            while (small.Width != 5 && timer.ElapsedMilliseconds < 3000);
            Check(small.Width == 5 && small.Height == 4 && DesktopProtocol.ReadFrame(streams[3]).Width == 8,
                "one viewer's viewport cannot shrink another viewer's image");
            clients[1].Close();
            Role(streams[0], false, 3);
            Role(streams[2], false, 3);
            Role(streams[3], true, 3);
            Check(SpinWait.SpinUntil(() => !terminals[1].CanRead, 3000) && host.TerminalCount == 3 &&
                terminals[0].CanRead && terminals[2].CanRead && terminals[3].CanRead,
                "leaving the desktop revokes just that viewer's terminal");
            Check(Deliver(host, streams[3], down) == tags[3], "middle departure never changes control");
            clients[3].Close();
            Role(streams[0], false, 2);
            Role(streams[2], true, 2);
            Check(HostInput.Released == tags[3] && SendKey(host, streams[2]) == tags[2],
                "departing D releases the drag and C can type immediately");
            clients[2].Close();
            Role(streams[0], true, 1);
            Check(SpinWait.SpinUntil(() => !terminals[2].CanRead && !terminals[3].CanRead, 3000) &&
                host.TerminalCount == 1 && terminals[0].CanRead, "the first terminal survives all priority changes");
            Check(SendKey(host, streams[0]) == tags[0] && window.Files != null, "first viewer recovers control and files");
            Check(!window.Waiting.WaitOne(0), "host never showed waiting while another viewer remained");
            using (TcpClient replacement = Connect())
            using (SslStream legacy = ControlCode.OpenViewer(replacement.GetStream(), Code))
            {
                Check(DesktopProtocol.ReadDecision(legacy) && DesktopProtocol.ReadFrame(legacy).Width == 8,
                    "released slots admit an older client without unsolicited status packets");
                Role(streams[0], false, 2);
                clients[0].Close();
                Check(SpinWait.SpinUntil(() => Volatile.Read(ref window.Viewers) == 1, 3000) &&
                    DesktopProtocol.ReadFrame(legacy).Width == 8, "capture continues after first producer disconnects");
            }
            Check(window.Waiting.WaitOne(3000) && !terminals[0].CanRead && host.TerminalCount == 0,
                "last departure revokes all terminal access and rearms the reusable code");
        }
        finally
        {
            host.Stop("test complete");
            foreach (var stream in streams) if (stream != null) stream.Dispose();
            foreach (var client in clients) if (client != null) client.Close();
            Check(window.Ended.WaitOne(5000), "all multi-viewer workers exit");
        }
    }

    private static void SessionLifecycle()
    {
        HostWindow window = new HostWindow();
        HostShare host = new HostShare(window, new LanSubnet(), Code);
        host.Start();
        try
        {
            bool rejected = false;
            using (TcpClient client = Connect())
            {
                try { using (ControlCode.OpenViewer(client.GetStream(), "fixture-bad-code")) { } }
                catch (IOException) { rejected = true; }
                catch (AuthenticationException) { rejected = true; }
            }
            Check(rejected && window.Connected == 0 && HostInput.Closed.WaitOne(5000), "wrong code rejected");

            IntPtr oldTag = IntPtr.Zero;
            for (int i = 0; i < 2; i++)
            {
                using (TcpClient client = Connect())
                using (SslStream stream = ControlCode.OpenViewer(client.GetStream(), Code))
                {
                    Check(DesktopProtocol.ReadDecision(stream), "direct authentication decision");
                    Check(DesktopProtocol.ReadFrame(stream).Width == 8, "authorized desktop");
                    Check(DesktopProtocol.SupportsViewport(stream.RemoteCertificate), "viewport support advertised");
                    DesktopProtocol.WriteInput(stream, new DesktopInput(InputKind.Viewport, 6, 5));
                    DesktopFrame resized;
                    Stopwatch resizeWait = Stopwatch.StartNew();
                    do { resized = DesktopProtocol.ReadFrame(stream); }
                    while (resized.Width != 6 && resizeWait.ElapsedMilliseconds < 3000);
                    Check(resized.Width == 6 && resized.Height == 5, "capture honors viewer dimensions");
                    DesktopProtocol.WriteInput(stream, new DesktopInput(InputKind.KeyDown, value: 65));
                    Check(HostInput.Received.WaitOne(5000), "authorized input");
                    IntPtr clickTag = HostInput.LastMessageTag;
                    Check(host.IsCurrentInput(clickTag) && !host.IsCurrentInput(oldTag),
                        "only current desktop input can open the project picker");
                    Check(!host.RequestViewerTerminal(clickTag), "older viewer receives no terminal message");
                    Check(DesktopProtocol.SupportsTerminalShortcut(stream.RemoteCertificate), "host advertises the terminal shortcut");
                    DesktopProtocol.WriteTag(stream, DesktopProtocol.EnableTerminalShortcut);
                    DesktopProtocol.WriteInput(stream, new DesktopInput(InputKind.ButtonUp, 20, 30, 1));
                    Check(HostInput.Received.WaitOne(5000), "shortcut opt-in processed before click");
                    Check(!host.RequestViewerTerminal(oldTag), "local and previous-session input cannot trigger the prompt");
                    Check(host.RequestViewerTerminal(clickTag), "session's own click asks its viewer to open the terminal");
                    Stopwatch promptWait = Stopwatch.StartNew();
                    int packet;
                    while ((packet = DesktopProtocol.ReadTag(stream)) != DesktopProtocol.OpenViewerTerminal &&
                        promptWait.ElapsedMilliseconds < 3000) DesktopProtocol.ReadFrame(stream, packet);
                    Check(packet == DesktopProtocol.OpenViewerTerminal, "open prompt received over the authenticated desktop connection");
                    DesktopProtocol.WriteTag(stream, DesktopProtocol.StartAgentTerminal);
                    while ((packet = DesktopProtocol.ReadTag(stream)) != DesktopProtocol.TerminalReady)
                        DesktopProtocol.ReadFrame(stream, packet);
                    Check(DesktopProtocol.ReadTerminalKey(stream) == window.TerminalCode && window.Terminal.CanRead,
                        "session-bound terminal pairing");
                    Check(DesktopProtocol.SupportsClipboard(stream.RemoteCertificate), "clipboard capability advertised");
                    DesktopProtocol.WriteTag(stream, DesktopProtocol.StartClipboard);
                    while ((packet = DesktopProtocol.ReadTag(stream)) != DesktopProtocol.ClipboardReady)
                        DesktopProtocol.ReadFrame(stream, packet);
                    Check(DesktopProtocol.ReadTerminalKey(stream) == window.ClipboardCode && window.Clipboard.CanRead &&
                        window.TerminalCode != window.ClipboardCode, "clipboard has an independent desktop grant");
                    if (i != 0) DesktopProtocol.WriteTag(stream, DesktopProtocol.StopClipboard);
                    DesktopProtocol.WriteInput(stream, new DesktopInput(InputKind.Move, 40, 50));
                    Check(HostInput.Received.WaitOne(5000), "desktop input continues after the shortcut");
                    if (i != 0) Check(!window.Clipboard.CanRead && window.Terminal.CanRead, "stopping clipboard preserves terminal");
                    oldTag = clickTag;
                    if (i == 0)
                    {
                        CheckPerformance(stream, 45001);
                        CheckPointerStream(stream);
                    }
                    else
                    {
                        ExchangeFiles(host, window, stream);
                        HostDesktop.Unlocked = false;
                        host.CheckLocalState();
                    }
                }
                if (i == 0) Check(window.Waiting.WaitOne(5000) && !window.Terminal.CanRead && !window.Clipboard.CanRead,
                    "attached services stop before reusable code rearmed");
            }
            Check(window.Ended.WaitOne(5000), "lock stopped listener");
            Check(window.Requests == 0 && window.Connected == 2, "no second approval in reusable mode");
        }
        finally { host.Stop("test done"); HostDesktop.Unlocked = true; }
    }

    private static void CheckPerformance(SslStream stream, int id)
    {
        Check(DesktopProtocol.SupportsPerformance(stream.RemoteCertificate), "performance advertised");
        DesktopProtocol.WriteInput(stream, new DesktopInput(InputKind.RequestPerformance, id));
        int tag;
        var timeout = Stopwatch.StartNew();
        while ((tag = DesktopProtocol.ReadTag(stream)) != DesktopProtocol.PerformanceUpdate)
        {
            if (timeout.ElapsedMilliseconds > 5000) throw new TimeoutException("No performance response");
            DesktopProtocol.ReadFrame(stream, tag);
        }
        PerformanceSample sample = DesktopProtocol.ReadPerformance(stream);
        Check(sample.RequestId == id && sample.TotalMemory > 0 && sample.UptimeSeconds >= 0 &&
            sample.CpuPercent == -1 && sample.SendBytesPerSecond == -1, "per-session baseline over TLS");
        Check(!HostInput.Received.WaitOne(0), "performance request did not inject input");
    }

    private static void CheckPointerStream(SslStream stream)
    {
        Check(DesktopProtocol.SupportsPointer(stream.RemoteCertificate), "separate pointer advertised");
        DesktopProtocol.WriteTag(stream, DesktopProtocol.EnablePointer);
        DesktopFrame background = null;
        Stopwatch timeout = Stopwatch.StartNew();
        int tag;
        while ((tag = DesktopProtocol.ReadTag(stream)) != DesktopProtocol.PointerUpdate)
        {
            if (timeout.ElapsedMilliseconds > 5000) throw new TimeoutException("No pointer after opt-in");
            background = DesktopProtocol.ReadFrame(stream, tag);
        }
        Check(background != null, "pointer opt-in publishes a fresh background");
        using (var bytes = new MemoryStream(background.Jpeg))
        using (var image = new Bitmap(bytes))
            Check(image.GetPixel(0, 0).R > 240, "the clean background precedes the first pointer");
        DesktopPointer first = DesktopProtocol.ReadPointer(stream, null), previous = first;
        int moves = FrameClock.TargetFramesPerSecond;
        Stopwatch elapsed = Stopwatch.StartNew();
        for (int x = 1; x <= moves; x++)
        {
            Check(DesktopProtocol.ReadTag(stream) == DesktopProtocol.PointerUpdate, "movement without full JPEG");
            previous = DesktopProtocol.ReadPointer(stream, previous);
            Check(previous.X == x && previous.Shape == first.Shape, "ordered movement reuses shape");
        }
        Console.WriteLine("Loopback TLS pointer: {0:F1} updates/s, {1} moves, no extra JPEGs.",
            moves / elapsed.Elapsed.TotalSeconds, moves);
    }

    private static void ExchangeFiles(HostShare share, HostWindow window, SslStream stream)
    {
        Check(DesktopProtocol.SupportsFileTransfer(stream.RemoteCertificate), "host advertises file transfer");
        DesktopProtocol.WriteFileTransferHello(stream);
        Check(window.FilesReady.WaitOne(5000), "host activated file transfer");
        object writeGate = new object();
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        string fromViewer = Path.Combine(directory, "from-viewer.bin"), fromHost = Path.Combine(directory, "from-host.bin");
        string atViewer = Path.Combine(directory, "at-viewer.bin"), atHost = Path.Combine(directory, "at-host.bin");
        try
        {
            byte[] data = new byte[180700];
            new Random(42).NextBytes(data);
            File.WriteAllBytes(fromViewer, data);
            Array.Reverse(data);
            File.WriteAllBytes(fromHost, data);
            using (FileTransfer viewer = new FileTransfer(stream, writeGate, delegate { stream.Close(); }))
            {
                FileTransfer host = window.Files;
                viewer.Send(fromViewer);
                host.Send(fromHost);
                lock (writeGate) DesktopProtocol.WriteInput(stream, new DesktopInput(InputKind.Move, 2048, 4096));
                Check(HostInput.Received.WaitOne(5000), "the Host still handles pointer motion while a file is offered");
                share.SetLocalDialogOpen(true);
                lock (writeGate) DesktopProtocol.WriteInput(stream, new DesktopInput(InputKind.ButtonDown, 100, 150, 1));
                Check(HostInput.Received.WaitOne(5000) && share.IsTrustedInput(HostInput.LastMessageTag),
                    "control code viewer can operate Host pairing and configuration prompts");
                lock (writeGate) DesktopProtocol.WriteInput(stream, new DesktopInput(InputKind.ReleaseAll));
                Check(HostInput.Received.WaitOne(5000), "the release-only command remains available during a private prompt");
                share.SetLocalDialogOpen(false);
                lock (writeGate) DesktopProtocol.WriteInput(stream, new DesktopInput(InputKind.Move, 2048, 4096));
                Check(HostInput.Received.WaitOne(5000), "remote input resumed");
                Stopwatch elapsed = Stopwatch.StartNew();
                while ((!File.Exists(atViewer) || !File.Exists(atHost) || !viewer.CanSend || !host.CanSend) &&
                    elapsed.ElapsedMilliseconds < 15000)
                {
                    int tag = DesktopProtocol.ReadTag(stream);
                    if (FileTransfer.IsPacket(tag)) viewer.ReadPacket(tag);
                    else DesktopProtocol.ReadFrame(stream, tag);
                    FileOffer toViewer = viewer.IncomingOffer, toHost = host.IncomingOffer;
                    if (toViewer != null) viewer.Accept(toViewer.Id, atViewer);
                    if (toHost != null)
                    {
                        host.Accept(toHost.Id, atHost);
                        lock (writeGate) DesktopProtocol.WriteInput(stream, new DesktopInput(InputKind.ButtonDown, 100, 150, 1));
                        Check(HostInput.Received.WaitOne(5000), "remote clicks are delivered after accepting on the Host");
                    }
                }
                Check(viewer.CanSend && host.CanSend, "both peers received completion acknowledgement");
                Check(File.ReadAllBytes(atViewer).SequenceEqual(File.ReadAllBytes(fromHost)), "host to viewer exact bytes");
                Check(File.ReadAllBytes(atHost).SequenceEqual(File.ReadAllBytes(fromViewer)), "viewer to host exact bytes");
                lock (writeGate) DesktopProtocol.WriteInput(stream, new DesktopInput(InputKind.ButtonUp, 100, 150, 1));
                Check(HostInput.Received.WaitOne(5000), "desktop control continues after both transfers finish");
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    public static int Main(string[] args)
    {
        try
        {
            RateLimit();
            TestFrameHandoff();
            ActivityLifetime();
            if (Array.IndexOf(args, "--tcp") >= 0)
            {
                SessionLifecycle();
                MultiViewer();
                PresenceSession();
                AddressChange();
                HeartbeatSession();
                TemporaryGuest(DesktopProtocol.EnableHeartbeat);
                TemporaryGuest(DesktopProtocol.StartAgentTerminal);
                TemporaryGuest(DesktopProtocol.StartSharedTerminal);
                TemporaryGuest(DesktopProtocol.StartClipboard);
            }
            Console.WriteLine("Passed {0} host sharing checks.", checks);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Host check failed after {0} checks, {1} (0x{2:X8})",
                checks, ex.GetType().Name, ex.HResult);
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
