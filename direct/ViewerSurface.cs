using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using LanDesktop.Direct;

namespace LanDesktop.Controller
{
    internal sealed class ViewerSurface : ScrollableControl
    {
        private readonly Action<DesktopInput> send;
        private Bitmap desktop;
        private DesktopPointer pointer;
        private Bitmap pointerImage;
        private byte[] pointerPixels;
        internal readonly GlassToolbar Tools;
        private MouseButtons pressed;
        private readonly Stopwatch rateWindow = new Stopwatch();
        private bool newFrame;
        private int paintedFrames;
        private int? paintRate;
        private bool originalPixels;
        private bool localDialogOpen;
        private bool resetKeyHeld;
        private DesktopAccess access = DesktopAccess.Single;
        private DesktopPresence presence;
        private DesktopEdgeStyle edgeStyle;
        private DesktopEdgeArt edge;
        private Size edgeSize;
        private int edgeDpi;
        private bool edgeDirty;
        private readonly Timer edgeClock = new Timer { Interval = 33 };

        public ViewerSurface(Action<DesktopInput> sendInput, Action<GlassAction> tools = null)
        {
            send = sendInput;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
            ImeMode = ImeMode.Disable;
            BackColor = Art.Gray(26);
            AccessibleName = "被控端当前桌面";
            edgeClock.Tick += delegate {
                Form owner = FindForm();
                if (edge == null || !Visible || (owner != null && owner.WindowState == FormWindowState.Minimized)) return;
                edgeDirty = true;
                Rectangle view = Rectangle.Intersect(ClientRectangle, FrameBounds);
                foreach (Rectangle strip in edge.Bounds)
                {
                    Rectangle area = strip;
                    area.Offset(view.Location);
                    Invalidate(area);
                }
            };
            if (tools != null)
            {
                Tools = new GlassToolbar(this, tools);
                Tools.Refit();
                BackColor = Thixis.Canvas;
            }
        }

        internal DesktopPresence Presence
        {
            get { return presence; }
            set
            {
                if (presence == value) return;
                presence = value;
                edgeStyle = value == null || value.Active == 0 ? null : new DesktopEdgeStyle(value);
                edgeClock.Enabled = edgeStyle != null && edgeStyle.Colors.Length > 1 && Thixis.Motion;
                edgeDirty = true;
                if (edgeStyle == null) ClearEdge();
                if (Tools != null) Tools.Refit();
                Invalidate();
            }
        }

        private void ClearEdge()
        {
            if (edge != null) edge.Dispose();
            edge = null;
        }

        private void PaintEdge(Graphics g, Rectangle frame, Rectangle damage)
        {
            if (edgeStyle == null) return;
            // In 100% mode the desktop can extend past the scrollbars. Keep the
            // indicator on the visible edges and all hit testing on FrameBounds.
            Rectangle view = Rectangle.Intersect(ClientRectangle, frame);
            if (view.Width < 3 || view.Height < 3) return;
            if (edge == null || edgeSize != view.Size || edgeDpi != DeviceDpi)
            {
                ClearEdge();
                edgeSize = view.Size;
                edgeDpi = DeviceDpi;
                edge = new DesktopEdgeArt(edgeSize, edgeDpi / 96f);
                edgeDirty = true;
            }
            if (edgeDirty)
            {
                edge.Render(edgeStyle.Colors, edgeClock.Enabled ? DesktopEdgeStyle.Turns : 0, edgeStyle.Dotted);
                edgeDirty = false;
            }
            for (int i = 0; i < edge.Bounds.Length; i++)
            {
                Rectangle area = edge.Bounds[i];
                area.Offset(view.Location);
                if (area.IntersectsWith(damage)) g.DrawImageUnscaled(edge.Strips[i], area.Location);
            }
        }

        internal DesktopAccess Access
        {
            get { return access; }
            set
            {
                if (access == value) return;
                bool inputChanged = access.ViewOnly != value.ViewOnly;
                access = value;
                // Another viewer joining must not cancel an ongoing shared drag.
                if (inputChanged)
                {
                    resetKeyHeld = false;
                    ClearInputState();
                }
                if (Tools != null) Tools.Refit();
                Invalidate();
            }
        }

