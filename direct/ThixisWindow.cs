using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace LanDesktop.Direct
{
    // The frame is part of the client area. Windows still handles native
    // moving, keyboard system commands, snapping and resize tracking.
    public class ThixisWindow : Form
    {
        private const int Caption = 2, Client = 1;
        private const int Minimize = 0xf020, Maximize = 0xf030, Restore = 0xf120, Exit = 0xf060;
        private const int WmSysCommand = 0x112;
        private readonly bool systemFrame = SystemInformation.HighContrast;
        private bool installed, nativeCorners, active, adjustingBounds;
        private int edge, captionHeight;
        private CaptionButton close, maximize, minimize;
        private bool CustomFrame { get { return !systemFrame && TopLevel && FormBorderStyle != FormBorderStyle.None; } }
        private bool Resizable { get { return FormBorderStyle == FormBorderStyle.Sizable || FormBorderStyle == FormBorderStyle.SizableToolWindow; } }
        private int Px(int value) { return Math.Max(1, (value * DeviceDpi + 48) / 96); }
        protected virtual string HeaderRole { get { return null; } }
        protected Rectangle BodyBounds
        {
            get { return new Rectangle(0, captionHeight, ClientSize.Width, Math.Max(0, ClientSize.Height - captionHeight)); }
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);
        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorLimits
        {
            public Point Reserved, MaxSize, MaxPosition, MinTrack, MaxTrack;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                if (CustomFrame)
                {
                    cp.Style &= ~0x00c00000; // WS_CAPTION. Keep WS_THICKFRAME and WS_SYSMENU.
                    if (adjustingBounds) cp.Style &= ~0x40000;
                    cp.ExStyle &= ~0x301;    // Native modal, client and window edges.
                }
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (!CustomFrame) return;
            Thixis.StyleTitleBar(Handle);
            int rounded = 2, noBorder = unchecked((int)0xfffffffe);
            nativeCorners = DwmSetWindowAttribute(Handle, 33, ref rounded, sizeof(int)) == 0;
            if (nativeCorners) DwmSetWindowAttribute(Handle, 34, ref noBorder, sizeof(int));
        }

        protected override void OnLoad(EventArgs e)
        {
            if (CustomFrame && !installed)
            {
                installed = true;
                DoubleBuffered = ResizeRedraw = true;
                edge = Px(Resizable ? 6 : 2);
                captionHeight = Px(39);
                var before = Padding;
                SuspendLayout();
                // Replace the space previously occupied by the OS caption.
                // Manual-size windows and the viewer already use outer bounds.
                if (!AutoSize && !PreserveOuterSize &&
                    WindowState == FormWindowState.Normal)
                {
                    var work = Screen.FromHandle(Handle).WorkingArea;
                    int height = Math.Min(work.Height, Height + captionHeight - edge);
                    int top = Math.Max(work.Top, Math.Min(work.Bottom - height, Top - (height - Height) / 2));
                    SetBounds(Left, top, Width, height);
                }
                Padding = new Padding(before.Left + edge, before.Top + captionHeight, before.Right + edge, before.Bottom + edge);
                if (ControlBox)
                {
                    close = AddButton(Exit, "关闭");
                    if (MaximizeBox && Resizable) maximize = AddButton(Maximize, "最大化");
                    if (MinimizeBox) minimize = AddButton(Minimize, "最小化");
                }
                ArrangeFrame();
                ResumeLayout(true);
            }
            base.OnLoad(e);
        }

        protected virtual bool PreserveOuterSize { get { return false; } }

        private CaptionButton AddButton(int action, string name)
        {
            var button = new CaptionButton(this, action) { AccessibleName = name };
            Controls.Add(button);
            return button;
        }

        private void ArrangeFrame()
        {
            if (!installed || WindowState == FormWindowState.Minimized || ClientSize.Width < 1 || ClientSize.Height < 1) return;
            bool maximized = WindowState == FormWindowState.Maximized;
            int right = ClientSize.Width - (maximized ? 0 : Px(9));
            int top = maximized ? 0 : Px(6);
            int width = Px(42), height = maximized ? captionHeight : Px(28);
            foreach (var button in new[] { close, maximize, minimize })
            {
                if (button == null) continue;
                right -= width;
                button.SetBounds(right, top, width, height);
            }
            if (maximize != null)
            {
                maximize.AccessibleName = maximized ? "还原" : "最大化";
                maximize.Invalidate();
            }
            if (!nativeCorners)
            {
                if (maximized) Region = null;
                else using (var shape = Art.Round(ClientRectangle, Px(12))) Region = new Region(shape);
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            ArrangeFrame();
        }

        protected override void OnActivated(EventArgs e) { active = true; Invalidate(); base.OnActivated(e); }
        protected override void OnDeactivate(EventArgs e) { active = false; Invalidate(); base.OnDeactivate(e); }
        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            if (installed) Invalidate(new Rectangle(0, 0, ClientSize.Width, captionHeight));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!installed || ClientSize.Width < 2 || ClientSize.Height < 2) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color ink = active ? ForeColor : Art.Mix(ForeColor, BackColor, .29f);
            if (WindowState != FormWindowState.Maximized)
            {
                var box = new RectangleF(.5f, .5f, ClientSize.Width - 1, ClientSize.Height - 1);
                Art.Tile(g, box, Px(nativeCorners ? 8 : 12), Color.Transparent, Color.FromArgb(active ? 65 : 35, ForeColor), 1);
            }
            string title = Text;
            if (HeaderRole != null)
            {
                if (title == "Thixis · " + HeaderRole) return;
                if (title.StartsWith("Thixis · ", StringComparison.Ordinal)) title = title.Substring("Thixis · ".Length);
            }
            else Art.Mark(g, Px(15), Px(10), Px(19), ink, active ? Thixis.Teal : ink);
            var first = minimize ?? maximize ?? close;
            int left = Px(HeaderRole != null ? 28 : 43);
            var bounds = new Rectangle(left, 0, Math.Max(0, (first == null ? Width : first.Left) - left - Px(8)), captionHeight);
            const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
            TextRenderer.DrawText(g, title, Font, bounds, ink, flags | TextFormatFlags.EndEllipsis);
            if (HeaderRole == null)
            {
                int end = left + TextRenderer.MeasureText(g, title, Font, Size.Empty, flags).Width;
                Thixis.DotMatrix(g, end + Px(16), bounds.Right - Px(6), captionHeight / 2f, 2, DeviceDpi / 96f);
            }
        }

        internal int FrameHit(Point p)
        {
            if (!installed) return Client;
            if (Resizable && WindowState == FormWindowState.Normal)
            {
                bool left = p.X < edge, right = p.X >= ClientSize.Width - edge;
                bool top = p.Y < edge, bottom = p.Y >= ClientSize.Height - edge;
                if (top) return left ? 13 : right ? 14 : 12;
                if (bottom) return left ? 16 : right ? 17 : 15;
                if (left) return 10;
                if (right) return 11;
            }
            if (p.Y >= captionHeight || (close != null && close.Bounds.Contains(p)) ||
                (maximize != null && maximize.Bounds.Contains(p)) ||
                (minimize != null && minimize.Bounds.Contains(p))) return Client;
            return Caption;
        }

        private void Command(int action)
        {
            if (action == Maximize && WindowState == FormWindowState.Maximized) action = Restore;
            SendMessage(Handle, WmSysCommand, (IntPtr)action, IntPtr.Zero);
        }

        protected override void WndProc(ref Message m)
        {
            if (CustomFrame)
            {
                switch (m.Msg)
                {
                    case 0x47: // WM_WINDOWPOSCHANGED
                        // RestoreWindowBoundsIfNecessary converts the saved client size
                        // using CreateParams. WM_ACTIVATE can already have set the state
                        // to Normal when restoring from the taskbar. Our frame is inside
                        // the client area, so never add it back during this calculation.
                        bool previous = adjustingBounds;
                        adjustingBounds = true;
                        try { base.WndProc(ref m); }
                        finally { adjustingBounds = previous; }
                        return;
                    case 0x83: // WM_NCCALCSIZE
                        m.Result = IntPtr.Zero;
                        return;
                    case 0x84: // WM_NCHITTEST, signed coordinates on secondary monitors
                        long packed = m.LParam.ToInt64();
                        var screen = new Point(unchecked((short)packed), unchecked((short)(packed >> 16)));
                        m.Result = (IntPtr)FrameHit(PointToClient(screen));
                        return;
                    case 0xa3: // WM_NCLBUTTONDBLCLK
                        if (m.WParam == (IntPtr)Caption)
                        {
                            if (maximize != null) Command(Maximize);
                            return;
                        }
                        break;
                    case 0x24: // WM_GETMINMAXINFO: keep the taskbar accessible on every monitor.
                        base.WndProc(ref m);
                        var display = Screen.FromHandle(m.HWnd);
                        var work = display.WorkingArea;
                        var info = (MonitorLimits)Marshal.PtrToStructure(m.LParam, typeof(MonitorLimits));
                        info.MaxPosition = new Point(work.Left - display.Bounds.Left, work.Top - display.Bounds.Top);
                        info.MaxSize = new Point(work.Width, work.Height);
                        Marshal.StructureToPtr(info, m.LParam, false);
                        return;
                }
            }
            base.WndProc(ref m);
        }

        private sealed class CaptionButton : Button
        {
            private readonly ThixisWindow window;
            private readonly int action;
            private bool over, pressed;
            public CaptionButton(ThixisWindow owner, int command)
            {
                window = owner;
                action = command;
                SetStyle(ControlStyles.Selectable, false);
                TabStop = false;
                DoubleBuffered = true;
                FlatStyle = FlatStyle.Flat;
                Anchor = AnchorStyles.Top | AnchorStyles.Right;
                Click += delegate {
                    // WinForms raises Click before releasing the mouse. Windows
                    // ignores these system commands while a child owns capture.
                    if (Capture) Capture = false;
                    window.Command(action);
                };
                MouseEnter += delegate { over = true; Invalidate(); };
                MouseLeave += delegate { over = pressed = false; Invalidate(); };
                MouseDown += delegate(object sender, MouseEventArgs e) { pressed = e.Button == MouseButtons.Left; Invalidate(); };
                MouseCaptureChanged += delegate { if (!Capture) { pressed = false; Invalidate(); } };
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.Clear(window.BackColor);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float scale = DeviceDpi / 96f;
                Color color = window.ForeColor;
                if (over)
                {
                    Color fill = Color.FromArgb(pressed ? 55 : 30, color);
                    if (action == Exit)
                    {
                        color = Color.White;
                        fill = pressed ? Color.FromArgb(178, 32, 42) : Color.FromArgb(207, 44, 55);
                    }
                    Art.Tile(g, RectangleF.Inflate(ClientRectangle, -2 * scale, -scale), 7 * scale,
                        fill, Color.Transparent, 0);
                }
                g.TranslateTransform(Width / 2f, Height / 2f);
                g.ScaleTransform(scale, scale);
                using (var pen = new Pen(color, 1.65f))
                {
                    pen.StartCap = pen.EndCap = LineCap.Round;
                    if (action == Minimize) g.DrawLine(pen, -5, 0, 5, 0);
                    else if (action == Exit)
                    {
                        g.DrawLine(pen, -4.5f, -4.5f, 4.5f, 4.5f);
                        g.DrawLine(pen, 4.5f, -4.5f, -4.5f, 4.5f);
                    }
                    else if (window.WindowState == FormWindowState.Maximized)
                    {
                        Art.Tile(g, new RectangleF(-2.5f, -5.5f, 8, 8), 2, Color.Transparent, color, pen.Width);
                        Art.Tile(g, new RectangleF(-5.5f, -2.5f, 8, 8), 2, window.BackColor, color, pen.Width);
                    }
                    else Art.Tile(g, new RectangleF(-5, -5, 10, 10), 2, Color.Transparent, color, pen.Width);
                }
            }
        }
    }
}
