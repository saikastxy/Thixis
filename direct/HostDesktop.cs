using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace LanDesktop.Direct
{
    internal static class HostDesktop
    {
        internal const string SharePrefix = @"Local\LanDesktop.";
        private static readonly int Session = Process.GetCurrentProcess().SessionId;

        [DllImport("kernel32.dll")]
        private static extern uint WTSGetActiveConsoleSessionId();
        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetUserObjectInformation(IntPtr handle, int index,
            StringBuilder value, int bytes, out int needed);
        [DllImport("user32.dll")]
        private static extern bool CloseDesktop(IntPtr desktop);

        public static bool Available()
        {
            if (WTSGetActiveConsoleSessionId() != (uint)Session) return false;
            IntPtr desktop = OpenInputDesktop(0, false, 0x0001); // DESKTOP_READOBJECTS
            if (desktop == IntPtr.Zero) return false;
            try
            {
                StringBuilder name = new StringBuilder(128);
                int needed;
                return GetUserObjectInformation(desktop, 2, name, name.Capacity * 2, out needed) &&
                    String.Equals(name.ToString(), "Default", StringComparison.OrdinalIgnoreCase);
            }
            finally { CloseDesktop(desktop); }
        }

        public static void RequireAvailable()
        {
            if (!Available()) throw new InvalidOperationException("当前用户的本地桌面已锁定或切换。");
        }
    }

    // The capture DIB is already in TurboJPEG's BGR layout. Keep full chroma
    // resolution so coloured text and single-pixel UI strokes survive encoding.
    internal sealed class DesktopJpegEncoder : IDisposable
    {
        private static readonly int[] Qualities = { 92, 80, 65, 48, 30, 12, 1 };
        private readonly DesktopJpegBands compressor;
        private int qualityIndex;
        private readonly ImageCodecInfo fallback;

        public DesktopJpegEncoder()
        {
            try { compressor = new DesktopJpegBands(); }
            catch (DllNotFoundException) { }
            catch (BadImageFormatException) { }
            catch (EntryPointNotFoundException) { }
            if (compressor == null || !compressor.Available)
            {
                fallback = Array.Find(ImageCodecInfo.GetImageEncoders(), codec => codec.FormatID == ImageFormat.Jpeg.Guid);
                if (fallback == null) throw new IOException("无法加载桌面 JPEG 编码器。");
            }
        }

        public void Encode(MemoryStream jpeg, IntPtr pixels, int stride, Bitmap frame, int motionLevel = 0)
        {
            int start = Math.Max(qualityIndex, motionLevel);
            for (int level = start; level < Qualities.Length; level++)
            {
                int size;
                if (fallback == null)
                    size = compressor.Encode(jpeg, pixels, frame.Width, stride, frame.Height, Qualities[level]);
                else
                {
                    jpeg.SetLength(0);
                    using (EncoderParameters options = new EncoderParameters(1))
                    {
                        options.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)Qualities[level]);
                        frame.Save(jpeg, fallback, options);
                    }
                    size = checked((int)jpeg.Length);
                }
                if (size <= DesktopProtocol.MaxFrameBytes)
                {
                    // Dense images can hit the packet limit. Keep the pixel grid
                    // and restore quality as soon as the content is smaller again.
                    // A temporary motion setting must not lower the next still frame's quality.
                    if (level > start) qualityIndex = level;
                    else if (qualityIndex > 0 && size < DesktopProtocol.MaxFrameBytes / 2) qualityIndex--;
                    return;
                }
            }
            throw new IOException("桌面 JPEG 帧超过传输上限。");
        }

        public void Dispose()
        {
            if (compressor != null) compressor.Dispose();
        }
    }

    internal sealed class DesktopCapture : IDisposable
    {
        private DesktopJpegEncoder encoder;
        private CaptureBuffer frame, spare;
        private IntPtr memoryDc, originalBitmap;
        private int stride;
        private IntPtr previousPixels, externalCopy;
        private int previousLength, copyLength;
        private Size previousSize, lastTarget, lastViewport;
        private long lastEncodedAt, lastMotionAt;
        private bool needsDetail, separatePointer;
        private static readonly long DetailDelay = Stopwatch.Frequency / 5;
        private static readonly long RefreshInterval = 5 * Stopwatch.Frequency;

        [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int memcmp(IntPtr a, IntPtr b, UIntPtr length);
        [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern IntPtr memcpy(IntPtr destination, IntPtr source, UIntPtr length);

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfoHeader
        {
            public uint Size;
            public int Width, Height;
            public ushort Planes, BitCount;
            public uint Compression, SizeImage;
            public int XPelsPerMeter, YPelsPerMeter;
            public uint ColorsUsed, ColorsImportant;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr window);
        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr window, IntPtr dc);
        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool BitBlt(IntPtr to, int x, int y, int width, int height,
            IntPtr from, int fromX, int fromY, uint rasterOp);
        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfoHeader info,
            uint usage, out IntPtr pixels, IntPtr section, uint offset);
        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr dc, IntPtr value);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")]
        private static extern bool GdiFlush();
        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool StretchBlt(IntPtr to, int x, int y, int width, int height,
            IntPtr from, int fromX, int fromY, int fromWidth, int fromHeight, uint rasterOp);
        [DllImport("gdi32.dll")]
        private static extern int SetStretchBltMode(IntPtr dc, int mode);
        [DllImport("gdi32.dll")]
        private static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr previous);
        [StructLayout(LayoutKind.Sequential)]
        private struct CursorInfo
        {
            public int Size, Flags;
            public IntPtr Handle;
            public Point Position;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct IconInfo
        {
            public int IsIcon, HotX, HotY;
            public IntPtr Mask, Color;

            public void Release()
            {
                if (Mask != IntPtr.Zero) DeleteObject(Mask);
                if (Color != IntPtr.Zero) DeleteObject(Color);
            }
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapMetrics
        {
            public int Type, Width, Height, WidthBytes;
            public ushort Planes, BitsPixel;
            public IntPtr Bits;
        }
        [DllImport("gdi32.dll", EntryPoint = "GetObjectW", ExactSpelling = true)]
        private static extern int GetBitmapMetrics(IntPtr bitmap, int size, out BitmapMetrics metrics);
        [DllImport("user32.dll")]
        private static extern bool GetCursorInfo(ref CursorInfo info);
        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out Point position);
        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(Point position);
        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")]
        private static extern bool GetIconInfo(IntPtr icon, out IconInfo info);
        [DllImport("user32.dll")]
        private static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int width,
            int height, uint step, IntPtr brush, uint flags);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr handle);

        private static bool DrawCursor(IntPtr dc, Rectangle screen, double scale, Point position, IntPtr handle)
        {
            IconInfo icon;
            if (handle == IntPtr.Zero || !GetIconInfo(handle, out icon)) return false;
            try
            {
                Size size = SystemInformation.CursorSize;
                return DrawIconEx(dc, (int)((position.X - screen.X - icon.HotX) * scale),
                    (int)((position.Y - screen.Y - icon.HotY) * scale), handle,
                    Math.Max(1, (int)(size.Width * scale)), Math.Max(1, (int)(size.Height * scale)), 0, IntPtr.Zero, 3);
            }
            finally { icon.Release(); }
        }

        private static bool OverTransferWindow(Point position, IntPtr transferWindow)
        {
            return transferWindow != IntPtr.Zero &&
                GetAncestor(WindowFromPoint(position), 2 /* GA_ROOT */) == transferWindow;
        }

        internal static bool PaintCapturedCursor(IntPtr dc, Rectangle screen, double scale, Point position,
            IntPtr cursor, IntPtr transferWindow)
        {
            if (!screen.Contains(position)) return false;
            if (DrawCursor(dc, screen, scale, position, cursor)) return true;
            // Some Windows sessions report a suppressed or empty cursor. Keep the
            // pointer visible over our own transfer UI without changing other apps.
            if (!OverTransferWindow(position, transferWindow)) return false;
            return DrawCursor(dc, screen, scale, position, Cursors.Arrow.Handle);
        }

        private static bool ReadCursor(IntPtr transferWindow, out CursorInfo cursor)
        {
            cursor = new CursorInfo { Size = Marshal.SizeOf(typeof(CursorInfo)) };
            bool valid = GetCursorInfo(ref cursor);
            if (!valid || (cursor.Flags & 1) == 0) cursor.Handle = IntPtr.Zero;
            return valid || (transferWindow != IntPtr.Zero && GetCursorPos(out cursor.Position));
        }

        private static void PaintCursor(IntPtr dc, Rectangle screen, double scale, IntPtr transferWindow)
        {
            CursorInfo cursor;
            if (ReadCursor(transferWindow, out cursor))
                PaintCapturedCursor(dc, screen, scale, cursor.Position, cursor.Handle, transferWindow);
        }

        private IntPtr pointerHandle;
        private Size pointerSize;
        private PointerShape pointerShape;
        private long pointerCheck;

        public DesktopPointer SamplePointer(IntPtr transferWindow)
        {
            HostDesktop.RequireAvailable();
            Rectangle screen = Screen.PrimaryScreen.Bounds;
            CursorInfo cursor;
            if (!ReadCursor(transferWindow, out cursor))
                return new DesktopPointer(0, 0, screen.Width, screen.Height, null);
            return PointerAt(screen, cursor.Position, cursor.Handle, transferWindow, Stopwatch.GetTimestamp());
        }

        internal DesktopPointer PointerAt(Rectangle screen, Point position, IntPtr handle, IntPtr transferWindow, long now)
        {
            if (screen.Contains(position))
            {
                PointerShape shape = GetPointerShape(handle, now);
                if (shape == null && OverTransferWindow(position, transferWindow))
                    shape = GetPointerShape(Cursors.Arrow.Handle, now);
                if (shape != null)
                    return new DesktopPointer(position.X - screen.X, position.Y - screen.Y, screen.Width, screen.Height, shape);
            }
            pointerHandle = IntPtr.Zero;
            return new DesktopPointer(0, 0, screen.Width, screen.Height, null);
        }

        private PointerShape GetPointerShape(IntPtr handle, long now)
        {
            if (handle == IntPtr.Zero) return null;
            Size size = SystemInformation.CursorSize;
            // Handles may be recycled or their contents replaced after a theme change.
            // Recheck the pixels periodically, preserving identity on position-only updates.
            if (handle == pointerHandle && size == pointerSize && now < pointerCheck) return pointerShape;
            IconInfo icon;
            if (!GetIconInfo(handle, out icon)) return null;
            try
            {
                BitmapMetrics metrics;
                bool monochrome = icon.Color == IntPtr.Zero;
                if (GetBitmapMetrics(monochrome ? icon.Mask : icon.Color, Marshal.SizeOf(typeof(BitmapMetrics)),
                    out metrics) == 0) return null;
                // A monochrome cursor stores its AND and XOR planes one above the other.
                int originalHeight = monochrome ? metrics.Height / 2 : metrics.Height;
                if (metrics.Width < 1 || originalHeight < 1) return null;
                double scale = Math.Min(1, (double)DesktopProtocol.MaxPointerSize / Math.Max(metrics.Width, originalHeight));
                int width = Math.Max(1, (int)Math.Round(metrics.Width * scale));
                int height = Math.Max(1, (int)Math.Round(originalHeight * scale));
                int hotX = Math.Max(0, Math.Min(width - 1, (int)(icon.HotX * scale)));
                int hotY = Math.Max(0, Math.Min(height - 1, (int)(icon.HotY * scale)));
                byte[] bgra = RenderPointer(handle, width, height);
                if (bgra == null) return null;
                if (pointerShape == null || pointerShape.Width != width || pointerShape.Height != height ||
                    pointerShape.HotX != hotX || pointerShape.HotY != hotY ||
                    !System.Linq.Enumerable.SequenceEqual(pointerShape.Pixels, bgra))
                    pointerShape = new PointerShape(width, height, hotX, hotY, bgra);
                pointerHandle = handle;
                pointerSize = size;
                pointerCheck = now + Stopwatch.Frequency / 4;
                return pointerShape;
            }
            finally { icon.Release(); }
        }

        private static byte[] RenderPointer(IntPtr handle, int width, int height)
        {
            // Draw on known backgrounds, never on the desktop image. GDI does not
            // reliably populate the alpha byte for legacy AND/XOR cursors.
            IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
            if (dc == IntPtr.Zero) return null;
            IntPtr bitmap = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                var info = new BitmapInfoHeader { Size = (uint)Marshal.SizeOf(typeof(BitmapInfoHeader)),
                    Width = width, Height = -3 * height, Planes = 1, BitCount = 32 };
                IntPtr start;
                bitmap = CreateDIBSection(dc, ref info, 0, out start, IntPtr.Zero, 0);
                if (bitmap == IntPtr.Zero) return null;
                old = SelectObject(dc, bitmap);
                if (old == IntPtr.Zero) return null;
                byte[] black = new byte[width * height * 4], white = new byte[black.Length], grey = new byte[black.Length];
                for (int i = 0; i < white.Length; i++) { white[i] = 255; grey[i] = 128; }
                IntPtr middle = IntPtr.Add(start, black.Length), bottom = IntPtr.Add(middle, black.Length);
                Marshal.Copy(black, 0, start, black.Length);
                Marshal.Copy(white, 0, middle, white.Length);
                Marshal.Copy(grey, 0, bottom, grey.Length);
                if (!DrawIconEx(dc, 0, 0, handle, width, height, 0, IntPtr.Zero, 3) ||
                    !DrawIconEx(dc, 0, height, handle, width, height, 0, IntPtr.Zero, 3) ||
                    !DrawIconEx(dc, 0, 2 * height, handle, width, height, 0, IntPtr.Zero, 3) || !GdiFlush()) return null;
                Marshal.Copy(start, black, 0, black.Length);
                Marshal.Copy(middle, white, 0, white.Length);
                Marshal.Copy(bottom, grey, 0, grey.Length);
                DecodePointerAlpha(black, white, grey);
                return black;
            }
            finally
            {
                if (old != IntPtr.Zero) SelectObject(dc, old);
                if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
                DeleteDC(dc);
            }
        }

        internal static void DecodePointerAlpha(byte[] black, byte[] white, byte[] grey)
        {
            // Source-over on black yields premultiplied colour. On white the
            // difference is 255 - alpha in each channel. A midtone distinguishes
            // dark grey XOR masks from semi-transparent grey edge pixels.
            for (int i = 0; i < black.Length; i += 4)
            {
                bool xor = true;
                int alpha = 0;
                for (int c = i; c < i + 3; c++)
                {
                    xor &= white[c] == (black[c] ^ 255) && grey[c] == (black[c] ^ 128);
                    alpha = Math.Max(alpha, 255 + black[c] - white[c]);
                }
                black[i + 3] = xor ? (byte)0 : (byte)Math.Min(255, alpha);
            }
        }

        private sealed class CaptureBuffer : IDisposable
        {
            public readonly IntPtr Dib, Pixels;
            public readonly Bitmap Image;

            public CaptureBuffer(IntPtr source, int width, int height, int stride)
            {
                // A negative height gives GDI and GDI+ the same top-down pixel order.
                var info = new BitmapInfoHeader { Size = (uint)Marshal.SizeOf(typeof(BitmapInfoHeader)),
                    Width = width, Height = -height, Planes = 1, BitCount = 24 };
                Dib = CreateDIBSection(source, ref info, 0, out Pixels, IntPtr.Zero, 0);
                if (Dib == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                try { Image = new Bitmap(width, height, stride, PixelFormat.Format24bppRgb, Pixels); }
                catch { DeleteObject(Dib); throw; }
            }

            public void Dispose()
            {
                Image.Dispose();
                DeleteObject(Dib);
            }
        }

        internal IntPtr PrepareFrame(IntPtr source, int width, int height)
        {
            if (frame != null && frame.Image.Width == width && frame.Image.Height == height)
            {
                // Preserve the last published DIB as the comparison baseline.
                // Skipped captures keep writing into the same alternate DIB.
                if (previousPixels == frame.Pixels)
                {
                    if (SelectObject(memoryDc, spare.Dib) == IntPtr.Zero)
                        throw new IOException("无法切换桌面画面缓冲区。");
                    CaptureBuffer old = frame;
                    frame = spare;
                    spare = old;
                }
                return frame.Pixels;
            }
            ReleaseFrame();
            try
            {
                memoryDc = CreateCompatibleDC(source);
                if (memoryDc == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                stride = (width * 3 + 3) & ~3;
                frame = new CaptureBuffer(source, width, height, stride);
                spare = new CaptureBuffer(source, width, height, stride);
                originalBitmap = SelectObject(memoryDc, frame.Dib);
                if (originalBitmap == IntPtr.Zero) throw new IOException("无法选择桌面画面缓冲区。");
                return frame.Pixels;
            }
            catch { ReleaseFrame(); throw; }
        }

        internal static Size CaptureSize(Size source, Size maxSize)
        {
            if (source.Width < 1 || source.Height < 1) throw new IOException("主显示器不可用。");
            int maxWidth = DesktopProtocol.MaxDimension, maxHeight = DesktopProtocol.MaxDimension;
            if (!maxSize.IsEmpty)
            {
                if (maxSize.Width < 1 || maxSize.Height < 1) throw new ArgumentOutOfRangeException("maxSize");
                maxWidth = Math.Min(maxWidth, maxSize.Width);
                maxHeight = Math.Min(maxHeight, maxSize.Height);
            }
            double scale = Math.Min(1, Math.Min((double)maxWidth / source.Width, (double)maxHeight / source.Height));
            scale = Math.Min(scale, Math.Sqrt(DesktopProtocol.MaxPixels / ((double)source.Width * source.Height)));
            int width = Math.Max(1, (int)Math.Round(source.Width * scale));
            int height = Math.Max(1, (int)Math.Round(source.Height * scale));
            return new Size(width, Math.Min(height, DesktopProtocol.MaxPixels / width));
        }

        internal bool FastScale(long now)
        {
            return needsDetail && now - lastMotionAt < DetailDelay;
        }

        internal void RequestFrame() { previousSize = Size.Empty; needsDetail = false; }

        // "100%" is an explicit pixel-for-pixel request. Only a fitted view
        // may temporarily trade pixels for lower latency during broad motion.
        internal static Size MotionSize(Size full, Size viewport, int pressure)
        {
            if (viewport.IsEmpty || viewport == new Size(DesktopProtocol.MaxDimension, DesktopProtocol.MaxDimension))
                return full;
            int pixels = pressure == 0 ? 1920 * 1080 : pressure == 1 ? 1600 * 900 :
                pressure == 2 ? 1280 * 720 : 960 * 540;
            if (full.Width * full.Height <= pixels) return full;
            double scale = Math.Sqrt((double)pixels / (full.Width * full.Height));
            return new Size(Math.Max(1, (int)Math.Round(full.Width * scale)),
                Math.Max(1, (int)Math.Round(full.Height * scale)));
        }

        private Size PrepareSample(IntPtr source, Size screen, Size viewport, int pressure, long now)
        {
            Size full = CaptureSize(screen, viewport);
            if (full != lastTarget || viewport != lastViewport)
            {
                RequestFrame();
                lastTarget = full;
                lastViewport = viewport;
            }
            bool preview = FastScale(now);
            Size target = preview ? MotionSize(full, viewport, pressure) : full;
            PrepareFrame(source, target.Width, target.Height);
            // Reallocating the pair of DIBs resets the comparison baseline.
            // Keep the motion deadline across that resize, or every second
            // sample would jump back to the expensive full-size image.
            if (preview) needsDetail = true;
            return target;
        }

        public bool Capture(MemoryStream jpeg, Size maxSize, out int width, out int height, IntPtr transferWindow,
            int pressure, bool pointerLayer)
        {
            HostDesktop.RequireAvailable();
            if (pointerLayer != separatePointer)
            {
                // The first clean desktop replaces any pointer baked into a legacy frame.
                // Never compare across modes, even if the old pointer was hidden.
                RequestFrame();
                separatePointer = pointerLayer;
            }
            Rectangle screen = Screen.PrimaryScreen.Bounds;
            IntPtr source = GetDC(IntPtr.Zero);
            if (source == IntPtr.Zero) throw new IOException("无法读取主显示器。");
            long now = Stopwatch.GetTimestamp();
            try
            {
                Size size = Sample(source, screen, maxSize, pressure, now);
                width = size.Width;
                height = size.Height;
                if (!pointerLayer) PaintCursor(memoryDc, screen, (double)width / screen.Width, transferWindow);
            }
            finally { ReleaseDC(IntPtr.Zero, source); }
            return EncodePreparedFrame(jpeg, now, pressure);
        }

        // Use one timestamp for scaling and encoding. Crossing the detail deadline
        // during a blit must not mark a fast sample as the final filtered frame.
        internal Size Sample(IntPtr source, Rectangle screen, Size viewport, int pressure, long now)
        {
            Size target = PrepareSample(source, screen.Size, viewport, pressure, now);
            const uint copy = 0x40cc0020; // SRCCOPY | CAPTUREBLT
            bool copied;
            if (target == screen.Size)
                copied = BitBlt(memoryDc, 0, 0, target.Width, target.Height, source, screen.X, screen.Y, copy);
            else
            {
                // Restore filtered text after motion stops.
                bool fast = FastScale(now);
                SetStretchBltMode(memoryDc, fast ? 3 : 4);
                if (!fast) SetBrushOrgEx(memoryDc, 0, 0, IntPtr.Zero);
                copied = StretchBlt(memoryDc, 0, 0, target.Width, target.Height, source, screen.X, screen.Y,
                    screen.Width, screen.Height, copy);
            }
            if (!copied) throw new Win32Exception(Marshal.GetLastWin32Error());
            return target;
        }

        internal bool EncodePreparedFrame(MemoryStream jpeg, long now, int pressure)
        {
            if (!GdiFlush()) throw new IOException("无法完成本帧的桌面采集。");
            return EncodeChangedFrame(jpeg, frame.Pixels, stride, frame.Image, now, pressure);
        }

        internal bool EncodePreparedFrame(MemoryStream jpeg, long now, bool slowLink)
        {
            return EncodePreparedFrame(jpeg, now, slowLink ? 1 : 0);
        }

        // A hover highlight or a blinking caret is a real change, but it shouldn't
        // switch the whole desktop to the fast scaling filter. Probe a bounded grid
        // only to choose quality. The exact comparison below still catches every pixel.
        private bool BroadChange(IntPtr source, int rowBytes, Size size)
        {
            int columns = Math.Min(size.Width, 32), rows = Math.Min(size.Height, 18);
            int budget = columns * rows / 16;
            int span = Math.Min(32, size.Width / columns);
            UIntPtr length = new UIntPtr((uint)(span * 3));
            for (int y = 0; y < rows; y++)
            {
                int line = ((2 * y + 1) * size.Height / (2 * rows)) * rowBytes;
                for (int x = 0; x < columns; x++)
                {
                    int offset = line + ((2 * x + 1) * size.Width / (2 * columns) - span / 2) * 3;
                    if (memcmp(IntPtr.Add(previousPixels, offset), IntPtr.Add(source, offset), length) != 0 &&
                        --budget < 0) return true;
                }
            }
            return false;
        }

        internal bool EncodeChangedFrame(MemoryStream jpeg, IntPtr source, int rowBytes, Bitmap image, long now,
            bool slowLink = false)
        {
            return EncodeChangedFrame(jpeg, source, rowBytes, image, now, slowLink ? 1 : 0);
        }

        internal bool EncodeChangedFrame(MemoryStream jpeg, IntPtr source, int rowBytes, Bitmap image, long now,
            int pressure)
        {
            int bytes = checked(rowBytes * image.Height);
            UIntPtr length = new UIntPtr(checked((uint)bytes));
            // Keep full chroma while moving. Refine the last frame once after motion
            // stops, then return to the five-second keepalive on an idle desktop.
            long elapsed = now - lastEncodedAt;
            bool sameSize = previousPixels != IntPtr.Zero && image.Size == previousSize && previousLength == bytes;
            bool unchanged = sameSize && memcmp(previousPixels, source, length) == 0;
            bool fast = FastScale(now);
            if (unchanged && (needsDetail ? fast : elapsed < RefreshInterval)) return false;
            // Switching back to filtered scaling itself changes many pixels. Don't
            // mistake the refinement for motion, or keep it waiting on small updates.
            bool moving = sameSize && !unchanged && elapsed < DetailDelay && (!needsDetail || fast) &&
                BroadChange(source, rowBytes, image.Size);
            if (moving) lastMotionAt = now;
            moving |= fast;
            if (encoder == null) encoder = new DesktopJpegEncoder();
            encoder.Encode(jpeg, source, rowBytes, image, moving ? 1 + Math.Min(3, pressure) : 0);
            needsDetail = moving;
            if (frame != null && source == frame.Pixels) previousPixels = source;
            else
            {
                // External bitmaps can be modified immediately by their owner.
                if (copyLength != bytes)
                {
                    IntPtr next = Marshal.AllocHGlobal(bytes);
                    if (externalCopy != IntPtr.Zero) Marshal.FreeHGlobal(externalCopy);
                    externalCopy = next;
                    copyLength = bytes;
                }
                if (!unchanged || previousPixels != externalCopy) memcpy(externalCopy, source, length);
                previousPixels = externalCopy;
            }
            previousLength = bytes;
            previousSize = image.Size;
            lastEncodedAt = now;
            return true;
        }

        private void ReleaseFrame()
        {
            if (originalBitmap != IntPtr.Zero) { SelectObject(memoryDc, originalBitmap); originalBitmap = IntPtr.Zero; }
            if (memoryDc != IntPtr.Zero) { DeleteDC(memoryDc); memoryDc = IntPtr.Zero; }
            if (frame != null) { frame.Dispose(); frame = null; }
            if (spare != null) { spare.Dispose(); spare = null; }
            if (externalCopy != IntPtr.Zero) { Marshal.FreeHGlobal(externalCopy); externalCopy = IntPtr.Zero; }
            previousPixels = IntPtr.Zero;
            previousLength = copyLength = 0;
            needsDetail = false;
        }

        public void Dispose()
        {
            ReleaseFrame();
            if (encoder != null) encoder.Dispose();
        }
    }

    internal sealed class HostInput
    {
        // Identify the desktop session that generated a Win32 input message. A
        // physical click at the same location must still open the host's own UI.
        private const int TagPrefix = 0x4c540000;
        private static int nextSession;
        public readonly IntPtr MessageTag = (IntPtr)(TagPrefix | (Interlocked.Increment(ref nextSession) & 0xffff));

        [DllImport("user32.dll")]
        private static extern IntPtr GetMessageExtraInfo();

        internal static IntPtr RemoteMessageTag()
        {
            IntPtr tag = GetMessageExtraInfo();
            return (tag.ToInt64() & ~0xffffL) == TagPrefix ? tag : IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeMouse
        {
            public int X, Y, Data;
            public uint Flags, Time;
            public IntPtr Extra;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct NativeKey
        {
            public ushort VirtualKey, ScanCode;
            public uint Flags, Time;
            public IntPtr Extra;
        }
        [StructLayout(LayoutKind.Explicit)]
        private struct NativeEvent
        {
            [FieldOffset(0)] public NativeMouse Mouse;
            [FieldOffset(0)] public NativeKey Key;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct NativeInput
        {
            public uint Type;
            public NativeEvent Event;
        }
        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint count, ref NativeInput input, int size);

        private readonly HashSet<int> keys = new HashSet<int>();
        private readonly HashSet<int> buttons = new HashSet<int>();
        private readonly object gate = new object();
        private bool closed, paused;

        private bool Key(int value, bool down)
        {
            bool extended = (value >= 0x21 && value <= 0x28) || value == 0x2c || value == 0x2d ||
                value == 0x2e || (value >= 0x5b && value <= 0x5d) || value == 0x6f ||
                value == 0x90 || value == 0xa3 || value == 0xa5;
            NativeInput input = new NativeInput { Type = 1 };
            input.Event.Key.VirtualKey = (ushort)value;
            input.Event.Key.Extra = MessageTag;
            input.Event.Key.Flags = (extended ? 1u : 0u) | (down ? 0u : 2u);
            return SendInput(1, ref input, Marshal.SizeOf(typeof(NativeInput))) == 1;
        }

        private bool Mouse(uint flags, int data, int x = 0, int y = 0)
        {
            NativeInput input = new NativeInput();
            input.Event.Mouse.X = x;
            input.Event.Mouse.Y = y;
            input.Event.Mouse.Flags = flags;
            input.Event.Mouse.Data = data;
            input.Event.Mouse.Extra = MessageTag;
            return SendInput(1, ref input, Marshal.SizeOf(typeof(NativeInput))) == 1;
        }

        private static uint ButtonFlag(int value, bool down)
        {
            if (value == 1) return down ? 0x02u : 0x04u;
            if (value == 2) return down ? 0x08u : 0x10u;
            return down ? 0x20u : 0x40u;
        }

        // The wire includes both endpoints. Win32 divides the absolute range into
        // pixel-sized bins. Aim at the centre of the selected primary-screen pixel.
        internal static int AbsolutePixel(int coordinate, int pixels)
        {
            long pixel = (coordinate * (long)(pixels - 1) + 32767) / 65535;
            return (int)((2 * pixel + 1) * 32768 / pixels);
        }

        private void Release()
        {
            // Retry failed key-up or button-up events on the next reset or disconnect.
            keys.RemoveWhere(key => Key(key, false));
            buttons.RemoveWhere(button => Mouse(ButtonFlag(button, false), 0));
        }

        public void Close()
        {
            lock (gate)
            {
                closed = true;
                Release();
            }
        }

        public void SetPaused(bool value)
        {
            lock (gate)
            {
                if (closed || paused == value) return;
                paused = value;
                if (paused) Release();
            }
        }

        public void Apply(DesktopInput input)
        {
            lock (gate)
            {
                if (closed) throw new OperationCanceledException();
                if (paused && input.Kind != InputKind.ReleaseAll) return;
                HostDesktop.RequireAvailable();
                if (input.Kind == InputKind.ReleaseAll)
                {
                    Release();
                    return;
                }
                if (input.Kind == InputKind.KeyDown || input.Kind == InputKind.KeyUp)
                {
                    bool down = input.Kind == InputKind.KeyDown;
                    if ((down || keys.Contains(input.Value)) && Key(input.Value, down))
                    {
                        if (down) keys.Add(input.Value);
                        else keys.Remove(input.Value);
                    }
                    return;
                }
                // MOVE | ABSOLUTE targets the primary monitor, the same display as capture.
                // Position and button/wheel travel in one event, including at mixed DPI.
                uint flags = 0x0001 | 0x8000;
                bool downButton = input.Kind == InputKind.ButtonDown;
                bool button = downButton || input.Kind == InputKind.ButtonUp;
                if (button)
                {
                    if (!downButton && !buttons.Contains(input.Value)) return;
                    flags |= ButtonFlag(input.Value, downButton);
                }
                bool wheel = input.Kind == InputKind.Wheel;
                if (wheel) flags |= 0x0800;
                Size screen = Screen.PrimaryScreen.Bounds.Size;
                if (Mouse(flags, wheel ? input.Value : 0, AbsolutePixel(input.X, screen.Width),
                    AbsolutePixel(input.Y, screen.Height)) && button)
                {
                    if (downButton) buttons.Add(input.Value);
                    else buttons.Remove(input.Value);
                }
            }
        }
    }
}