        public bool OriginalPixels
        {
            get { return originalPixels; }
            set
            {
                if (originalPixels == value) return;
                ReleaseInput();
                originalPixels = value;
                AutoScrollPosition = Point.Empty;
                UpdateScrollArea();
                RefreshLocalCursor();
                Invalidate();
            }
        }

        internal Size RequestedViewport
        {
            get
            {
                const int max = DesktopProtocol.MaxDimension;
                if (originalPixels) return new Size(max, max);
                Size area = ClientSize;
                if (area.Width < 1 || area.Height < 1) return Size.Empty;
                return new Size(Math.Min(max, area.Width), Math.Min(max, area.Height));
            }
        }

        // Expose the painted actions to screen readers without taking keyboard
        // focus or intercepting shortcuts intended for the remote application.
        protected override AccessibleObject CreateAccessibilityInstance()
        {
            return Tools == null ? base.CreateAccessibilityInstance() : new ViewerPeer(this);
        }

        private sealed class ViewerPeer : ControlAccessibleObject
        {
            private readonly ViewerSurface surface;
            private readonly AccessibleObject[] children = new AccessibleObject[(int)GlassAction.Status + 1];
            public ViewerPeer(ViewerSurface owner) : base(owner)
            {
                surface = owner;
                for (int i = 1; i < children.Length; i++) children[i] = new ToolPeer(owner, (GlassAction)i);
            }
            public override int GetChildCount()
            {
                int count = 0;
                for (int i = 1; i < children.Length; i++)
                    if (!surface.Tools.BoundsOf((GlassAction)i).IsEmpty) count++;
                return count;
            }
            public override AccessibleObject GetChild(int index)
            {
                for (int i = 1; i < children.Length; i++)
                    if (!surface.Tools.BoundsOf((GlassAction)i).IsEmpty && index-- == 0) return children[i];
                return null;
            }
            public override AccessibleObject HitTest(int x, int y)
            {
                var hit = surface.Tools.Hit(surface.PointToClient(new Point(x, y)));
                return hit == GlassAction.None ? base.HitTest(x, y) : children[(int)hit];
            }
        }

        private sealed class ToolPeer : AccessibleObject
        {
            private readonly ViewerSurface surface;
            private readonly GlassAction action;
            public ToolPeer(ViewerSurface owner, GlassAction kind) { surface = owner; action = kind; }
            public override AccessibleObject Parent { get { return surface.AccessibilityObject; } }
            public override AccessibleRole Role { get { return AccessibleRole.PushButton; } }
            public override string Name { get { return surface.Tools.Description(action); } }
            public override string DefaultAction { get { return "点击"; } }
            public override Rectangle Bounds { get { return surface.RectangleToScreen(surface.Tools.BoundsOf(action)); } }
            public override void DoDefaultAction()
            {
                if (!surface.IsHandleCreated) return;
                surface.BeginInvoke((Action)delegate {
                    if (surface.Enabled && surface.Visible && !surface.localDialogOpen) surface.Tools.Run(action);
                });
            }
        }

        private void UpdateScrollArea()
        {
            // The backing store remains the size of the local window, even for a 4K desktop.
            AutoScrollMinSize = originalPixels && desktop != null ? desktop.Size : Size.Empty;
            AutoScroll = !AutoScrollMinSize.IsEmpty;
            if (Tools != null) Tools.Refit();
        }

        public void ShowFrame(Bitmap next)
        {
            Bitmap previous = ExchangeFrame(next);
            if (previous != null) previous.Dispose();
        }

        // UI thread only. Once the next image is installed the old bitmap can
        // safely return to the decoder, including when the window is resized.
        internal Bitmap ExchangeFrame(Bitmap next)
        {
            Bitmap previous = desktop;
            bool sizeChanged = (previous == null ? Size.Empty : previous.Size) !=
                (next == null ? Size.Empty : next.Size);
            desktop = next;
            newFrame = next != null;
            if (sizeChanged && Tools != null) BackColor = next == null ? Thixis.Canvas : Art.Gray(26);
            if (next == null)
            {
                ClearPointer();
                rateWindow.Reset();
                paintedFrames = 0;
                paintRate = null;
            }
            else if (!rateWindow.IsRunning) rateWindow.Start();
            if (sizeChanged)
            {
                UpdateScrollArea();
                RefreshLocalCursor();
            }
            Invalidate();
            return previous;
        }

