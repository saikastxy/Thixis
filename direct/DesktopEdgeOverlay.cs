using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace LanDesktop.Direct
{
    // Four independent, non-activating strips leave the desktop interior entirely
    // unobstructed. The owner calls Update on its UI thread, even when minimized.
    internal sealed class DesktopEdgeOverlay : IDisposable
    {
        private readonly Timer animation = new Timer { Interval = 33 };
        private readonly Strip[] strips = new Strip[4];
        private DesktopEdgeArt art;
        private Rectangle screen;
        private float scale;
        private DesktopPresence presence;
        private DesktopEdgeStyle style;
        private bool excluded, disposed;
        private long retryAt;

        public DesktopEdgeOverlay()
        {
            animation.Tick += delegate { if (art != null) Draw(DesktopEdgeStyle.Turns); };
        }

        public void Update(DesktopPresence state)
        {
            if (disposed) return;
            if (state == null || state.Active == 0)
            {
                if (art != null) Release();
                return;
            }
            if (Stopwatch.GetTimestamp() < retryAt) return;
            try
            {
                Screen primary = Screen.PrimaryScreen;
                Rectangle bounds = primary == null ? Rectangle.Empty : primary.Bounds;
                if (bounds.Width < 3 || bounds.Height < 3) { Release(); return; }
                float dpiScale;
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) dpiScale = g.DpiX / 96f;
                if (art == null || bounds != screen || dpiScale != scale ||
                    Array.Exists(strips, strip => strip.Handle == IntPtr.Zero))
                {
                    Release();
                    screen = bounds;
                    scale = dpiScale;
                    art = new DesktopEdgeArt(bounds.Size, scale);
                    for (int i = 0; i < strips.Length; i++)
                    {
                        Rectangle box = art.Bounds[i];
                        box.Offset(screen.Location);
                        strips[i] = new Strip();
                        strips[i].Create(box);
                    }
                }
                bool first = style == null;
                bool changed = first || state.Manual != presence.Manual || state.Agents != presence.Agents;
                if (changed)
                {
                    presence = state;
                    style = new DesktopEdgeStyle(state);
                }
                bool rotate = style.Colors.Length > 1 && (first || excluded) && Thixis.Motion;
                if (rotate == animation.Enabled && !changed) return;
                if (!Draw(rotate ? DesktopEdgeStyle.Turns : 0)) return;
                if (first)
                {
                    // A visible fallback is still useful locally. Freeze it if
                    // CAPTUREBLT could otherwise turn a quiet desktop into video.
                    excluded = ExcludeFromCapture();
                    if (rotate && !excluded && !Draw(0)) return;
                    foreach (Strip strip in strips) strip.Show();
                }
                animation.Enabled = rotate && excluded;
            }
            catch (ExternalException) { RetryLater(); }
        }

        private bool Draw(double turns)
        {
            art.Render(style.Colors, turns, style.Dotted);
            for (int i = 0; i < strips.Length; i++)
            {
                if (strips[i].Present(art, i)) continue;
                RetryLater();
                return false;
            }
            return true;
        }

        private void RetryLater()
        {
            Release();
            retryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
        }

        private void Release()
        {
            animation.Stop();
            for (int i = 0; i < strips.Length; i++)
            {
                if (strips[i] != null) strips[i].Dispose();
                strips[i] = null;
            }
            if (art != null) art.Dispose();
            art = null;
            style = null;
            presence = null;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Release();
            animation.Dispose();
        }

        private sealed class Strip : NativeWindow, IDisposable
        {
            private IntPtr dc, bitmap, original, pixels;
            private Point position;
            private Size size;

            public void Create(Rectangle box)
            {
                position = box.Location;
                size = box.Size;
                const int Layered = 0x80000, Transparent = 0x20, ToolWindow = 0x80, NoActivate = 0x8000000;
                CreateHandle(new CreateParams {
                    Style = unchecked((int)0x80000000), // WS_POPUP
                    ExStyle = Layered | Transparent | ToolWindow | NoActivate,
                    X = box.X, Y = box.Y, Width = box.Width, Height = box.Height
                });
                dc = CreateCompatibleDC(IntPtr.Zero);
                if (dc == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                var info = new BitmapInfo { Size = 40, Width = box.Width, Height = -box.Height,
                    Planes = 1, BitCount = 32 };
                bitmap = CreateDIBSection(dc, ref info, 0, out pixels, IntPtr.Zero, 0);
                if (bitmap == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                original = SelectObject(dc, bitmap);
                if (original == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            public bool Present(DesktopEdgeArt image, int index)
            {
                image.CopyTo(index, pixels);
                var source = Point.Empty;
                var blend = new Blend { Alpha = 255, Format = 1 }; // AC_SRC_OVER, AC_SRC_ALPHA
                return UpdateLayeredWindow(Handle, IntPtr.Zero, ref position, ref size, dc,
                    ref source, 0, ref blend, 2); // ULW_ALPHA
            }

            public void Show()
            {
                // HWND_TOPMOST; SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE | SWP_SHOWWINDOW
                if (!SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x53))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x84) { m.Result = new IntPtr(-1); return; } // HTTRANSPARENT
                if (m.Msg == 0x21) { m.Result = new IntPtr(3); return; } // MA_NOACTIVATE
                base.WndProc(ref m);
            }

            public void Dispose()
            {
                if (Handle != IntPtr.Zero) DestroyHandle();
                if (original != IntPtr.Zero) SelectObject(dc, original);
                if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
                if (dc != IntPtr.Zero) DeleteDC(dc);
                original = bitmap = dc = pixels = IntPtr.Zero;
            }
        }

        // Before Windows 10 2004 WDA_EXCLUDEFROMCAPTURE behaves like WDA_MONITOR,
        // leaving opaque black rectangles. Environment.OSVersion can be masked
        // by compatibility settings, so read the native OSVERSIONINFOW build.
        private bool ExcludeFromCapture()
        {
            var version = new VersionInfo { Size = 276 };
            if (RtlGetVersion(ref version) != 0 || version.Build < 19041) return false;
            for (int i = 0; i < strips.Length; i++)
            {
                if (SetWindowDisplayAffinity(strips[i].Handle, 0x11)) continue;
                // Never leave a partial outline on a captured desktop.
                for (int j = 0; j < i; j++) SetWindowDisplayAffinity(strips[j].Handle, 0);
                return false;
            }
            return true;
        }

        [StructLayout(LayoutKind.Sequential, Size = 276)]
        private struct VersionInfo { public uint Size, Major, Minor, Build; }
        [StructLayout(LayoutKind.Sequential, Size = 40)]
        private struct BitmapInfo { public uint Size; public int Width, Height; public ushort Planes, BitCount; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Blend { public byte Operation, Flags, Alpha, Format; }

        [DllImport("ntdll.dll")]
        private static extern int RtlGetVersion(ref VersionInfo version);
        [DllImport("user32.dll")]
        private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")]
        private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr target, ref Point position,
            ref Size size, IntPtr dc, ref Point source, uint key, ref Blend blend, uint flags);
        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateCompatibleDC(IntPtr source);
        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage,
            out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr SelectObject(IntPtr dc, IntPtr value);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr value);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr dc);
    }
}
