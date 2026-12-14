using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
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
                Marshal.WriteByte(pixels, 3, 160);
                long moved = 8 * second + second / 60;
                Check(capture.EncodeChangedFrame(jpeg, pixels, 96, wide, moved, true) && HasFullChroma(jpeg.ToArray()),
                    "Motion frame keeps 4:4:4 on a slow link");
                byte[] preview = jpeg.ToArray();
                Check(capture.FastScale(moved + second / 10) &&
                    !capture.EncodeChangedFrame(jpeg, pixels, 96, wide, moved + second / 10),
                    "No extra frame during the brief motion pause");
                long settled = moved + second / 5;
                Check(!capture.FastScale(settled) && capture.EncodeChangedFrame(jpeg, pixels, 96, wide, settled, true) &&
                    !preview.SequenceEqual(jpeg.ToArray()),
                    "An unchanged final frame is refined even when the link was slow");
                Check(!capture.EncodeChangedFrame(jpeg, pixels, 96, wide, settled + second),
                    "Only one refinement is sent");
            }
        }
        finally { Marshal.FreeHGlobal(pixels); }
    }

    public static void Main()
    {
        CaptureSizes();
        MousePixels();
        UnchangedFrames();
        using (DesktopJpegEncoder encoder = new DesktopJpegEncoder())
        {
            CheckStrokes(encoder, 256, 88);
            CheckStrokes(encoder, 511, 103); // Padded BGR stride after a dimension change.
        }
        Console.WriteLine("Passed {0} desktop capture quality checks.", checks);
    }
}