        private void ClearPointer()
        {
            pointer = null;
            if (pointerImage != null) pointerImage.Dispose();
            pointerImage = null;
            pointerPixels = null;
        }

        private Rectangle PointerBounds(Rectangle frame)
        {
            if (pointer == null || pointer.Shape == null || frame.IsEmpty) return Rectangle.Empty;
            PointerShape shape = pointer.Shape;
            // Match Map's inclusive endpoints, even when a downscaled desktop
            // puts the last remote pixel less than half a display pixel from the edge.
            int x = (int)Math.Round(pointer.X * (frame.Width - 1.0) / Math.Max(1, pointer.ScreenWidth - 1));
            int y = (int)Math.Round(pointer.Y * (frame.Height - 1.0) / Math.Max(1, pointer.ScreenHeight - 1));
            double sx = (double)frame.Width / pointer.ScreenWidth, sy = (double)frame.Height / pointer.ScreenHeight;
            int w = Math.Max(1, (int)Math.Round(shape.Width * sx)), h = Math.Max(1, (int)Math.Round(shape.Height * sy));
            return new Rectangle(frame.X + x - Math.Min(w - 1, (int)Math.Round(shape.HotX * sx)),
                frame.Y + y - Math.Min(h - 1, (int)Math.Round(shape.HotY * sy)), w, h);
        }

        internal void ShowPointer(DesktopPointer next)
        {
            if (next != null && next.Matches(pointer)) return;
            Rectangle frame = FrameBounds, visible = Rectangle.Intersect(frame, ClientRectangle);
            Rectangle old = Rectangle.Intersect(PointerBounds(frame), visible);
            if (next == null || pointer == null || next.Shape != pointer.Shape) ClearPointer();
            pointer = next;
            Rectangle current = Rectangle.Intersect(PointerBounds(frame), visible);
            // Invalidate separately so a jump across the screen doesn't dirty
            // everything in between. Invalidate(Rectangle.Empty) means all pixels.
            // Cursor-only movement must not inflate the desktop FPS readout.
            if (old.Width > 0 && old.Height > 0) Invalidate(old);
            if (current != old && current.Width > 0 && current.Height > 0) Invalidate(current);
        }

        public int? ReadPaintRate()
        {
            double seconds = rateWindow.Elapsed.TotalSeconds;
            if (seconds >= 1)
            {
                paintRate = (int)Math.Round(paintedFrames / seconds);
                paintedFrames = 0;
                rateWindow.Restart();
            }
            return paintRate;
        }

        internal static Rectangle Fit(Size viewport, Size frame)
        {
            if (viewport.Width < 1 || viewport.Height < 1 || frame.Width < 1 || frame.Height < 1)
                return Rectangle.Empty;
            double scale = Math.Min((double)viewport.Width / frame.Width, (double)viewport.Height / frame.Height);
            int width = Math.Max(1, (int)Math.Round(frame.Width * scale));
            int height = Math.Max(1, (int)Math.Round(frame.Height * scale));
            return new Rectangle((viewport.Width - width) / 2, (viewport.Height - height) / 2, width, height);
        }

        internal Cursor LocalCursorAt(Point location)
        {
            if (Tools != null && !localDialogOpen && pressed == MouseButtons.None)
            {
                if (Tools.Hit(location) != GlassAction.None) return Cursors.Hand;
                if (Tools.Holding) return Cursor;
            }
            // The remote pointer is either a separate layer or part of a legacy frame.
            return PointerActive && ClientRectangle.Contains(location) && FrameBounds.Contains(location) ? null : Cursor;
        }

        // Windows can restore focus to the surface before reporting the viewer as the
        // active form. When the toolbar has focus, the active form still handles hover.
        private bool PointerActive { get { return !access.ViewOnly && !localDialogOpen && (Capture || Focused || FindForm() == Form.ActiveForm); } }

