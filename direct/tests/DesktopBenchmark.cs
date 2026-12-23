using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using LanDesktop.Controller;
using LanDesktop.Direct;

// Offscreen scrolling. The optional GDI path includes a memory DC blit, not a
// physical screen readback. No mode measures a physical LAN or UI painting.
internal static class DesktopBenchmark
{
    private const int Warmup = 8, ScrollRange = 256;

    private static void DrawPage(Bitmap page)
    {
        using (Graphics g = Graphics.FromImage(page))
        using (Font font = new Font("Consolas", 16, GraphicsUnit.Pixel))
        {
            g.Clear(Color.White);
            for (int y = 0, row = 0; y < page.Height; y += 28, row++)
            {
                if ((row & 1) == 0) g.FillRectangle(Brushes.AliceBlue, 0, y, page.Width, 28);
                for (int x = 24; x < page.Width; x += 640)
                {
                    int value = (row * 37 + x / 5) % 161;
                    g.DrawString(String.Format("{0:0000}    src/desktop/test-{1:000}.cs    {2,3} ms",
                        row + 1, x / 640, value), font, Brushes.MidnightBlue, x, y + 4);
                    g.FillRectangle(value > 120 ? Brushes.Coral : Brushes.Teal, x + 410, y + 7, value, 14);
                }
            }
        }
    }

    // Old source snapshots only have Decode(frame). C# prefers the real two-
    // argument instance method when the decoder supports reusing a bitmap.
    private static Bitmap Decode(this DesktopJpegDecoder decoder, DesktopFrame frame, Bitmap reusable)
    {
        if (reusable != null) reusable.Dispose();
        return decoder.Decode(frame);
    }

    private static void Loopback(Action<Stream, Stream> run)
    {
        using (var certificate = DesktopProtocol.CreateCertificate())
        using (var viewer = new TcpClient { NoDelay = true, SendTimeout = 10000, ReceiveTimeout = 10000 })
        {
            string code = DesktopProtocol.PairingCode(certificate);
            var listener = new TcpListener(IPAddress.Loopback, 0);
            TcpClient host;
            try
            {
                listener.Start(1);
                viewer.Connect((IPEndPoint)listener.LocalEndpoint);
                host = listener.AcceptTcpClient();
            }
            finally { listener.Stop(); }
            using (host)
            {
                host.NoDelay = true;
                host.SendBufferSize = 64 * 1024;
                host.SendTimeout = host.ReceiveTimeout = 10000;
                var handshake = Task.Run(() => DesktopProtocol.OpenHost(host.GetStream(), certificate, code));
                using (var input = DesktopProtocol.OpenViewer(viewer.GetStream(), code))
                using (var output = handshake.GetAwaiter().GetResult())
                {
                    DesktopProtocol.WriteDecision(output, true);
                    if (!DesktopProtocol.ReadDecision(input)) throw new IOException("Loopback pairing failed");
                    run(output, input);
                }
            }
        }
    }

