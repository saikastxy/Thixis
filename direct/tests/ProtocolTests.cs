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
        using (var wire = new MemoryStream())
        {
            var basis = new DesktopFrame(37, 29, jpeg);
            byte[] overlap = { 0, 0, 64, 0, 0, 42, 0, 0, 23 };
            Expect<InvalidDataException>(() => DesktopProtocol.ReadFrame(new MemoryStream(overlap),
                DesktopProtocol.FrameDelta, basis), "overlapping JPEG delta ranges");
            Expect<InvalidDataException>(() => DesktopProtocol.ReadFrame(new MemoryStream(overlap),
                DesktopProtocol.FrameDelta), "no delta before a negotiated base frame");
            byte[] large = { 0x80, 0, 1, 0, 0, 0, 0, 0, 0 };
            Expect<InvalidDataException>(() => DesktopProtocol.ReadFrame(new MemoryStream(large),
                DesktopProtocol.FrameDelta, basis), "oversized reconstructed frame");
            byte[] pastBase = { 1, 0, 0, 1, 0, 0, 0, 0, 0 };
            Expect<InvalidDataException>(() => DesktopProtocol.ReadFrame(new MemoryStream(pastBase),
                DesktopProtocol.FrameDelta, basis), "delta exceeds base JPEG");
            wire.Write(new byte[] { 0, 0, 4, 0, 0, 2, 0, 0, 1 }, 0, 9);
            wire.Position = 0;
            Expect<EndOfStreamException>(() => DesktopProtocol.ReadFrame(wire, DesktopProtocol.FrameDelta, basis),
                "truncated delta body");
            wire.WriteByte(0);
            wire.Position = 0;
            Expect<InvalidDataException>(() => DesktopProtocol.ReadFrame(wire, DesktopProtocol.FrameDelta, basis),
                "validate the complete reconstructed JPEG");
        }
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
            new DesktopInput(InputKind.ReleaseAll), new DesktopInput(InputKind.Viewport, 1280, 720),
            new DesktopInput(InputKind.RequestPerformance, 1), new DesktopInput(InputKind.RequestPerformance, 65535) })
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
            new DesktopInput(InputKind.RequestPerformance, 0), new DesktopInput(InputKind.RequestPerformance, 65536),
            new DesktopInput(InputKind.RequestPerformance, 1, 1), new DesktopInput(InputKind.RequestPerformance, 1, 0, 1),
            new DesktopInput(InputKind.Viewport, 0, 720),
            new DesktopInput(InputKind.Viewport, 1920, DesktopProtocol.MaxDimension + 1) })
            Expect<InvalidDataException>(() => DesktopProtocol.WriteInput(Stream.Null, message), "invalid input");
        Expect<InvalidDataException>(() => DesktopProtocol.ReadInput(new MemoryStream(new byte[7])), "unknown input");
        Expect<EndOfStreamException>(() => DesktopProtocol.ReadInput(new MemoryStream(new byte[6])), "truncated input");
        Expect<InvalidDataException>(() => DesktopProtocol.ReadDecision(new MemoryStream(new byte[1])), "invalid decision");
    }

    private static void CheckControlStatus()
    {
        Check(DesktopProtocol.MaxViewers == 4, "four desktop slots");
        bool owner;
        int count;
        using (var wire = new MemoryStream())
        {
            DesktopProtocol.WriteControlStatus(wire, false, 4);
            DesktopProtocol.WriteControlStatus(wire, true, 1);
            wire.Position = 0;
            Check(DesktopProtocol.ReadTag(wire) == DesktopProtocol.ControlStatus, "control status tag");
            DesktopProtocol.ReadControlStatus(wire, out owner, out count);
            Check(!owner && count == 4 && DesktopProtocol.ReadTag(wire) == DesktopProtocol.ControlStatus,
                "lower-priority viewer in a full room");
            DesktopProtocol.ReadControlStatus(wire, out owner, out count);
            Check(owner && count == 1 && wire.Position == wire.Length, "control restored");
        }
        foreach (int invalid in new[] { 0, 5, 257 })
            Expect<InvalidDataException>(() => DesktopProtocol.WriteControlStatus(Stream.Null, true, invalid),
                "invalid outgoing count");
        foreach (var bytes in new[] { new byte[] { 2, 1 }, new byte[] { 0, 0 }, new byte[] { 1, 5 } })
            Expect<InvalidDataException>(() => DesktopProtocol.ReadControlStatus(new MemoryStream(bytes), out owner, out count),
                "invalid control status");
        Expect<EndOfStreamException>(() => DesktopProtocol.ReadControlStatus(new MemoryStream(new byte[1]), out owner, out count),
            "incomplete control status");
    }

    private static void CheckPresence()
    {
        using (var wire = new MemoryStream())
        {
            var snapshot = new DesktopPresence(11, 9, 10, 2, new[] { "host only", null, null, null });
            DesktopProtocol.WritePresence(wire, snapshot);
            Check(wire.Length == 5, "presence does not disclose network addresses");
            DesktopProtocol.WriteInput(wire, new DesktopInput(InputKind.KeyDown, value: 65), true);
            DesktopProtocol.WriteInput(wire, new DesktopInput(InputKind.Move, 15, 24));
            wire.Position = 0;
            Check(DesktopProtocol.ReadTag(wire) == DesktopProtocol.PresenceUpdate, "presence tag");
            var state = DesktopProtocol.ReadPresence(wire);
            Check(state.Connected == 11 && state.Manual == 9 && state.Agents == 10 && state.Active == 11 &&
                state.Self == 2 && state.Addresses == null, "manual, agent and simultaneous activity with an empty slot");
            Check(DesktopProtocol.ReadTag(wire) == DesktopProtocol.AgentInput &&
                DesktopProtocol.ReadInput(wire).Value == 65 && DesktopProtocol.ReadInput(wire).X == 15 &&
                wire.Position == wire.Length, "agent prefix applies to exactly one input");
        }
        foreach (var bytes in new[] {
            new byte[] { 0, 0, 0, 0 }, new byte[] { 17, 0, 0, 1 }, new byte[] { 1, 2, 0, 1 },
            new byte[] { 3, 1, 4, 1 }, new byte[] { 3, 0, 0, 3 }, new byte[] { 1, 0, 0, 2 },
            new byte[] { 1, 0, 0, 0 } })
        {
            Expect<InvalidDataException>(() => DesktopProtocol.ReadPresence(new MemoryStream(bytes)), "invalid presence masks");
            var invalid = new DesktopPresence(bytes[0], bytes[1], bytes[2], bytes[3]);
            Expect<InvalidDataException>(() => DesktopProtocol.WritePresence(Stream.Null, invalid), "invalid outgoing masks");
        }
        Expect<EndOfStreamException>(() => DesktopProtocol.ReadPresence(new MemoryStream(new byte[3])), "truncated presence");
        Expect<InvalidDataException>(() => DesktopProtocol.WriteInput(Stream.Null,
            new DesktopInput(InputKind.Viewport, 12, 10), true), "agent prefix only for keyboard or pointer input");
    }

    private static DesktopPointer ReadPointer(Stream wire, DesktopPointer previous)
    {
        Check(DesktopProtocol.ReadTag(wire) == DesktopProtocol.PointerUpdate, "pointer tag");
        return DesktopProtocol.ReadPointer(wire, previous);
    }

    private static void CheckPointers()
    {
        var shape = new PointerShape(2, 1, 1, 0, new byte[] { 3, 9, 21, 42, 255, 255, 255, 0 });
        var first = new DesktopPointer(65534, 0, 65535, 1, shape);
        var moved = new DesktopPointer(0, 0, 65535, 1, shape);
        var hidden = new DesktopPointer(0, 0, 65535, 1, null);
        Check(moved.Matches(new DesktopPointer(0, 0, 65535, 1, shape)) && !moved.Matches(first) &&
            !moved.Matches(hidden) && !moved.Matches(new DesktopPointer(0, 0, 640, 480, shape)),
            "skip identical samples but report movement, hiding and resizing");
        using (var wire = new MemoryStream())
        {
            DesktopProtocol.WritePointer(wire, first, null);
            byte[] full = wire.ToArray();
            DesktopProtocol.WritePointer(wire, moved, first);
            Check(wire.Length == full.Length + 10, "movement sends only native coordinates and dimensions");
            DesktopProtocol.WritePointer(wire, hidden, moved);
            DesktopProtocol.WritePointer(wire, moved, hidden);
            wire.Position = 0;
            DesktopPointer received = ReadPointer(wire, null);
            Check(received.ScreenWidth == 65535 && received.ScreenHeight == 1 && received.X == 65534 &&
                received.Y == 0 && received.Shape.Width == 2 && received.Shape.Height == 1 &&
                received.Shape.HotX == 1 && received.Shape.HotY == 0 &&
                System.Linq.Enumerable.SequenceEqual(received.Shape.Pixels, shape.Pixels),
                "native edge, hotspot, alpha and XOR pixels survive transmission");
            DesktopPointer next = ReadPointer(wire, received);
            Check(next.X == 0 && next.Shape == received.Shape, "movement reuses the last decoded shape");
            DesktopPointer cleared = ReadPointer(wire, next);
            Check(cleared.Shape == null && ReadPointer(wire, cleared).Shape != null && wire.Position == wire.Length,
                "hiding clears the shape and showing restores it");
            wire.Position = full.Length;
            Expect<InvalidDataException>(() => ReadPointer(wire, null), "movement before first shape");
            wire.Position = full.Length;
            Expect<InvalidDataException>(() => ReadPointer(wire, cleared), "movement after hiding");
            Expect<EndOfStreamException>(() => ReadPointer(new MemoryStream(full, 0, full.Length - 1), null),
                "truncated pointer pixels");
            // Corrupt the flag, X, screen height, shape width and hotspot independently.
            foreach (int offset in new[] { 1, 3, 9, 10, 15 })
            {
                byte[] packet = (byte[])full.Clone();
                packet[offset] = (byte)(offset == 9 ? 0 : 255);
                Expect<InvalidDataException>(() => ReadPointer(new MemoryStream(packet), null), "pointer header " + offset);
            }
        }
        Expect<InvalidDataException>(() => DesktopProtocol.WritePointer(Stream.Null,
            new DesktopPointer(1, 0, 1, 1, shape), null), "out-of-screen pointer");
        Expect<InvalidDataException>(() => DesktopProtocol.WritePointer(Stream.Null,
            new DesktopPointer(0, 0, 1, 1, new PointerShape(1, 1, 0, 0, new byte[3])), null), "short BGRA buffer");
    }

    private static void CheckPerformance()
    {
        var sample = new PerformanceSample {
            RequestId = 1, CpuPercent = 100, TotalMemory = 32L << 30, AvailableMemory = 7L << 30,
            TotalDisk = 4L << 40, FreeDisk = 1L << 40, ReceiveBytesPerSecond = 5000000000,
            SendBytesPerSecond = 0, UptimeSeconds = 1234567
        };
        using (var wire = new MemoryStream())
        {
            DesktopProtocol.WritePerformance(wire, sample);
            byte[] full = wire.ToArray();
            Check(full.Length == 61 && full[2] == 1 && full[7] == 8 && full[60] == 0, "base packet and byte order");
            DesktopProtocol.WritePerformance(wire, new PerformanceSample { RequestId = 65535 });
            wire.Position = 0;
            Check(DesktopProtocol.ReadTag(wire) == DesktopProtocol.PerformanceUpdate, "performance tag");
            PerformanceSample read = DesktopProtocol.ReadPerformance(wire);
            Check(read.RequestId == sample.RequestId && read.CpuPercent == sample.CpuPercent &&
                read.TotalMemory == sample.TotalMemory && read.AvailableMemory == sample.AvailableMemory &&
                read.TotalDisk == sample.TotalDisk && read.FreeDisk == sample.FreeDisk &&
                read.ReceiveBytesPerSecond == sample.ReceiveBytesPerSecond && read.SendBytesPerSecond == 0 &&
                read.UptimeSeconds == sample.UptimeSeconds && read.Gpus.Length == 0, "64-bit performance counters and idle link");
            Check(DesktopProtocol.ReadTag(wire) == DesktopProtocol.PerformanceUpdate, "next sample boundary");
            read = DesktopProtocol.ReadPerformance(wire);
            Check(read.RequestId == 65535 && read.CpuPercent == -1 && read.TotalMemory == -1 &&
                read.AvailableMemory == -1 && read.TotalDisk == -1 && read.FreeDisk == -1 &&
                read.ReceiveBytesPerSecond == -1 && read.SendBytesPerSecond == -1 && read.UptimeSeconds == -1 &&
                wire.Position == wire.Length, "unavailable counters stay distinct from zero");
            Expect<EndOfStreamException>(() => DesktopProtocol.ReadPerformance(new MemoryStream(full, 1, full.Length - 2)),
                "truncated sample");
            // Zero ID, invalid CPU, free capacity above total, negative rates and uptime.
            foreach (int offset in new[] { 2, 3, 12, 28, 36, 44, 52 })
            {
                byte[] packet = (byte[])full.Clone();
                packet[offset] ^= (byte)(offset < 36 ? 1 : 128);
                Expect<InvalidDataException>(() => DesktopProtocol.ReadPerformance(new MemoryStream(packet, 1, packet.Length - 1)),
                    "invalid performance field " + offset);
            }
        }
        Expect<InvalidDataException>(() => DesktopProtocol.WritePerformance(Stream.Null,
            new PerformanceSample { RequestId = 1, TotalMemory = 1024 }), "partially missing capacity");
    }

    private static void CheckGpus()
    {
        var first = new GpuSample { Name = "GPU A", Percent = 100, DedicatedUsed = 9L << 30, DedicatedTotal = 8L << 30 };
        var second = new GpuSample { Name = new string('显', 64), DedicatedTotal = 0, SharedUsed = 5L << 30 };
        var sample = new PerformanceSample { RequestId = 1, Gpus = new[] { first, second } };
        using (var wire = new MemoryStream())
        {
            DesktopProtocol.WritePerformance(wire, sample);
            byte[] full = wire.ToArray();
            DesktopProtocol.WriteTag(wire, DesktopProtocol.PointerUpdate);
            wire.Position = 1;
            GpuSample[] gpus = DesktopProtocol.ReadPerformance(wire).Gpus;
            Check(gpus.Length == 2 && gpus[0].Name == first.Name && gpus[0].Percent == 100 &&
                gpus[0].DedicatedUsed == first.DedicatedUsed && gpus[0].DedicatedTotal == first.DedicatedTotal &&
                gpus[0].SharedUsed == -1, "GPU counters can exceed the reported capacity");
            Check(gpus[1].Name == second.Name && gpus[1].Percent == -1 && gpus[1].DedicatedUsed == -1 &&
                gpus[1].DedicatedTotal == 0 && gpus[1].SharedUsed == second.SharedUsed &&
                DesktopProtocol.ReadTag(wire) == DesktopProtocol.PointerUpdate, "integrated GPU and next packet boundary");
            Expect<EndOfStreamException>(() => DesktopProtocol.ReadPerformance(new MemoryStream(full, 1, full.Length - 2)),
                "truncated GPU name");
            // Corrupt count, name length, load, signed counters and UTF-8 independently.
            foreach (int offset in new[] { 60, 61, 62, 63, 71, 79, 87 })
            {
                byte[] packet = (byte[])full.Clone();
                packet[offset] = 254;
                Expect<InvalidDataException>(() => DesktopProtocol.ReadPerformance(new MemoryStream(packet, 1, packet.Length - 1)),
                    "invalid GPU field " + offset);
            }
        }
        foreach (string name in new[] { null, "", second.Name + "A", "GPU\nA", "GPU\u202eA", "\ud800" })
            Check(!DesktopProtocol.ValidGpuName(name), "invalid GPU name");
        sample.Gpus = new GpuSample[PerformanceSample.MaxGpus + 1];
        Expect<InvalidDataException>(() => DesktopProtocol.WritePerformance(Stream.Null, sample), "GPU count limit");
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
            Check(DesktopProtocol.SupportsPointer(certificate), "new host advertises independent pointer updates");
            Check(DesktopProtocol.SupportsFrameDelta(certificate), "negotiated JPEG deltas");
            Check(DesktopProtocol.SupportsPerformance(certificate), "new host advertises performance samples");
            Check(DesktopProtocol.SupportsControlStatus(certificate), "host advertises control status");
            Check(DesktopProtocol.SupportsPresence(certificate), "host advertises optional connection activity");
            Check(DesktopProtocol.SupportsSharedInput(certificate), "host arbitrates simultaneous input");
            Check(DesktopProtocol.SupportsSharedTerminal(certificate), "host supports a terminal for each desktop");
            Check(DesktopProtocol.SessionHost(certificate) == Environment.MachineName, "authenticated v2 host name");
            Check(DesktopProtocol.SupportsAgentFiles(certificate), "agent file capability is separate from manual offers");
            Check(DesktopProtocol.SupportsTerminalShortcut(certificate), "new host advertises the viewer terminal shortcut");
            using (RSA key = new RSACng(2048))
            {
                CertificateRequest legacy = new CertificateRequest("CN=LanDesktop", key,
                    HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using (X509Certificate2 original = legacy.CreateSelfSigned(
                    DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1)))
                    Check(DesktopProtocol.SessionHost(original) == null && !DesktopProtocol.SupportsPointer(original) &&
                        !DesktopProtocol.SupportsFrameDelta(original) && !DesktopProtocol.SupportsPresence(original) &&
                        !DesktopProtocol.SupportsPerformance(original) && !DesktopProtocol.SupportsControlStatus(original) &&
                        !DesktopProtocol.SupportsSharedInput(original) && !DesktopProtocol.SupportsSharedTerminal(original) &&
                        !DesktopProtocol.SupportsFileTransfer(original) && !DesktopProtocol.SupportsViewport(original) &&
                        !DesktopProtocol.SupportsTerminalShortcut(original) && !DesktopProtocol.SupportsAgentFiles(original),
                        "older hosts use the desktop-only stream");
                legacy.CertificateExtensions.Add(certificate.Extensions["1.3.6.1.4.1.32473.45831.6"]);
                using (var exclusive = legacy.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1)))
                    Check(DesktopProtocol.SupportsControlStatus(exclusive) && !DesktopProtocol.SupportsSharedInput(exclusive),
                        "original control-status hosts still grant only one viewer keyboard access");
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
        CheckControlStatus();
        CheckPresence();
        CheckPointers();
        CheckPerformance();
        CheckGpus();
        CheckPairing(jpeg);
        Console.WriteLine("Passed {0} direct desktop protocol checks.", count);
    }
}
