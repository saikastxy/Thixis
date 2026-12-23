using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using LanDesktop.Controller;
using LanDesktop.Direct;

internal static class CaptureQualityTests
{
    private static int checks;

    private static void Check(bool result, string message)
    {
        checks++;
        if (!result) throw new InvalidOperationException(message);
    }

    private static void CaptureSizes()
    {
        Size full = new Size(DesktopProtocol.MaxDimension, DesktopProtocol.MaxDimension);
        foreach (Size display in new[] { new Size(1920, 1080), new Size(2560, 1440),
            new Size(3840, 2160), new Size(2160, 3840), new Size(5120, 2880) })
        {
            Check(DesktopCapture.CaptureSize(display, Size.Empty) == display, "Native capture changed " + display);
            Check(DesktopCapture.CaptureSize(display, full) == display, "Full-size request downscaled " + display);
        }
        Check(DesktopCapture.CaptureSize(new Size(1920, 1080), new Size(1080, 660)) == new Size(1080, 608),
            "Legacy viewport request must still fit the receiving window");
        Size limited = DesktopCapture.CaptureSize(new Size(7680, 4320), full);
        Check(limited.Width <= DesktopProtocol.MaxDimension && limited.Height <= DesktopProtocol.MaxDimension &&
            (long)limited.Width * limited.Height <= DesktopProtocol.MaxPixels &&
            Math.Abs(limited.Width - limited.Height * 16 / 9.0) <= 2, "Large capture violates the protocol limits or aspect ratio");
    }

    private static void MousePixels()
    {
        foreach (int extent in new[] { 1, 1080, 1440, 1920, 2160, 2560, 3840, 7680 })
        {
            for (int pixel = 0; pixel < extent; pixel++)
            {
                int wire = (int)Math.Round(pixel * 65535.0 / Math.Max(1, extent - 1));
                int absolute = HostInput.AbsolutePixel(wire, extent);
                if (absolute < 0 || absolute > 65535 || (long)absolute * extent / 65536 != pixel)
                    throw new Exception("Absolute mouse position missed pixel " + pixel + " of " + extent);
            }
            Check(true, "Every primary display pixel is reachable at " + extent);
        }
    }