        internal Rectangle FrameBounds
        {
            get
            {
                if (desktop == null || ClientSize.Width == 0 || ClientSize.Height == 0) return Rectangle.Empty;
                if (!originalPixels) return Fit(ClientSize, desktop.Size);
                Point scroll = AutoScrollPosition;
                return new Rectangle(desktop.Width > ClientSize.Width ? scroll.X : (ClientSize.Width - desktop.Width) / 2,
                    desktop.Height > ClientSize.Height ? scroll.Y : (ClientSize.Height - desktop.Height) / 2,
                    desktop.Width, desktop.Height);
            }
        }

        protected override void OnScroll(ScrollEventArgs e)
        {
            base.OnScroll(e);
            if (Tools != null) Tools.Refit();
            RefreshLocalCursor();
            Invalidate();
        }

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(Point screenPoint);

        private void RefreshLocalCursor()
        {
            if (!IsHandleCreated) return;
            Point screenPoint = MousePosition;
            if (Capture || WindowFromPoint(screenPoint) == Handle)
                Cursor.Current = LocalCursorAt(PointToClient(screenPoint));
        }

        // At 100% the scroll bars can change the client area after SizeChanged.
        protected override void OnClientSizeChanged(EventArgs e)
        {
            base.OnClientSizeChanged(e);
            if (Tools != null) Tools.Refit();
            RefreshLocalCursor();
        }

        internal static bool Map(Rectangle visible, Point location, bool clamp, out Point position)
        {
            position = Point.Empty;
            if (visible.Width <= 0 || visible.Height <= 0 || (!clamp && !visible.Contains(location))) return false;
            int dx = Math.Max(0, Math.Min(visible.Width - 1, location.X - visible.X));
            int dy = Math.Max(0, Math.Min(visible.Height - 1, location.Y - visible.Y));
            position = new Point((int)Math.Round(dx * 65535.0 / Math.Max(1, visible.Width - 1)),
                (int)Math.Round(dy * 65535.0 / Math.Max(1, visible.Height - 1)));
            return true;
        }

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
        [DllImport("gdi32.dll")]
        private static extern int SetStretchBltMode(IntPtr dc, int mode);
        [DllImport("gdi32.dll")]
        private static extern int SaveDC(IntPtr dc);
        [DllImport("gdi32.dll")]
        private static extern bool RestoreDC(IntPtr dc, int saved);
        [DllImport("gdi32.dll")]
        private static extern int IntersectClipRect(IntPtr dc, int left, int top, int right, int bottom);
        [DllImport("gdi32.dll")]
        private static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, out Point previous);
        [DllImport("gdi32.dll")]
        private static extern int StretchDIBits(IntPtr dc, int x, int y, int width, int height,
            int sourceX, int sourceY, int sourceWidth, int sourceHeight, IntPtr pixels,
            ref BitmapInfoHeader info, uint usage, uint operation);

