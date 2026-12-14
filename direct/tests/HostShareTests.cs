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
        public bool Capture(MemoryStream jpeg, Size viewport, out int width, out int height, IntPtr transferWindow,
            bool slowLink)
        {
            HostDesktop.RequireAvailable();
            width = viewport.IsEmpty ? 8 : Math.Min(8, viewport.Width);
            height = viewport.IsEmpty ? 8 : Math.Min(8, viewport.Height);
            jpeg.SetLength(0);
            using (Bitmap image = new Bitmap(width, height))
                image.Save(jpeg, ImageFormat.Jpeg);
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
        capture.Width = 1;
        latest.Publish(ref capture);
        capture.Width = 2;
        latest.Publish(ref capture);
        Check(latest.Take(ref sending) == DesktopOutput.Frame && sending.Width == 2, "send newest completed frame");
        for (int i = 3; i <= 30; i++)
        {
            capture.Width = i;
            latest.Publish(ref capture);
        }
        Check(sending.Width == 2, "slow network writer retains exclusive frame ownership");
        Check(latest.RequestTerminal() && latest.RequestTerminal(), "queue the viewer shortcut without blocking the UI");
        Check(latest.Take(ref sending) == DesktopOutput.OpenTerminal && sending.Width == 2, "shortcut precedes pending frame");
        Check(latest.Take(ref sending) == DesktopOutput.Frame && sending.Width == 30, "one prompt, newest frame preserved");
        latest.RequestTerminal();
        Check(latest.Take(ref sending) == DesktopOutput.OpenTerminal, "a static desktop delivers the shortcut");
        latest.Stop();
        Check(!latest.RequestTerminal() && latest.Take(ref sending) == DesktopOutput.Stopped, "closed session discards shortcuts");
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
                    DesktopProtocol.WriteInput(stream, new DesktopInput(InputKind.Move, 40, 50));
                    Check(HostInput.Received.WaitOne(5000), "desktop input continues after the shortcut");
                    oldTag = clickTag;
                    using (TcpClient busy = Connect())
                    {
                        try { Check(busy.GetStream().ReadByte() == -1, "second viewer refused"); }
                        catch (IOException) { checks++; }
                    }
                    if (i == 1)
                    {
                        ExchangeFiles(host, window, stream);
                        HostDesktop.Unlocked = false;
                        host.CheckLocalState();
                    }
                }
                if (i == 0) Check(window.Waiting.WaitOne(5000), "reusable code rearmed");
            }
            Check(window.Ended.WaitOne(5000), "lock stopped listener");
            Check(window.Requests == 0 && window.Connected == 2, "no second approval in reusable mode");
        }
        finally { host.Stop("test done"); HostDesktop.Unlocked = true; }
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
                Check(HostInput.Ignored.WaitOne(5000), "an independent Host pairing or configuration prompt still pauses input");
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
            if (Array.IndexOf(args, "--tcp") >= 0) SessionLifecycle();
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