    private static void Run(Size size, int count, string view, int pressure, Stream host, Stream viewer)
    {
        if (DesktopCapture.CaptureSize(size, Size.Empty) != size)
            throw new InvalidOperationException("Native capture changed size " + size);
        using (var page = new Bitmap(size.Width, size.Height + ScrollRange, PixelFormat.Format24bppRgb))
        using (var capture = new DesktopCapture())
        using (var decoder = new DesktopJpegDecoder())
        using (var jpeg = new MemoryStream())
        using (var wire = new MemoryStream())
        {
            DrawPage(page);
#if MEASURE_CAPTURE
            var source = new OffscreenPage(page);
            Size viewport = view.Equals("Fit", StringComparison.OrdinalIgnoreCase) ? size :
                new Size(DesktopProtocol.MaxDimension, DesktopProtocol.MaxDimension);
            DesktopFrame previous = null;
#else
            BitmapData pixels = page.LockBits(new Rectangle(Point.Empty, page.Size),
                ImageLockMode.ReadOnly, page.PixelFormat);
#endif
            Task decode = Task.CompletedTask;
            Bitmap retired = null;
            Size output = size;
            long bytes = 0, encodedTicks = 0, wireTicks = 0, decodedTicks = 0;
            long[] completed = new long[count + 1];
            try
            {
                for (int i = -Warmup; i < count; i++)
                {
                    // Changing the starting row scrolls an already-rendered page.
                    int step = i + Warmup;
#if !MEASURE_CAPTURE
                    IntPtr first = IntPtr.Add(pixels.Scan0, (step * 7 % ScrollRange) * pixels.Stride);
                    using (var image = new Bitmap(size.Width, size.Height, pixels.Stride, page.PixelFormat, first))
#endif
                    {
                        if (i == 0)
                        {
                            decode.Wait();
                            completed[0] = Stopwatch.GetTimestamp();
                        }
                        long begin = Stopwatch.GetTimestamp();
                        long sampleTime = step * Stopwatch.Frequency / 90;
#if MEASURE_CAPTURE
                        output = capture.Sample(source.Dc, new Rectangle(new Point(0, step * 7 % ScrollRange), size),
                            viewport, pressure, sampleTime);
                        if (!capture.EncodePreparedFrame(jpeg, sampleTime, pressure))
#else
                        if (!capture.EncodeChangedFrame(jpeg, first, pixels.Stride, image, sampleTime, pressure > 0))
#endif
                            throw new InvalidOperationException("Scrolling frame was skipped");
                        long encoded = Stopwatch.GetTimestamp();
                        // A large TLS write needs an active reader at the other end.
#if MEASURE_CAPTURE
                        var baseline = previous;
                        Func<DesktopFrame> read = () => DesktopProtocol.ReadFrame(viewer ?? wire,
                            DesktopProtocol.ReadTag(viewer ?? wire), baseline);
                        var reading = viewer == null ? null : Task.Run(read);
                        wire.SetLength(0);
                        byte[] prior = baseline != null && baseline.Width == output.Width && baseline.Height == output.Height ?
                            baseline.Jpeg : null;
                        int sent = DesktopProtocol.WriteFrame(host ?? wire, output.Width, output.Height,
                            jpeg.GetBuffer(), (int)jpeg.Length, prior, prior == null ? 0 : prior.Length);
                        wire.Position = 0;
                        DesktopFrame frame = previous = reading == null ? read() : reading.GetAwaiter().GetResult();
#else
                        var reading = viewer == null ? null : Task.Run(() => DesktopProtocol.ReadFrame(viewer));
                        wire.SetLength(0);
                        DesktopProtocol.WriteFrame(host ?? wire, size.Width, size.Height, jpeg.GetBuffer(), (int)jpeg.Length);
                        wire.Position = 0;
                        DesktopFrame frame = reading == null ? DesktopProtocol.ReadFrame(wire) : reading.GetAwaiter().GetResult();
                        int sent = frame.Jpeg.Length + 9;
#endif
                        if (i >= 0)
                        {
                            encodedTicks += encoded - begin;
                            wireTicks += Stopwatch.GetTimestamp() - encoded;
                            bytes += sent; // Application header, excluding TLS and TCP overhead.
                        }
                        // Overlap one decode with the next encode. Never drop a frame
                        // or let queued work inflate measured throughput.
                        decode.Wait();
                        int index = i;
                        Size expected = output;
                        decode = Task.Run(delegate {
                            long before = Stopwatch.GetTimestamp();
                            Bitmap reusable = retired;
                            retired = null;
                            retired = decoder.Decode(frame, reusable);
                            if (retired.Size != expected) throw new InvalidDataException("Decoded size changed");
                            if (index < 0) return;
                            completed[index + 1] = Stopwatch.GetTimestamp();
                            decodedTicks += completed[index + 1] - before;
                        });
                    }
                }
            }
            finally
            {
#if MEASURE_CAPTURE
                source.Dispose();
#else
                page.UnlockBits(pixels);
#endif
                try { decode.Wait(); }
                finally { if (retired != null) retired.Dispose(); }
            }
            double fps = count * (double)Stopwatch.Frequency / (completed[count] - completed[0]);
            for (int i = 0; i < count; i++) completed[i] = completed[i + 1] - completed[i];
            Array.Sort(completed, 0, count);
            double ms = 1000.0 / Stopwatch.Frequency;
            Console.WriteLine("{0}x{1},{2:F2},{3:F2},{4:F2},{5:F2},{6:F1},{7:F1},{8:F1},{9}x{10}",
                size.Width, size.Height, encodedTicks * ms / count, wireTicks * ms / count, decodedTicks * ms / count,
                completed[(int)Math.Ceiling(count * 0.95) - 1] * ms, fps, bytes / (1024.0 * count),
                bytes * 8.0 * 90 / count / 1000000, output.Width, output.Height);
        }
    }

    public static void Main(string[] args)
    {
        try { Measure(args); }
        catch (Exception ex)
        {
            Console.Error.WriteLine("{0}: {1}", ex.GetType().Name, ex.GetBaseException().Message);
            Environment.ExitCode = 1;
        }
    }

    private static void Measure(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        int count = args.Length == 0 ? 90 : Int32.Parse(args[0]);
        bool slowLink = args.Length > 1 && Boolean.Parse(args[1]);
        bool tls = args.Length > 2 && Boolean.Parse(args[2]);
        string view = args.Length > 3 ? args[3] : "EncodeOnly";
        int pressure = args.Length > 4 ? Int32.Parse(args[4]) : (slowLink ? 1 : 0);
        if (view.Equals("EncodeOnly", StringComparison.OrdinalIgnoreCase) && pressure > 1)
            throw new ArgumentException("For pressure 2 or 3, use -View Fit or -View Native.");
        Console.WriteLine("{0} scrolling, {1} motion quality, {2} warmup + {3} measured frames per size, {4} logical CPUs.",
            tls ? "Loopback TLS" : "In-memory", view + " tier " + pressure, Warmup, count, Environment.ProcessorCount);
        Console.WriteLine("size,sample_encode_ms,transfer_ms,decode_ms,p95_interval_ms,pipeline_fps,KiB_per_frame,Mbps_at_90fps,transmitted_size");
        Action<Stream, Stream> measure = (host, viewer) => {
            foreach (Size size in new[] { new Size(1280, 720), new Size(1920, 1080), new Size(2560, 1440),
                new Size(2559, 1439), new Size(3440, 1440), new Size(3840, 2160) })
                Run(size, count, view, pressure, host, viewer);
        };
        if (tls) Loopback(measure);
        else measure(null, null);
    }
}