    private static void FittedMotion()
    {
        Size screen = new Size(2560, 1440);
        Size native = new Size(DesktopProtocol.MaxDimension, DesktopProtocol.MaxDimension);
        long step = Stopwatch.Frequency / 90;
        using (var page = new Bitmap(screen.Width, screen.Height + 64))
        using (var jpeg = new MemoryStream())
        using (var capture = new DesktopCapture())
        {
            using (Graphics g = Graphics.FromImage(page))
            {
                g.Clear(Color.White);
                for (int y = 0; y < page.Height; y += 31)
                    g.FillRectangle(Brushes.Teal, 0, y, page.Width, 16);
            }
            using (var source = new OffscreenPage(page))
            {
                long now = 0;
                for (int i = 0; i < 7; i++, now += step)
                {
                    int tier = i < 3 ? 0 : 2;
                    var target = capture.Sample(source.Dc, new Rectangle(new Point(0, 7 * i), screen), screen, tier, now);
                    Check(capture.EncodePreparedFrame(jpeg, now, tier), "real offscreen scroll " + i);
                    Size expected = i < 2 ? screen : i == 2 ? new Size(1920, 1080) : new Size(1280, 720);
                    Check(target == expected && RoundTrip(target.Width, target.Height, jpeg.ToArray()).Width == expected.Width,
                        "fitted motion size survives DIB replacement " + i);
                }
                var final = new Rectangle(new Point(0, 42), screen);
                Check(capture.Sample(source.Dc, final, screen, 2, now) == new Size(1280, 720) &&
                    !capture.EncodePreparedFrame(jpeg, now, 2), "no redundant preview on stopping");
                now += Stopwatch.Frequency / 5;
                Check(capture.Sample(source.Dc, final, screen, 2, now) == screen &&
                    capture.EncodePreparedFrame(jpeg, now, 2) && !capture.FastScale(now),
                    "restore the complete 2K desktop without further input");
                byte[] detail = jpeg.ToArray();
                capture.Sample(source.Dc, final, screen, 2, now + step);
                Check(!capture.EncodePreparedFrame(jpeg, now + step, 2), "exactly one final detail frame");
                now += 2 * step;
                Check(capture.Sample(source.Dc, final, native, 3, now) == screen &&
                    capture.EncodePreparedFrame(jpeg, now, 3) && detail.SequenceEqual(jpeg.ToArray()),
                    "unchanged 100% still quality on slowest tier");
                for (int i = 0; i < 4; i++)
                {
                    now += step;
                    Check(capture.Sample(source.Dc, new Rectangle(new Point(0, i * 7), screen), native, 3, now) == screen &&
                        capture.EncodePreparedFrame(jpeg, now, 3) && HasFullChroma(jpeg.ToArray()),
                        "100% motion stays native 4:4:4 at all times");
                }
            }
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr CreateCursor(IntPtr instance, int hotX, int hotY, int width, int height,
        byte[] andMask, byte[] xorMask);
    [DllImport("user32.dll")]
    private static extern bool DestroyCursor(IntPtr cursor);

    private static void PointerSampling()
    {
        byte[] black = { 35, 51, 93, 0, 255, 0, 255, 255, 64, 64, 64, 0, 64, 64, 64, 0 };
        byte[] white = { 162, 178, 220, 255, 0, 255, 0, 0, 191, 191, 191, 0, 191, 191, 191, 0 };
        byte[] grey = { 99, 115, 157, 255, 127, 128, 127, 0, 192, 192, 192, 0, 128, 128, 128, 0 };
        DesktopCapture.DecodePointerAlpha(black, white, grey);
        Check(black.SequenceEqual(new byte[] { 35, 51, 93, 128, 255, 0, 255, 0, 64, 64, 64, 0, 64, 64, 64, 128 }),
            "Distinguish premultiplied alpha edges from coloured and grey XOR pixels");

        // An offscreen monochrome cursor with transparent, inverted, black and
        // white pixels. Never install it or read the actual desktop.
        Size size = System.Windows.Forms.SystemInformation.CursorSize;
        int stride = (size.Width + 15) / 16 * 2;
        byte[] andMask = Enumerable.Repeat((byte)255, stride * size.Height).ToArray();
        byte[] xorMask = new byte[andMask.Length];
        for (int i = 0; i < andMask.Length; i += stride)
        {
            andMask[i] = 0xcf;
            xorMask[i] = 0x50;
        }
        IntPtr handle = CreateCursor(IntPtr.Zero, 2, 3, size.Width, size.Height, andMask, xorMask);
        Check(handle != IntPtr.Zero, "Create an offscreen test cursor");
        try
        {
            using (var capture = new DesktopCapture())
            {
                Rectangle screen = new Rectangle(-1920, 10, 1920, 1080);
                Point edge = new Point(screen.Right - 1, screen.Bottom - 1);
                DesktopPointer first = capture.PointerAt(screen, screen.Location, handle, IntPtr.Zero, 0);
                PointerShape shape = first.Shape;
                Check(shape != null && first.X == 0 && first.Y == 0 && first.ScreenWidth == screen.Width &&
                    first.ScreenHeight == screen.Height, "First cursor position is relative to the primary screen");
                Check(shape.Width <= DesktopProtocol.MaxPointerSize && shape.Height <= DesktopProtocol.MaxPointerSize &&
                    shape.Pixels.Length == shape.Width * shape.Height * 4, "Cursor dimensions respect wire limits");
                if (Math.Max(size.Width, size.Height) <= DesktopProtocol.MaxPointerSize)
                {
                    Check(shape.Width == size.Width && shape.Height == size.Height && shape.HotX == 2 && shape.HotY == 3,
                        "Keep native hotspot and halve the monochrome mask height");
                    Check(shape.Pixels.Take(16).SequenceEqual(new byte[] { 0, 0, 0, 0, 255, 255, 255, 0,
                        0, 0, 0, 255, 255, 255, 255, 255 }), "Preserve all four monochrome cursor operations");
                }
                DesktopPointer moved = capture.PointerAt(screen, edge, handle, IntPtr.Zero, 1);
                Check(moved.Shape == shape && moved.X == 1919 && moved.Y == 1079, "Movement reuses the shape");
                long later = Stopwatch.Frequency;
                Check(capture.PointerAt(screen, edge, handle, IntPtr.Zero, later).Shape == shape,
                    "A periodic handle check does not retransmit identical pixels");
                DesktopPointer changed = capture.PointerAt(screen, edge, System.Windows.Forms.Cursors.Arrow.Handle,
                    IntPtr.Zero, later);
                Check(changed.Shape != null && changed.Shape != shape,
                    "A changed cursor updates immediately at an unchanged location");
                DesktopPointer hidden = capture.PointerAt(screen, edge, IntPtr.Zero, IntPtr.Zero, later);
                Check(hidden.Shape == null && hidden.X == 0 && hidden.Y == 0 &&
                    capture.PointerAt(screen, Point.Empty, handle, IntPtr.Zero, later).Shape == null,
                    "Suppressed and offscreen cursors explicitly clear the overlay");
            }
        }
        finally { DestroyCursor(handle); }
    }

    // Walk the encoder's marker table to verify full-resolution chroma sampling.
    // A default 4:2:0 JPEG blends neighbouring single-pixel red and teal strokes.
    private static bool HasFullChroma(byte[] jpeg)
    {
        int p = 2;
        while (p + 4 <= jpeg.Length && jpeg[p] == 0xff)
        {
            int tag = jpeg[p + 1], length = (jpeg[p + 2] << 8) + jpeg[p + 3];
            if (length < 2 || length > jpeg.Length - p - 2) return false;
            if (tag == 0xc0)
                return length == 17 && jpeg[p + 9] == 3 && jpeg[p + 11] == 0x11 &&
                    jpeg[p + 14] == 0x11 && jpeg[p + 17] == 0x11;
            if (tag == 0xda) return false;
            p += 2 + length;
        }
        return false;
    }

    private static void CheckStrokes(DesktopJpegEncoder encoder, int width, int height)
    {
        using (Bitmap source = new Bitmap(width, height, PixelFormat.Format24bppRgb))
        using (Graphics graphics = Graphics.FromImage(source))
        using (Pen red = new Pen(Color.FromArgb(222, 0, 0)))
        using (Pen teal = new Pen(Color.FromArgb(0, 58, 100)))
        using (MemoryStream jpeg = new MemoryStream())
        using (MemoryStream wire = new MemoryStream())
        {
            for (int x = 0; x < width; x++)
                graphics.DrawLine((x & 1) == 0 ? red : teal, x, 0, x, height - 1);
            graphics.Flush();
            BitmapData pixels = source.LockBits(new Rectangle(0, 0, width, height),
                ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try { encoder.Encode(jpeg, pixels.Scan0, pixels.Stride, source); }
            finally { source.UnlockBits(pixels); }

            byte[] data = jpeg.ToArray();
            Check(HasFullChroma(data), "Packaged encoder must preserve 4:4:4 chroma");
            DesktopProtocol.WriteFrame(wire, width, height, data);
            wire.Position = 0;
            DesktopFrame frame = DesktopProtocol.ReadFrame(wire);
            using (MemoryStream bytes = new MemoryStream(frame.Jpeg, false))
            using (Bitmap decoded = (Bitmap)Image.FromStream(bytes, false, true))
            {
                Check(decoded.Size == source.Size, "Wire frame lost native image dimensions");
                int y = height / 2;
                long redContrast = 0;
                int samples = 0;
                for (int x = 4; x + 1 < width - 4; x += 2)
                {
                    redContrast += decoded.GetPixel(x, y).R - decoded.GetPixel(x + 1, y).R;
                    samples++;
                }
                Check(redContrast >= samples * 210, "Paired one-pixel strokes lost colour contrast");
            }
        }
    }

    private static DesktopFrame RoundTrip(int width, int height, byte[] data)
    {
        using (var wire = new MemoryStream())
        {
            DesktopProtocol.WriteFrame(wire, width, height, data);
            wire.Position = 0;
            return DesktopProtocol.ReadFrame(wire);
        }
    }

    [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int memcmp(IntPtr a, IntPtr b, UIntPtr length);

    private static bool SamePixels(Bitmap a, Bitmap b)
    {
        var bounds = new Rectangle(Point.Empty, a.Size);
        BitmapData left = a.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            BitmapData right = b.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                UIntPtr length = new UIntPtr((uint)(bounds.Width * 3));
                for (int y = 0; y < bounds.Height; y++)
                    if (memcmp(IntPtr.Add(left.Scan0, y * left.Stride),
                        IntPtr.Add(right.Scan0, y * right.Stride), length) != 0) return false;
                return true;
            }
            finally { b.UnlockBits(right); }
        }
        finally { a.UnlockBits(left); }
    }

    private static void ParallelJpeg()
    {
        using (var encoder = new DesktopJpegEncoder())
        using (var decoder = new DesktopJpegDecoder())
        using (var jpeg = new MemoryStream())
        {
            Bitmap retired = null;
            try
            {
                foreach (Size size in new[] { new Size(2560, 1440), new Size(2559, 1439), new Size(721, 1281),
                    new Size(3840, 2160), new Size(511, 103) })
                using (var image = new Bitmap(size.Width, size.Height, PixelFormat.Format24bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(image))
                    {
                        g.Clear(Color.White);
                        for (int y = 0; y < size.Height; y += 33)
                            g.FillRectangle(Brushes.DarkBlue, y % 43, y, size.Width, 15);
                        g.FillRectangle(Brushes.Red, 0, size.Height - 1, size.Width, 1);
                    }
                    BitmapData source = image.LockBits(new Rectangle(Point.Empty, size),
                        ImageLockMode.ReadOnly, image.PixelFormat);
                    try { encoder.Encode(jpeg, source.Scan0, source.Stride, image); }
                    finally { image.UnlockBits(source); }
                    byte[] bytes = jpeg.ToArray();
                    var frame = RoundTrip(size.Width, size.Height, bytes);
                    Check(HasFullChroma(bytes), "Preserve 4:4:4 for " + size);
                    bool parallel = Environment.ProcessorCount >= 2 && size.Width > 511;
                    Check((frame.Restarts != null) == parallel, "Index complete MCU rows for " + size);
                    Bitmap previous = retired;
                    retired = decoder.Decode(frame, retired);
                    Check(retired.Size == size && retired != previous, "Replace retired image on size change");
                    Check(decoder.Decode(frame, retired) == retired, "Recycle a retired matching bitmap");
                    Check(bytes.SequenceEqual(frame.Jpeg), "Parallel decode must not modify the screenshot");
                    using (Bitmap full = decoder.Decode(new DesktopFrame(size.Width, size.Height, bytes)))
                        Check(SamePixels(retired, full), "Parallel and ordinary decoding differ for " + size);
                    using (var stream = new MemoryStream(bytes, false))
                    using (var legacy = (Bitmap)Image.FromStream(stream, false, true))
                    {
                        Color edge = legacy.GetPixel(size.Width / 2, size.Height - 1);
                        Check(legacy.Size == size && edge.R > 200 && edge.G < 40,
                            "Standard viewer can decode through the last row of " + size);
                    }
                    if (!parallel || size.Width != 2560) continue;
                    var scan = frame.Restarts;
                    byte[] invalid = (byte[])bytes.Clone();
                    invalid[scan.Ends[0] - 1] = 0xd6;
                    Check(RoundTrip(size.Width, size.Height, invalid).Restarts == null,
                        "An out-of-order restart marker must disable the parallel path");
                    // Keep a valid marker layout, but remove the first band's entropy data.
                    byte[] missing = bytes.Take(scan.HeaderBytes).Concat(bytes.Skip(scan.Ends[0] - 2)).ToArray();
                    bool rejected = false;
                    try { using (decoder.Decode(RoundTrip(size.Width, size.Height, missing))) { } }
                    catch (InvalidDataException) { rejected = true; }
                    Check(rejected, "Refuse an incomplete band instead of displaying stale pixels");
                }
            }
            finally { if (retired != null) retired.Dispose(); }
        }
    }

    private static void UnchangedFrames()
    {
        // The two bitmaps have identical byte counts and backing data but different
        // shapes. A display-mode change must be published even on a black screen.
        const int bytes = 16 * 32 * 3;
        IntPtr pixels = Marshal.AllocHGlobal(bytes);
        try
        {
            Marshal.Copy(new byte[bytes], 0, pixels, bytes);
            using (Bitmap tall = new Bitmap(16, 32, 48, PixelFormat.Format24bppRgb, pixels))
            using (Bitmap wide = new Bitmap(32, 16, 96, PixelFormat.Format24bppRgb, pixels))
            using (DesktopCapture capture = new DesktopCapture())
            using (MemoryStream jpeg = new MemoryStream())
            {
                long second = Stopwatch.Frequency;
                Check(capture.EncodeChangedFrame(jpeg, pixels, 48, tall, 0), "First frame must be sent");
                jpeg.SetLength(0);
                Check(!capture.EncodeChangedFrame(jpeg, pixels, 48, tall, 5 * second - 1) && jpeg.Length == 0,
                    "An unchanged frame should skip both encoding and transmission");
                Check(capture.EncodeChangedFrame(jpeg, pixels, 48, tall, 5 * second) && jpeg.Length > 0,
                    "An idle session needs a complete refresh frame");
                Marshal.WriteByte(pixels, bytes - 1, 255);
                Check(capture.EncodeChangedFrame(jpeg, pixels, 48, tall, 6 * second), "Single pixel change was lost");
                Check(!capture.EncodeChangedFrame(jpeg, pixels, 48, tall, 7 * second), "Changed frame did not become the new baseline");
                Check(capture.EncodeChangedFrame(jpeg, pixels, 96, wide, 8 * second), "Geometry change was lost");
                byte[] scroll = new byte[bytes];
                new Random(22).NextBytes(scroll);
                Marshal.Copy(scroll, 0, pixels, bytes);
                long moved = 8 * second + second / 60;
                Check(capture.EncodeChangedFrame(jpeg, pixels, 96, wide, moved, true) && HasFullChroma(jpeg.ToArray()),
                    "Motion frame keeps 4:4:4 on a slow link");
                byte[] preview = jpeg.ToArray();
                Check(capture.FastScale(moved + second / 10) &&
                    !capture.EncodeChangedFrame(jpeg, pixels, 96, wide, moved + second / 10),
                    "No extra frame during the brief motion pause");
                Marshal.WriteByte(pixels, 3, (byte)(scroll[3] ^ 255));
                Check(capture.EncodeChangedFrame(jpeg, pixels, 96, wide, moved + second / 8, true),
                    "Small changes during motion still arrive");
                long settled = moved + second / 5;
                Check(!capture.FastScale(settled) && capture.EncodeChangedFrame(jpeg, pixels, 96, wide, settled, true) &&
                    !preview.SequenceEqual(jpeg.ToArray()),
                    "Small changes do not delay refinement on a slow link");
                Check(!capture.EncodeChangedFrame(jpeg, pixels, 96, wide, settled + second),
                    "Only one refinement is sent");
            }
        }
        finally { Marshal.FreeHGlobal(pixels); }
    }

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr process, uint flags);

    private static void AlternatingBuffers()
    {
        // Exercise the actual selected DIBs without reading the user's screen.
        using (Process process = Process.GetCurrentProcess())
        using (var jpeg = new MemoryStream())
        {
            uint before = GetGuiResources(process.Handle, 0);
            using (var capture = new DesktopCapture())
            {
                long second = Stopwatch.Frequency, now = 0;
                foreach (Size size in new[] { new Size(2560, 1440), new Size(1440, 2560),
                    new Size(2559, 1439), new Size(511, 103) })
                {
                    int stride = (size.Width * 3 + 3) & ~3;
                    byte[] image = new byte[stride * size.Height];
                    IntPtr first = capture.PrepareFrame(IntPtr.Zero, size.Width, size.Height);
                    Marshal.Copy(image, 0, first, image.Length);
                    Check(capture.EncodePreparedFrame(jpeg, now, false), "First DIB after geometry change " + size);
                    IntPtr next = capture.PrepareFrame(IntPtr.Zero, size.Width, size.Height);
                    Marshal.Copy(image, 0, next, image.Length);
                    Check(first != next && !capture.EncodePreparedFrame(jpeg, now + 1, false),
                        "Keep the published DIB untouched when suppressing duplicates");
                    Check(capture.PrepareFrame(IntPtr.Zero, size.Width, size.Height) == next,
                        "An unchanged DIB remains the next capture target");
                    Marshal.WriteByte(next, (size.Height - 1) * stride + size.Width * 3 - 1, 255);
                    Check(capture.EncodePreparedFrame(jpeg, now + 2, false), "Last pixel of a padded DIB changed");
                    Check(capture.PrepareFrame(IntPtr.Zero, size.Width, size.Height) == first,
                        "Published DIB alternates only on change");

                    byte[] row = new byte[stride];
                    new Random(13).NextBytes(row);
                    for (int y = 0; y < size.Height; y++) Buffer.BlockCopy(row, 0, image, y * stride, stride);
                    Marshal.Copy(image, 0, first, image.Length);
                    Check(capture.EncodePreparedFrame(jpeg, now + 3, true) && capture.FastScale(now + 4),
                        "Large changes enter motion quality");
                    byte[] preview = jpeg.ToArray();
                    next = capture.PrepareFrame(IntPtr.Zero, size.Width, size.Height);
                    Marshal.Copy(image, 0, next, image.Length);
                    now += second;
                    Check(capture.EncodePreparedFrame(jpeg, now, true) && !preview.SequenceEqual(jpeg.ToArray()),
                        "Stable DIB receives one detailed frame");
                    byte[] detail = jpeg.ToArray();
                    capture.PrepareFrame(IntPtr.Zero, size.Width, size.Height);
                    Check(!capture.EncodePreparedFrame(jpeg, now + 1, false), "No redundant detail frame");
                    capture.RequestFrame();
                    Check(capture.EncodePreparedFrame(jpeg, now + 2, false) && detail.SequenceEqual(jpeg.ToArray()),
                        "A new viewer gets a complete frame even on an idle desktop");
                    now += second;
                }
            }
            Check(GetGuiResources(process.Handle, 0) <= before, "Release DIBs and DCs across resizes and disposal");
        }
    }

    private static void PointerOnlyMotion()
    {
        const int width = 1920, height = 1080, stride = width * 3;
        IntPtr pixels = Marshal.AllocHGlobal(stride * height);
        try
        {
            byte[] row = new byte[stride];
            for (int i = 0; i < row.Length; i++) row[i] = (byte)((i / 3 % 2) * 220);
            for (int y = 0; y < height; y++) Marshal.Copy(row, 0, IntPtr.Add(pixels, y * stride), stride);
            using (var source = new Bitmap(width, height, stride, PixelFormat.Format24bppRgb, pixels))
            using (var capture = new DesktopCapture())
            using (var jpeg = new MemoryStream())
            using (var wire = new MemoryStream())
            {
                long second = Stopwatch.Frequency;
                Check(capture.EncodeChangedFrame(jpeg, pixels, stride, source, 0), "initial 1080p background");
                byte[] original = jpeg.ToArray();
                var screen = new Rectangle(Point.Empty, source.Size);
                IntPtr arrow = System.Windows.Forms.Cursors.Arrow.Handle;
                DesktopPointer pointer = capture.PointerAt(screen, Point.Empty, arrow, IntPtr.Zero, 0);
                DesktopProtocol.WritePointer(wire, pointer, null);
                long initialBytes = wire.Length;
                jpeg.SetLength(0);
                for (int i = 1; i <= 90; i++)
                {
                    long now = i * second / 90;
                    DesktopPointer moved = capture.PointerAt(screen, new Point(i * 20, i * 10), arrow, IntPtr.Zero, now);
                    DesktopProtocol.WritePointer(wire, moved, pointer);
                    pointer = moved;
                    Check(!capture.FastScale(now) && !capture.EncodeChangedFrame(jpeg, pixels, stride, source, now, true),
                        "Pointer-only movement must not trigger JPEG encoding or fast scaling");
                }
                Check(jpeg.Length == 0 && wire.Length - initialBytes == 900, "90 moves send only 900 protocol bytes");
                for (int y = 40; y < 70; y++) Marshal.WriteByte(pixels, y * stride + 100 * 3, 255);
                Check(capture.EncodeChangedFrame(jpeg, pixels, stride, source, second + 1, true), "hover change");
                for (int y = 40; y < 70; y++) Marshal.WriteByte(pixels, y * stride + 100 * 3, 0);
                Check(capture.EncodeChangedFrame(jpeg, pixels, stride, source, second + second / 90, true) &&
                    !capture.FastScale(second + second / 90) && original.SequenceEqual(jpeg.ToArray()),
                    "Rapid hover changes on a slow link preserve the exact still-image quality");
                // The sender can skip captures. The receiver can skip display.
                // Both must build each patch from the last image on the wire.
                DesktopFrame previous = RoundTrip(width, height, original);
                for (int i = 1; i <= 6; i++)
                {
                    Marshal.WriteByte(pixels, (780 + i) * stride + 800, 87);
                    Check(capture.EncodeChangedFrame(jpeg, pixels, stride, source, second + second * (i + 1) / 90),
                        "small change reaches JPEG");
                    if ((i & 1) != 0) continue;
                    wire.SetLength(0);
                    int sent = DesktopProtocol.WriteFrame(wire, width, height, jpeg.GetBuffer(), (int)jpeg.Length,
                        previous.Jpeg, previous.Jpeg.Length);
                    Check(sent == wire.Length && sent < jpeg.Length / 2, "local edit avoids a full-frame write");
                    wire.Position = 0;
                    int tag = DesktopProtocol.ReadTag(wire);
                    DesktopFrame current = DesktopProtocol.ReadFrame(wire, tag, previous);
                    Check(tag == DesktopProtocol.FrameDelta && wire.Position == wire.Length &&
                        current.Jpeg.SequenceEqual(jpeg.ToArray()) && !Object.ReferenceEquals(previous.Jpeg, current.Jpeg),
                        "independent, byte-identical reconstructed frame");
                    previous = current;
                }
            }
        }
        finally { Marshal.FreeHGlobal(pixels); }
    }

    public static void Main()
    {
        CaptureSizes();
        FittedMotion();
        MousePixels();
        PointerSampling();
        PointerOnlyMotion();
        UnchangedFrames();
        ParallelJpeg();
        AlternatingBuffers();
        using (DesktopJpegEncoder encoder = new DesktopJpegEncoder())
        {
            CheckStrokes(encoder, 256, 88);
            CheckStrokes(encoder, 511, 103); // Padded BGR stride after a dimension change.
        }
        Console.WriteLine("Passed {0} desktop capture quality checks.", checks);
    }
}