        internal static void PaintFrame(Graphics graphics, Bitmap bitmap, Rectangle visible, bool smooth = true,
            Rectangle? damage = null)
        {
            int width = bitmap.Width, height = bitmap.Height;
            if (damage.HasValue && visible.Size == bitmap.Size)
            {
                Rectangle part = Rectangle.Intersect(visible, damage.Value);
                if (part.Width <= 0 || part.Height <= 0) return;
                if ((long)part.Width * part.Height < (long)width * height / 4)
                {
                    // The fitted stream normally arrives at display resolution. Restore
                    // only these source pixels without locking or blitting the full DIB.
                    graphics.DrawImage(bitmap, part, part.X - visible.X, part.Y - visible.Y,
                        part.Width, part.Height, GraphicsUnit.Pixel);
                    return;
                }
            }
            PixelFormat format = bitmap.PixelFormat;
            bool packed32 = format == PixelFormat.Format32bppRgb || format == PixelFormat.Format32bppArgb ||
                format == PixelFormat.Format32bppPArgb;
            var info = new BitmapInfoHeader { Size = (uint)Marshal.SizeOf(typeof(BitmapInfoHeader)),
                Width = width, Planes = 1, BitCount = packed32 ? (ushort)32 : (ushort)24 };
            BitmapData data = bitmap.LockBits(new Rectangle(0, 0, width, height),
                ImageLockMode.ReadOnly, packed32 ? format : PixelFormat.Format24bppRgb);
            int copied;
            try
            {
                info.Height = data.Stride >= 0 ? -height : height;
                IntPtr pixels = data.Stride >= 0 ? data.Scan0 : IntPtr.Add(data.Scan0, data.Stride * (height - 1));
                IntPtr dc = graphics.GetHdc();
                int saved = SaveDC(dc);
                try
                {
                    // The double buffer's native DC need not inherit the GDI+ clip.
                    // Keep the full filter mapping but only blit the damaged pixels.
                    if (damage.HasValue && saved != 0)
                    {
                        Rectangle r = damage.Value;
                        IntersectClipRect(dc, r.Left, r.Top, r.Right, r.Bottom);
                    }
                    // No interpolation at 1:1. For a scaled view HALFTONE filters all contributing
                    // source pixels, so fine strokes do not disappear when the UI is busy.
                    if (visible.Width != width || visible.Height != height)
                    {
                        SetStretchBltMode(dc, smooth ? 4 : 3);
                        Point ignored;
                        if (smooth) SetBrushOrgEx(dc, 0, 0, out ignored);
                    }
                    copied = StretchDIBits(dc, visible.X, visible.Y, visible.Width, visible.Height,
                        0, 0, width, height, pixels, ref info, 0, 0xcc0020); // SRCCOPY
                }
                finally
                {
                    if (saved != 0) RestoreDC(dc, saved);
                    graphics.ReleaseHdc(dc);
                }
            }
            finally { bitmap.UnlockBits(data); }
            if (copied == 0 || copied == -1)
            {
                graphics.InterpolationMode = visible.Size == bitmap.Size ? InterpolationMode.NearestNeighbor :
                    InterpolationMode.HighQualityBilinear;
                graphics.PixelOffsetMode = PixelOffsetMode.Half;
                graphics.DrawImage(bitmap, visible, 0, 0, width, height, GraphicsUnit.Pixel);
            }
        }

