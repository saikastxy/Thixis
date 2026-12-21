using System;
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
using LanDesktop.Controller;
using LanDesktop.Direct;

// The optional TCP regression uses a loopback-only fixture. No OS screen or input is accessed.
namespace LanDesktop.Controller
{
    internal sealed class LanSubnet { public readonly uint Address = 0x7f000001; }
    internal static class Ipv4
    {
        public static byte[] Bytes(uint address) { return IPAddress.Loopback.GetAddressBytes(); }
        public static bool TryParse(string text, out uint address) { address = 0x7f000001u; return text == "127.0.0.1"; }
        public static string Format(uint address) { return "127.0.0.1"; }
        public static uint Read(IPAddress address) { return IPAddress.Loopback.Equals(address) ? 0x7f000001u : 0; }
    }
    internal sealed class NetworkSnapshot
    {
        public static NetworkSnapshot Read() { return new NetworkSnapshot(); }
        public bool CanConnect(uint target) { return target == 0x7f000001u; }
        public bool CanConnectVia(uint address, LanSubnet local) { return address == local.Address; }
    }
}

namespace LanDesktop.Direct
{
    internal static class LanDiscovery
    {
        public static IDisposable Listen(LanSubnet local) { return new MemoryStream(); }
    }
    internal sealed class HostWindow
    {
        public readonly AutoResetEvent Waiting = new AutoResetEvent(false);
        public readonly ManualResetEvent Ended = new ManualResetEvent(false);
        public readonly AutoResetEvent FilesReady = new AutoResetEvent(false);
        public FileTransfer Files;
        public IntPtr TransferWindowHandle { get { return IntPtr.Zero; } }
        public int Connected, Requests;
        public string TerminalCode, ClipboardCode;
        public MemoryStream Terminal, Clipboard;
        public IDisposable StartAttachedService(HostShare source, uint local, uint remote, string code, bool clip)
        {
            if (clip)
            {
                ClipboardCode = code;
                return Clipboard = new MemoryStream();
            }
            TerminalCode = code;
            return Terminal = new MemoryStream();
        }
        public void ShowRequest(HostShare source, string address) { Interlocked.Increment(ref Requests); }
        public void ShowConnected(HostShare source, string address) { Interlocked.Increment(ref Connected); }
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
        private bool clean;
        private int sample;
        private readonly PointerShape shape = new PointerShape(1, 1, 0, 0, new byte[] { 0, 0, 0, 255 });

        public DesktopPointer SamplePointer(IntPtr transferWindow)
        {
            HostDesktop.RequireAvailable();
            return new DesktopPointer(sample++ % 1920, 1, 1920, 1080, shape);
        }

        public bool Capture(MemoryStream jpeg, Size viewport, out int width, out int height, IntPtr transferWindow,
            bool slowLink, bool pointerLayer)
        {
            HostDesktop.RequireAvailable();
            width = viewport.IsEmpty ? 8 : Math.Min(8, viewport.Width);
            height = viewport.IsEmpty ? 8 : Math.Min(8, viewport.Height);
            if (clean) return false;
            clean = pointerLayer;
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
        public static IntPtr LastMessageTag;
        public static readonly AutoResetEvent Received = new AutoResetEvent(false);
        public static readonly AutoResetEvent Closed = new AutoResetEvent(false);
        public static readonly AutoResetEvent Ignored = new AutoResetEvent(false);
        private volatile bool paused;
        public void SetPaused(bool value) { paused = value; }
        public void Apply(DesktopInput value)
        {
            LastMessageTag = MessageTag;
            (paused && value.Kind != InputKind.ReleaseAll ? Ignored : Received).Set();
        }
        public void Close() { Closed.Set(); }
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
            failures.Record(1, i);
        }
        Check(!failures.CanTry(1, 60000) && failures.CanTry(2, 60000), "per-source throttle");
        Check(failures.CanTry(1, 60001), "rolling timeout");
        for (uint i = 2; i <= 27; i++) failures.Record(i, 60001);
        Check(!failures.CanTry(31, 60001), "global bound across sources");
        Check(failures.CanTry(1, 120001), "global recovery");
    }

    private static void TestFrameHandoff()
    {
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
        latest.PublishPerformance(new PerformanceSample { RequestId = 3 });
        latest.Stop();
        Check(!latest.RequestTerminal() && latest.Take(ref sending, out sample) == DesktopOutput.Stopped && sample == null,
            "closed session discards shortcuts and samples");
    }

    private static TcpClient Connect()
    {
        TcpClient client = new TcpClient();
        try
        {
            client.ReceiveTimeout = client.SendTimeout = 5000;
            client.Connect(IPAddress.Loopback, DesktopProtocol.Port);
            return client;
        }
        catch { client.Close(); throw; }
    }

    private static void TemporaryGuest(byte request)
    {
        var window = new HostWindow();
        var host = new HostShare(window, new LanSubnet(), null);
        host.Start();
        try
        {
            using (var client = Connect())
            using (var tls = DesktopProtocol.OpenViewer(client.GetStream(), host.Invitation))
            {
                Check(SpinWait.SpinUntil(() => Volatile.Read(ref window.Requests) == 1, 5000) && host.Answer(true) &&
                    DesktopProtocol.ReadDecision(tls), "temporary invite still needs initial approval");
                CheckPerformance(tls, 31);
                DesktopProtocol.WriteInput(tls, new DesktopInput(InputKind.Move, 10, 10));
                Check(HostInput.Received.WaitOne(5000) && host.IsCurrentInput(HostInput.LastMessageTag) &&
                    !host.IsTrustedInput(HostInput.LastMessageTag), "guest cannot manage projects");
                host.SetLocalDialogOpen(true);
                DesktopProtocol.WriteInput(tls, new DesktopInput(InputKind.ButtonDown, 12, 16, 1));
                Check(HostInput.Ignored.WaitOne(5000), "guest cannot approve a private dialog");
                DesktopProtocol.WriteTag(tls, request);
                Check(window.Ended.WaitOne(5000) && window.Terminal == null && window.Clipboard == null,
                    "guest cannot request attached services");
            }
        }
        finally { host.Stop("test complete"); }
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
                    using (TcpClient busy = Connect())
                    {
                        try { Check(busy.GetStream().ReadByte() == -1, "second viewer refused"); }
                        catch (IOException) { checks++; }
                    }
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
            if (Array.IndexOf(args, "--tcp") >= 0)
            {
                SessionLifecycle();
                TemporaryGuest(DesktopProtocol.StartAgentTerminal);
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
