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
        private const int Bgr = 1, FullChroma = 0;
        private const DllImportSearchPath CodecPath = DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32;
        private IntPtr compressor, output;
        private uint capacity;
        private int qualityIndex;
        private readonly ImageCodecInfo fallback;

        [DllImport("turbojpeg.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(CodecPath)]
        private static extern IntPtr tjInitCompress();
        [DllImport("turbojpeg.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(CodecPath)]
        private static extern int tjCompress2(IntPtr handle, IntPtr source, int width, int pitch, int height,
            int pixelFormat, ref IntPtr destination, ref uint size, int sampling, int quality, int flags);
        [DllImport("turbojpeg.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(CodecPath)]
        private static extern void tjFree(IntPtr buffer);
        [DllImport("turbojpeg.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(CodecPath)]
        private static extern int tjDestroy(IntPtr handle);

        public DesktopJpegEncoder()
        {
            try { compressor = tjInitCompress(); }
            catch (DllNotFoundException) { }
            catch (BadImageFormatException) { }
            catch (EntryPointNotFoundException) { }
            if (compressor == IntPtr.Zero)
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
                uint size;
                if (compressor != IntPtr.Zero)
                {
                    size = capacity;
                    if (tjCompress2(compressor, pixels, frame.Width, stride, frame.Height,
                        Bgr, ref output, ref size, FullChroma, Qualities[level], 0) != 0)
                        throw new IOException("无法编码桌面 JPEG 画面。");
                    capacity = Math.Max(capacity, size);
                    if (size <= DesktopProtocol.MaxFrameBytes)
                    {
                        jpeg.SetLength(size);
                        Marshal.Copy(output, jpeg.GetBuffer(), 0, (int)size);
                        jpeg.Position = size;
                    }
                }
                else
                {
                    jpeg.SetLength(0);
                    using (EncoderParameters options = new EncoderParameters(1))
                    {
                        options.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)Qualities[level]);
                        frame.Save(jpeg, fallback, options);
                    }
                    size = checked((uint)jpeg.Length);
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
            if (output != IntPtr.Zero) { tjFree(output); output = IntPtr.Zero; }
            if (compressor != IntPtr.Zero) { tjDestroy(compressor); compressor = IntPtr.Zero; }
        }
    }

    internal sealed class DesktopCapture : IDisposable
    {
        private readonly DesktopJpegEncoder encoder = new DesktopJpegEncoder();
        private Bitmap frame;
        private IntPtr memoryDc, dib, originalBitmap, pixels;
        private int stride;
        private IntPtr previousPixels;
        private int previousLength;
        private Size previousSize;
        private long lastEncodedAt;
        private bool needsDetail;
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
        }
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
            finally
            {
                if (icon.Mask != IntPtr.Zero) DeleteObject(icon.Mask);
                if (icon.Color != IntPtr.Zero) DeleteObject(icon.Color);
            }
        }

        internal static bool PaintCapturedCursor(IntPtr dc, Rectangle screen, double scale, Point position,
            IntPtr cursor, IntPtr transferWindow)
        {
            if (!screen.Contains(position)) return false;
            if (DrawCursor(dc, screen, scale, position, cursor)) return true;
            // Some Windows sessions report a suppressed or empty cursor. Keep the
            // pointer visible over our own transfer UI without changing other apps.
            if (transferWindow == IntPtr.Zero ||
                GetAncestor(WindowFromPoint(position), 2 /* GA_ROOT */) != transferWindow) return false;
            return DrawCursor(dc, screen, scale, position, Cursors.Arrow.Handle);
        }

        private static void PaintCursor(IntPtr dc, Rectangle screen, double scale, IntPtr transferWindow)
        {
            var cursor = new CursorInfo { Size = Marshal.SizeOf(typeof(CursorInfo)) };
            bool valid = GetCursorInfo(ref cursor);
            if (!valid && (transferWindow == IntPtr.Zero || !GetCursorPos(out cursor.Position))) return;
            PaintCapturedCursor(dc, screen, scale, cursor.Position,
                valid && (cursor.Flags & 1) != 0 ? cursor.Handle : IntPtr.Zero, transferWindow);
        }

        private void PrepareFrame(IntPtr source, int width, int height)
        {
            if (frame != null && frame.Width == width && frame.Height == height) return;
            ReleaseFrame();
            try
            {
                memoryDc = CreateCompatibleDC(source);
                if (memoryDc == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                // A negative height gives GDI and GDI+ the same top-down pixel order.
                var info = new BitmapInfoHeader { Size = (uint)Marshal.SizeOf(typeof(BitmapInfoHeader)),
                    Width = width, Height = -height, Planes = 1, BitCount = 24 };
                dib = CreateDIBSection(source, ref info, 0, out pixels, IntPtr.Zero, 0);
                if (dib == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                originalBitmap = SelectObject(memoryDc, dib);
                if (originalBitmap == IntPtr.Zero) throw new IOException("无法选择桌面画面缓冲区。");
                stride = (width * 3 + 3) & ~3;
                frame = new Bitmap(width, height, stride, PixelFormat.Format24bppRgb, pixels);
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
            return needsDetail && now - lastEncodedAt < DetailDelay;
        }

        public bool Capture(MemoryStream jpeg, Size maxSize, out int width, out int height, IntPtr transferWindow,
            bool slowLink)
        {
            HostDesktop.RequireAvailable();
            Rectangle screen = Screen.PrimaryScreen.Bounds;
            Size target = CaptureSize(screen.Size, maxSize);
            width = target.Width;
            height = target.Height;
            // Use one timestamp for scaling and encoding. Crossing the detail deadline
            // during a blit must not mark a fast sample as the final filtered frame.
            long now = Stopwatch.GetTimestamp();
            IntPtr source = GetDC(IntPtr.Zero);
            if (source == IntPtr.Zero) throw new IOException("无法读取主显示器。");
            try
            {
                PrepareFrame(source, width, height);
                const uint copy = 0x40cc0020; // SRCCOPY | CAPTUREBLT
                bool copied;
                if (width == screen.Width && height == screen.Height)
                    copied = BitBlt(memoryDc, 0, 0, width, height, source, screen.X, screen.Y, copy);
                else
                {
                    // HALFTONE visits every source pixel. During continuous motion use
                    // COLORONCOLOR, then restore filtered text once the image settles.
                    bool fast = FastScale(now);
                    SetStretchBltMode(memoryDc, fast ? 3 : 4);
                    if (!fast) SetBrushOrgEx(memoryDc, 0, 0, IntPtr.Zero);
                    copied = StretchBlt(memoryDc, 0, 0, width, height, source, screen.X, screen.Y,
                        screen.Width, screen.Height, copy);
                }
                if (!copied) throw new Win32Exception(Marshal.GetLastWin32Error());
                PaintCursor(memoryDc, screen, (double)width / screen.Width, transferWindow);
                if (!GdiFlush()) throw new IOException("无法完成本帧的桌面采集。");
            }
            finally { ReleaseDC(IntPtr.Zero, source); }
            return EncodeChangedFrame(jpeg, pixels, stride, frame, now, slowLink);
        }

        internal bool EncodeChangedFrame(MemoryStream jpeg, IntPtr source, int rowBytes, Bitmap image, long now,
            bool slowLink = false)
        {
            int bytes = checked(rowBytes * image.Height);
            UIntPtr length = new UIntPtr(checked((uint)bytes));
            // Keep full chroma while moving. Refine the last frame once after motion
            // stops, then return to the five-second keepalive on an idle desktop.
            long elapsed = now - lastEncodedAt;
            bool sameSize = previousPixels != IntPtr.Zero && image.Size == previousSize && previousLength == bytes;
            bool unchanged = sameSize && memcmp(previousPixels, source, length) == 0;
            if (unchanged && elapsed < (needsDetail ? DetailDelay : RefreshInterval)) return false;
            bool moving = sameSize && !unchanged && elapsed < DetailDelay;
            encoder.Encode(jpeg, source, rowBytes, image, moving ? (slowLink ? 2 : 1) : 0);
            needsDetail = moving;
            if (previousLength != bytes)
            {
                IntPtr next = Marshal.AllocHGlobal(bytes);
                if (previousPixels != IntPtr.Zero) Marshal.FreeHGlobal(previousPixels);
                previousPixels = next;
                previousLength = bytes;
            }
            if (!unchanged) memcpy(previousPixels, source, length);
            previousSize = image.Size;
            lastEncodedAt = now;
            return true;
        }

        private void ReleaseFrame()
        {
            if (frame != null) { frame.Dispose(); frame = null; }
            if (originalBitmap != IntPtr.Zero) { SelectObject(memoryDc, originalBitmap); originalBitmap = IntPtr.Zero; }
            if (memoryDc != IntPtr.Zero) { DeleteDC(memoryDc); memoryDc = IntPtr.Zero; }
            if (dib != IntPtr.Zero) { DeleteObject(dib); dib = IntPtr.Zero; }
            if (previousPixels != IntPtr.Zero) { Marshal.FreeHGlobal(previousPixels); previousPixels = IntPtr.Zero; }
            previousLength = 0;
            needsDetail = false;
            pixels = IntPtr.Zero;
        }

        public void Dispose()
        {
            ReleaseFrame();
            encoder.Dispose();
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