        private void PaintPointer(Graphics graphics, Rectangle frame, Rectangle damage)
        {
            Rectangle box = PointerBounds(frame);
            if (box.IsEmpty || !box.IntersectsWith(damage)) return;
            PointerShape shape = pointer.Shape;
            // Reuse the sprite across position packets. Monochrome Windows
            // cursors can invert the pixels underneath them (e.g. an I-beam).
            if (pointerImage == null || pointerPixels != null)
            {
                if (pointerImage == null)
                    pointerImage = new Bitmap(shape.Width, shape.Height, PixelFormat.Format32bppPArgb);
                byte[] src = shape.Pixels;
                for (int i = 0; i < src.Length; i += 4)
                {
                    if (src[i + 3] != 0 || (src[i] | src[i + 1] | src[i + 2]) == 0) continue;
                    if (pointerPixels == null) pointerPixels = (byte[])src.Clone();
                    int x = pointer.X - shape.HotX + i / 4 % shape.Width;
                    int y = pointer.Y - shape.HotY + i / 4 / shape.Width;
                    if (x < 0 || y < 0 || x >= pointer.ScreenWidth || y >= pointer.ScreenHeight)
                    {
                        Array.Clear(pointerPixels, i, 4);
                        continue;
                    }
                    Color bg = desktop.GetPixel((int)((x + .5) * desktop.Width / pointer.ScreenWidth),
                        (int)((y + .5) * desktop.Height / pointer.ScreenHeight));
                    pointerPixels[i] = (byte)(bg.B ^ src[i]);
                    pointerPixels[i + 1] = (byte)(bg.G ^ src[i + 1]);
                    pointerPixels[i + 2] = (byte)(bg.R ^ src[i + 2]);
                    pointerPixels[i + 3] = 255;
                }
                BitmapData data = pointerImage.LockBits(new Rectangle(Point.Empty, pointerImage.Size),
                    ImageLockMode.WriteOnly, pointerImage.PixelFormat);
                try { Marshal.Copy(pointerPixels ?? src, 0, data.Scan0, src.Length); }
                finally { pointerImage.UnlockBits(data); }
            }
            GraphicsState state = graphics.Save();
            try
            {
                graphics.SetClip(frame, CombineMode.Intersect);
                if (box.Size == pointerImage.Size) graphics.DrawImageUnscaled(pointerImage, box.Location);
                else
                {
                    graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    graphics.PixelOffsetMode = PixelOffsetMode.Half;
                    graphics.DrawImage(pointerImage, box, 0, 0, shape.Width, shape.Height, GraphicsUnit.Pixel);
                }
            }
            finally { graphics.Restore(state); }
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // The frame is opaque. Skip clearing pixels we're about to cover,
            // but retain the normal background for margins and disconnects.
            if (desktop == null || !FrameBounds.Contains(e.ClipRectangle)) base.OnPaintBackground(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Rectangle visible = FrameBounds;
            if (desktop != null && visible.IntersectsWith(e.ClipRectangle))
            {
                // Expanding motion previews with HALFTONE can take longer
                // than the entire frame interval. Keep filtering for reductions.
                PaintFrame(e.Graphics, desktop, visible, smooth: visible.Width <= desktop.Width ||
                    visible.Height <= desktop.Height, damage: e.ClipRectangle);
                PaintEdge(e.Graphics, visible, e.ClipRectangle);
                PaintPointer(e.Graphics, visible, e.ClipRectangle);
                // Hover repaints must not contribute to the received frame rate.
                if (newFrame) { paintedFrames++; newFrame = false; }
            }
            if (Tools != null) Tools.Paint(e.Graphics, desktop, e.ClipRectangle);
        }

        internal bool MapPointer(Point location, bool clamp, out Point position)
        {
            Rectangle frame = FrameBounds;
            Rectangle visible = Rectangle.Intersect(ClientRectangle, frame);
            position = Point.Empty;
            if (visible.Width < 1 || visible.Height < 1) return false;
            if (clamp)
                location = new Point(Math.Max(visible.Left, Math.Min(visible.Right - 1, location.X)),
                    Math.Max(visible.Top, Math.Min(visible.Bottom - 1, location.Y)));
            return visible.Contains(location) && Map(frame, location, false, out position);
        }

        private bool Pointer(Point location, bool clamp, InputKind kind, int value)
        {
            Point position;
            if (!MapPointer(location, clamp, out position))
                return false;
            send(new DesktopInput(kind, position.X, position.Y, value));
            return true;
        }

        private static int ButtonCode(MouseButtons button)
        {
            switch (button)
            {
                case MouseButtons.Left: return 1;
                case MouseButtons.Right: return 2;
                case MouseButtons.Middle: return 3;
                default: return 0;
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (localDialogOpen) return;
            Focus();
            if (Tools != null && pressed == MouseButtons.None && Tools.Down(e)) return;
            if (access.ViewOnly) return;
            int value = ButtonCode(e.Button);
            if (value != 0 && Pointer(e.Location, false, InputKind.ButtonDown, value))
            {
                pressed |= e.Button;
                Capture = true;
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (Tools != null && Tools.Up(e))
            {
                if (!IsDisposed) RefreshLocalCursor();
                return;
            }
            if ((pressed & e.Button) == 0) return;
            if (!Pointer(e.Location, true, InputKind.ButtonUp, ButtonCode(e.Button)))
            {
                ReleaseInput();
                return;
            }
            pressed &= ~e.Button;
            if (pressed == MouseButtons.None)
            {
                Capture = false;
                RefreshLocalCursor();
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            // Windows skips WM_SETCURSOR while this control has captured a drag.
            if (Capture) Cursor.Current = LocalCursorAt(e.Location);
            if (Tools != null && !localDialogOpen && pressed == MouseButtons.None && Tools.Move(e.Location))
            {
                Cursor.Current = LocalCursorAt(e.Location);
                return;
            }
            if (PointerActive) Pointer(e.Location, pressed != MouseButtons.None, InputKind.Move, 0);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (Tools != null && !Tools.Holding) Tools.Cancel();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (Tools != null && pressed == MouseButtons.None &&
                (Tools.Holding || Tools.Hit(e.Location) != GlassAction.None))
            {
                var wheel = e as HandledMouseEventArgs;
                if (wheel != null) wheel.Handled = true;
                return;
            }
            // Keep wheel events on remote applications. The local scroll bars pan the 1:1 view.
            if (PointerActive && e.Delta != 0 &&
                Pointer(e.Location, false, InputKind.Wheel, Math.Max(short.MinValue, Math.Min(short.MaxValue, e.Delta))))
            {
                HandledMouseEventArgs handled = e as HandledMouseEventArgs;
                if (handled != null) handled.Handled = true;
                return;
            }
            base.OnMouseWheel(e);
        }

        internal void ClearInputState()
        {
            pressed = MouseButtons.None;
            if (Tools != null) Tools.Cancel();
            if (IsHandleCreated && Capture) Capture = false;
            RefreshLocalCursor();
        }

        public void ReleaseInput()
        {
            ClearInputState();
            if (!access.ViewOnly && desktop != null) send(new DesktopInput(InputKind.ReleaseAll));
        }

        public void SetLocalDialogOpen(bool open)
        {
            localDialogOpen = open;
            if (open)
            {
                ReleaseInput();
                Cursor.Current = Cursor;
            }
            else RefreshLocalCursor();
        }

        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            resetKeyHeld = false;
            ReleaseInput();
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture && Tools != null && Tools.Holding) Tools.Cancel();
            if (!Capture && pressed != MouseButtons.None) ReleaseInput();
        }

        private static bool KeyboardMessage(int message)
        {
            return message == 0x0100 || message == 0x0101 || message == 0x0104 || message == 0x0105;
        }

        internal bool HandleResetKey(Keys modifiers, bool down)
        {
            if (Tools == null) return false;
            if (!resetKeyHeld)
            {
                const Keys chord = Keys.Control | Keys.Shift;
                if (!down || (modifiers & chord) != chord) return false;
                Tools.Run(GlassAction.ResetInput);
            }
            resetKeyHeld = down;
            return true;
        }

        public override bool PreProcessMessage(ref Message m)
        {
            // Let WndProc receive Tab, arrows, and system keys as well as ordinary typing.
            if (!access.ViewOnly && !localDialogOpen && KeyboardMessage(m.Msg) && (desktop != null || m.WParam == (IntPtr)Keys.F12)) return false;
            return base.PreProcessMessage(ref m);
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_SETCURSOR = 0x0020, HTCLIENT = 1;
            if (m.Msg == WM_SETCURSOR && m.WParam == Handle && (m.LParam.ToInt64() & 0xffff) == HTCLIENT)
            {
                Cursor.Current = LocalCursorAt(PointToClient(MousePosition));
                m.Result = (IntPtr)1;
                return;
            }
            if (!access.ViewOnly && !localDialogOpen && Focused && KeyboardMessage(m.Msg))
            {
                int key = m.WParam.ToInt32();
                bool down = m.Msg == 0x0100 || m.Msg == 0x0104;
                if (key == (int)Keys.F12 && HandleResetKey(ModifierKeys, down))
                {
                    m.Result = IntPtr.Zero;
                    return;
                }
                if (desktop == null) { base.WndProc(ref m); return; }
                long bits = m.LParam.ToInt64();
                bool extended = (bits & (1L << 24)) != 0;
                if (key == 0x10) key = ((bits >> 16) & 255) == 0x36 ? 0xa1 : 0xa0;
                if (key == 0x11) key = extended ? 0xa3 : 0xa2;
                if (key == 0x12) key = extended ? 0xa5 : 0xa4;
                if (key >= 1 && key <= 254)
                    send(new DesktopInput(down ? InputKind.KeyDown : InputKind.KeyUp,
                        0, 0, key));
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                edgeClock.Dispose();
                ClearEdge();
                ClearPointer();
            }
            if (disposing && Tools != null) Tools.Dispose();
            if (disposing && desktop != null)
            {
                desktop.Dispose();
                desktop = null;
            }
            base.Dispose(disposing);
        }
    }
}
