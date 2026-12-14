using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using LanDesktop.Direct;

internal static class ProtocolTests
{
    private static int count;
    private static bool testTcp;

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
        count++;
    }

    private static void Expect<T>(Action action, string name) where T : Exception
    {
        try { action(); }
        catch (T) { count++; return; }
        throw new Exception("Expected rejection: " + name);
    }

    private static byte[] Jpeg()
    {
        using (Bitmap image = new Bitmap(37, 29))
        using (MemoryStream buffer = new MemoryStream())
        {
            image.SetPixel(1, 1, Color.Red);
            image.Save(buffer, ImageFormat.Jpeg);
            return buffer.ToArray();
        }
    }

    private static void CheckPackets(byte[] jpeg)
    {
        using (MemoryStream wire = new MemoryStream())
        {
            DesktopProtocol.WriteFrame(wire, 37, 29, jpeg);
            byte[] encoded = wire.ToArray();
            wire.Position = 0;
            DesktopFrame frame = DesktopProtocol.ReadFrame(wire);
            Check(frame.Width == 37 && frame.Height == 29 && frame.Jpeg.Length == jpeg.Length, "JPEG identity");
            byte[] reusable = new byte[jpeg.Length * 2];
            Array.Copy(jpeg, reusable, jpeg.Length);
            wire.SetLength(0);
            DesktopProtocol.WriteFrame(wire, 37, 29, reusable, jpeg.Length);
            Check(wire.Length == encoded.Length, "unused capture buffer capacity is not transmitted");
            wire.Position = 0;
            Check(DesktopProtocol.ReadFrame(wire).Jpeg.Length == jpeg.Length, "frame from reusable capture buffer");
            Expect<InvalidDataException>(() => DesktopProtocol.WriteFrame(Stream.Null, 37, 29, reusable, jpeg.Length - 1),
                "JPEG ending outside captured bytes");
            Expect<InvalidDataException>(() => DesktopProtocol.WriteFrame(Stream.Null, 37, 29, reusable, reusable.Length + 1),
                "length outside capture buffer");
            encoded[2] = 12;
            Expect<InvalidDataException>(() => DesktopProtocol.ReadFrame(new MemoryStream(encoded)), "JPEG allocation dimensions");
            encoded[2] = 37;
            encoded[encoded.Length - 1] = 0;
            Expect<InvalidDataException>(() => DesktopProtocol.ReadFrame(new MemoryStream(encoded)), "incomplete JPEG");
        }
        foreach (byte[] header in new[] {
            new byte[] { 70, 0, 0, 0, 1, 0, 0, 0, 4 },
            new byte[] { 70, 32, 1, 0, 1, 0, 0, 0, 4 },
            new byte[] { 70, 32, 0, 32, 0, 0, 0, 0, 4 },
            new byte[] { 70, 0, 1, 0, 1, 0, 128, 0, 1 },
            new byte[] { 70, 0, 1, 0, 1, 255, 255, 255, 255 },
            new byte[] { 0, 0, 1, 0, 1, 0, 0, 0, 4 } })
            Expect<InvalidDataException>(() => DesktopProtocol.ReadFrame(new MemoryStream(header)), "invalid frame header");
        Expect<EndOfStreamException>(() => DesktopProtocol.ReadFrame(new MemoryStream(new byte[3])), "truncated header");
        Expect<EndOfStreamException>(() => DesktopProtocol.ReadFrame(new MemoryStream(
            new byte[] { 70, 0, 1, 0, 1, 0, 0, 0, 4, 1 })), "truncated body");
        foreach (DesktopInput message in new[] {
            new DesktopInput(InputKind.Move, 65535, 0), new DesktopInput(InputKind.ButtonDown, 255, 65535, 1),
            new DesktopInput(InputKind.ButtonUp, 31768, 65534, 3), new DesktopInput(InputKind.Wheel, 37, 29, -120),
            new DesktopInput(InputKind.KeyDown, value: 254), new DesktopInput(InputKind.KeyUp, value: 1),
            new DesktopInput(InputKind.ReleaseAll), new DesktopInput(InputKind.Viewport, 1280, 720) })
        {
            using (MemoryStream wire = new MemoryStream())
            {
                DesktopProtocol.WriteInput(wire, message);
                wire.Position = 0;
                DesktopInput received = DesktopProtocol.ReadInput(wire);
                Check(received.Kind == message.Kind && received.X == message.X && received.Y == message.Y &&
                    received.Value == message.Value, "input round-trip");
            }
        }
        foreach (DesktopInput message in new[] { new DesktopInput((InputKind)255), new DesktopInput(InputKind.Move, -1),
            new DesktopInput(InputKind.KeyDown, value: 255), new DesktopInput(InputKind.ReleaseAll, value: 4),
            new DesktopInput(InputKind.Wheel, value: 65537), new DesktopInput(InputKind.ButtonDown, value: 4),
            new DesktopInput(InputKind.Viewport, 0, 720),
            new DesktopInput(InputKind.Viewport, 1920, DesktopProtocol.MaxDimension + 1) })
            Expect<InvalidDataException>(() => DesktopProtocol.WriteInput(Stream.Null, message), "invalid input");
        Expect<InvalidDataException>(() => DesktopProtocol.ReadInput(new MemoryStream(new byte[7])), "unknown input");
        Expect<EndOfStreamException>(() => DesktopProtocol.ReadInput(new MemoryStream(new byte[6])), "truncated input");
        Expect<InvalidDataException>(() => DesktopProtocol.ReadDecision(new MemoryStream(new byte[1])), "invalid decision");
    }

    private static void Configure(TcpClient socket)
    {
        socket.ReceiveTimeout = 5000;
        socket.SendTimeout = 5000;
    }

    private static void Exchange(X509Certificate2 certificate, string serverCode, string viewerCode,
        Action<SslStream> host, Action<SslStream> viewer, out Exception hostError, out Exception viewerError)
    {
        if (testTcp)
        {
            TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(1);
            try
            {
                RunPeers(certificate, serverCode, viewerCode, host, viewer, delegate {
                    TcpClient socket = listener.AcceptTcpClient();
                    Configure(socket);
                    return socket.GetStream();
                }, delegate {
                    TcpClient socket = new TcpClient();
                    try
                    {
                        socket.Connect((IPEndPoint)listener.LocalEndpoint);
                        Configure(socket);
                        return socket.GetStream();
                    }
                    catch { socket.Close(); throw; }
                }, out hostError, out viewerError);
            }
            finally { listener.Stop(); }
            return;
        }
        using (BlockingCollection<byte[]> toHost = new BlockingCollection<byte[]>())
        using (BlockingCollection<byte[]> toViewer = new BlockingCollection<byte[]>())
            RunPeers(certificate, serverCode, viewerCode, host, viewer,
                () => new TestPipe(toHost, toViewer), () => new TestPipe(toViewer, toHost),
                out hostError, out viewerError);
    }

    // Run Schannel end to end during an offline build without opening an OS listener.
    internal sealed class TestPipe : Stream
    {
        private readonly BlockingCollection<byte[]> input, output;
        private readonly int timeoutMs;
        private byte[] current;
        private int offset;

        public TestPipe(BlockingCollection<byte[]> input, BlockingCollection<byte[]> output, int timeoutMs = 5000)
        {
            this.input = input;
            this.output = output;
            this.timeoutMs = timeoutMs;
        }

        public override int Read(byte[] buffer, int start, int size)
        {
            if (size == 0) return 0;
            if (current == null || offset == current.Length)
            {
                if (!input.TryTake(out current, timeoutMs))
                {
                    if (input.IsCompleted) return 0;
                    throw new IOException("TLS test timed out.");
                }
                offset = 0;
            }
            int amount = Math.Min(size, current.Length - offset);
            Buffer.BlockCopy(current, offset, buffer, start, amount);
            offset += amount;
            return amount;
        }

        public override void Write(byte[] buffer, int start, int size)
        {
            if (size == 0) return;
            byte[] copy = new byte[size];
            Buffer.BlockCopy(buffer, start, copy, 0, size);
            output.Add(copy);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) output.CompleteAdding();
            base.Dispose(disposing);
        }
        public override bool CanRead { get { return true; } }
        public override bool CanWrite { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override long Seek(long value, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Flush() { }
    }

    private static void RunPeers(X509Certificate2 certificate, string serverCode, string viewerCode,
        Action<SslStream> host, Action<SslStream> viewer, Func<Stream> accept, Func<Stream> connect,
        out Exception hostError, out Exception viewerError)
    {
        Exception serverFailure = null;
        Thread server = new Thread(delegate() {
            try
            {
                using (Stream transport = accept())
                using (SslStream stream = DesktopProtocol.OpenHost(transport, certificate, serverCode))
                    host(stream);
            }
            catch (Exception e) { serverFailure = e; }
        });
        server.IsBackground = true;
        server.Start();
        viewerError = null;
        try
        {
            using (Stream transport = connect())
            using (SslStream stream = DesktopProtocol.OpenViewer(transport, viewerCode))
                viewer(stream);
        }
        catch (Exception e) { viewerError = e; }
        Check(server.Join(10000), "TLS test peer completed");
        hostError = serverFailure;
    }

    private static void CheckPairing(byte[] jpeg)
    {
        using (X509Certificate2 certificate = DesktopProtocol.CreateCertificate())
        {
            string code = DesktopProtocol.PairingCode(certificate);
            Check(DesktopProtocol.SupportsFileTransfer(certificate), "new host advertises file transfers");
            Check(DesktopProtocol.SupportsAgentFiles(certificate), "agent file capability is separate from manual offers");
            Check(DesktopProtocol.SupportsTerminalShortcut(certificate), "new host advertises the viewer terminal shortcut");
            using (RSA key = new RSACng(2048))
            {
                CertificateRequest legacy = new CertificateRequest("CN=LanDesktop", key,
                    HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using (X509Certificate2 original = legacy.CreateSelfSigned(
                    DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1)))
                    Check(!DesktopProtocol.SupportsFileTransfer(original) && !DesktopProtocol.SupportsViewport(original) &&
                        !DesktopProtocol.SupportsTerminalShortcut(original) && !DesktopProtocol.SupportsAgentFiles(original),
                        "older hosts use the desktop-only stream");
            }
            string normalized = DesktopProtocol.NormalizeCode(code);
            Check(normalized.Length == 48 && DesktopProtocol.NormalizeCode(code.ToLowerInvariant().Replace('-', ' ')) ==
                normalized, "normalize invitation");
            string another = DesktopProtocol.NormalizeCode(DesktopProtocol.PairingCode(certificate));
            Check(another.Substring(0, 32) == normalized.Substring(0, 32) && another != normalized, "new independent secret");
            foreach (string invalid in new[] { "", normalized.Substring(0, 32), normalized + "1",
                normalized.Substring(1) + "Ａ", normalized.Substring(1) + "G" })
                Expect<ArgumentException>(() => DesktopProtocol.NormalizeCode(invalid), "invalid invitation");

            Exception hostError, viewerError;
            Exchange(certificate, code, normalized, delegate(SslStream stream) {
                DesktopProtocol.WriteDecision(stream, true);
                DesktopProtocol.WriteFrame(stream, 37, 29, jpeg);
                DesktopInput key = DesktopProtocol.ReadInput(stream);
                if (key.Kind != InputKind.KeyDown || key.Value != 65) throw new Exception("TLS keyboard packet");
            }, delegate(SslStream stream) {
                if (stream.SslProtocol != SslProtocols.Tls12 || !DesktopProtocol.ReadDecision(stream) ||
                    DesktopProtocol.ReadFrame(stream).Width != 37) throw new Exception("TLS screen packet");
                DesktopProtocol.WriteInput(stream, new DesktopInput(InputKind.KeyDown, value: 65));
            }, out hostError, out viewerError);
            Check(hostError == null && viewerError == null, "valid TLS session: " + hostError + " " + viewerError);

            Exchange(certificate, code, normalized, delegate(SslStream stream) {
                DesktopProtocol.WriteDecision(stream, true);
                if (DesktopProtocol.ReadTag(stream) != DesktopProtocol.EnableFileTransfer)
                    throw new Exception("missing file transfer hello");
            }, delegate(SslStream stream) {
                if (!DesktopProtocol.ReadDecision(stream) || !DesktopProtocol.SupportsFileTransfer(stream.RemoteCertificate) ||
                    !DesktopProtocol.SupportsAgentFiles(stream.RemoteCertificate))
                    throw new Exception("missing authenticated capability");
                DesktopProtocol.WriteFileTransferHello(stream);
            }, out hostError, out viewerError);
            Check(hostError == null && viewerError == null, "file capability over paired TLS");

            Exchange(certificate, code, code, stream => DesktopProtocol.WriteDecision(stream, false),
                stream => { if (DesktopProtocol.ReadDecision(stream)) throw new Exception("consent bypass"); },
                out hostError, out viewerError);
            Check(hostError == null && viewerError == null, "declined session");

            string differentPin = (normalized[0] == '0' ? "1" : "0") + normalized.Substring(1);
            bool offered = false;
            Action<SslStream> offer = delegate(SslStream stream) { offered = true; DesktopProtocol.WriteDecision(stream, true); };
            Action<SslStream> awaitDecision = delegate(SslStream stream) { DesktopProtocol.ReadDecision(stream); };
            Exchange(certificate, code, differentPin, offer, awaitDecision, out hostError, out viewerError);
            Check(!offered && hostError != null && viewerError is AuthenticationException, "identity pin mismatch");
            Exchange(certificate, code, another, offer, awaitDecision, out hostError, out viewerError);
            Check(!offered && hostError is AuthenticationException && viewerError != null, "secret mismatch before consent");
        }
    }

    public static void Main(string[] args)
    {
        testTcp = Array.IndexOf(args, "--tcp") >= 0;
        byte[] jpeg = Jpeg();
        CheckPackets(jpeg);
        CheckPairing(jpeg);
        Console.WriteLine("Passed {0} direct desktop protocol checks.", count);
    }
}
