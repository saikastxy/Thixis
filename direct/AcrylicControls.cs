using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace LanDesktop.Direct
{
    // One short, interruptible transition. No animation timer runs while idle.
    internal sealed class Tween
    {
        private readonly Timer timer = new Timer { Interval = 15 };
        private readonly Stopwatch clock = new Stopwatch();
        private readonly Control owner;
        private readonly int duration;
        private float from, goal;
        public float Value { get; private set; }

        public Tween(Control target, int milliseconds)
        {
            owner = target;
            duration = milliseconds;
            owner.Disposed += delegate { timer.Dispose(); };
            timer.Tick += delegate {
                float t = Math.Min(1, (float)clock.Elapsed.TotalMilliseconds / duration);
                Value = from + (goal - from) * (1 - (1 - t) * (1 - t) * (1 - t));
                if (t >= 1) { Value = goal; timer.Stop(); }
                owner.Invalidate(true);
            };
        }

        public void To(float end)
        {
            if (end == goal || owner.IsDisposed || owner.Disposing) return;
            goal = end;
            if (owner.IsHandleCreated && owner.Visible && Thixis.Motion)
            {
                from = Value;
                clock.Restart();
                timer.Start();
            }
            else
            {
                timer.Stop();
                Value = goal;
                owner.Invalidate(true);
            }
        }
    }

    internal sealed class ListWell : Panel
    {
        public ListWell()
        {
            Dock = DockStyle.Fill;
            Padding = new Padding(6, 5, 6, 5);
            DoubleBuffered = true;
            ResizeRedraw = true;
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            float s = e.Graphics.DpiX / 96;
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            Art.Tile(e.Graphics, new RectangleF(s, s, Width - 2 * s, Height - 2 * s),
                12 * s, Thixis.Input, Thixis.Line, s);
        }
    }

    internal sealed class AcrylicButton : Button
    {
        public bool Primary { get; set; }
        public bool Danger { get; set; }
        public Glyph Symbol;
        private readonly Tween hover, press;
        public AcrylicButton() : this("", Glyph.None, false) { }
        public AcrylicButton(string text, Glyph icon, bool primary = false)
        {
            Text = text;
            Symbol = icon;
            Primary = primary;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            // ButtonBase normally paints its own background. Our rounded paths
            // leave pixels uncovered, so let WinForms paint the parent first.
            SetStyle(ControlStyles.Opaque, false);
            BackColor = Color.Transparent;
            DoubleBuffered = true;
            Cursor = Cursors.Hand;
            hover = new Tween(this, 150);
            press = new Tween(this, 100);
            MouseEnter += delegate { hover.To(1); };
            MouseLeave += delegate { hover.To(0); press.To(0); };
            MouseDown += delegate(object sender, MouseEventArgs e) { if (e.Button == MouseButtons.Left) press.To(1); };
            MouseUp += delegate { press.To(0); };
            MouseCaptureChanged += delegate { if (!Capture) press.To(0); };
            EnabledChanged += delegate { if (!Enabled) { hover.To(0); press.To(0); } };
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            var size = base.GetPreferredSize(proposedSize);
            float scale = DeviceDpi / 96f;
            int text = TextRenderer.MeasureText(Text, Font).Width;
            return new Size(Math.Max(size.Width, text + (int)((Symbol == Glyph.None ? 22 : 48) * scale)),
                Math.Max(size.Height, Font.Height + (int)(15 * scale)));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            float s = g.DpiX / 96f;
            float offset = s * (1.5f + press.Value * 1.6f);
            if (Width <= offset * 2 || Height <= offset * 2) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float h = hover.Value;
            var box = new RectangleF(offset, offset, Width - offset * 2, Height - offset * 2);
            Color ink = Danger ? Thixis.Alert : Thixis.Ink;
            Color border = Art.Mix(Thixis.Line, Thixis.Lake, h);
            Color top, bottom;
            if (!Enabled)
            {
                ink = Thixis.Dark ? Color.FromArgb(138, 161, 162) : Color.FromArgb(104, 133, 131);
                top = bottom = Thixis.Dark ? Color.FromArgb(36, 49, 52) : Color.FromArgb(235, 244, 243);
                border = Thixis.Dark ? Color.FromArgb(52, 71, 74) : Color.FromArgb(211, 228, 227);
            }
            else if (Primary && Thixis.Dark)
            {
                top = Art.Mix(Thixis.Blue, Color.FromArgb(138, 241, 226), h);
                bottom = Art.Mix(Color.FromArgb(52, 189, 183), Thixis.Lake, h);
                border = Thixis.Lake;
                ink = Art.Ink;
            }
            else if (Primary)
            {
                top = Art.Mix(Color.FromArgb(0, 132, 122), Color.FromArgb(0, 136, 125), h);
                bottom = Art.Mix(Color.FromArgb(0, 110, 116), Color.FromArgb(0, 117, 120), h);
                border = Color.FromArgb(0, 133, 130);
                ink = Color.White;
            }
            else if (Danger)
            {
                top = Thixis.Dark ? Color.FromArgb(67, 43, 49) : Color.White;
                bottom = Thixis.Dark ? Color.FromArgb(55, 35, 42) : Color.FromArgb(255, 232, 236);
                border = Art.Mix(Thixis.Dark ? Color.FromArgb(130, 73, 84) : Color.FromArgb(234, 167, 175), Thixis.Alert, h);
            }
            else
            {
                top = Thixis.Dark ? Color.FromArgb(42, 61, 65) : Color.White;
                bottom = Thixis.Dark ? Art.Mix(Color.FromArgb(32, 49, 53), Thixis.Selection, h)
                    : Art.Mix(Color.FromArgb(239, 249, 248), Color.FromArgb(204, 243, 235), h);
            }
            float radius = Math.Min(box.Height * .35f, 12 * s);
            using (var path = Art.Round(box, radius))
            using (var fill = new LinearGradientBrush(box, top, bottom, Primary ? 25f : 90f))
            using (var rim = new Pen(border, s))
            {
                g.FillPath(fill, path);
                g.DrawPath(rim, path);
            }
            if (Focused && ShowFocusCues)
                Art.Tile(g, RectangleF.Inflate(box, -3 * s, -3 * s), radius - 2 * s, Color.Transparent, ink, s);
            DrawCaption(g, ClientRectangle, Text, Font, Symbol, ink);
        }

        internal static void DrawCaption(Graphics g, Rectangle box, string text, Font font, Glyph symbol, Color ink)
        {
            float s = g.DpiX / 96f;
            var flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix |
                TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter;
            int width = TextRenderer.MeasureText(g, text, font, new Size(Int32.MaxValue, Int32.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
            int icon = symbol == Glyph.None ? 0 : (int)(26 * s);
            int x = Math.Max(box.X + (int)(4 * s), box.X + (box.Width - width - icon) / 2);
            if (icon != 0)
                Art.Icon(g, symbol, x, box.Y + box.Height / 2f - 9.5f * s, 19 * s, ink);
            int available = Math.Max(1, box.Right - x - icon - (int)(3 * s));
            if (available >= width) flags &= ~TextFormatFlags.EndEllipsis;
            TextRenderer.DrawText(g, text, font, new Rectangle(x + icon, box.Top, available, box.Height), ink, flags);
        }
    }

    internal sealed class AcrylicCheckBox : CheckBox
    {
        private readonly Tween progress;
        public AcrylicCheckBox()
        {
            SetStyle(ControlStyles.Opaque, false);
            BackColor = Color.Transparent;
            DoubleBuffered = true;
            AutoSize = true;
            Cursor = Cursors.Hand;
            progress = new Tween(this, 160);
            CheckedChanged += delegate { progress.To(Checked ? 1 : 0); };
        }
        public override Size GetPreferredSize(Size proposedSize)
        {
            float scale = DeviceDpi / 96f;
            return new Size(TextRenderer.MeasureText(Text, Font).Width + (int)(45 * scale),
                Math.Max(Font.Height, (int)(23 * scale)));
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            float s = e.Graphics.DpiX / 96f;
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float y = Height / 2f;
            float t = progress.Value;
            Art.Tile(g, new RectangleF(s, y - 9 * s, 32 * s, 18 * s), 9 * s,
                Art.Mix(Thixis.Dark ? Thixis.Line : Color.FromArgb(220, 234, 231), Thixis.Blue, t),
                Art.Mix(Thixis.Dark ? Thixis.Muted : Color.FromArgb(136, 167, 165), Thixis.Blue, t), s);
            Color knob = Thixis.Dark ? Art.Mix(Thixis.Ink, Art.Ink, t) : Color.White;
            Art.Tile(g, new RectangleF((3 + 14 * t) * s, y - 7 * s, 14 * s, 14 * s), 7 * s,
                knob, Color.FromArgb(52, Art.Ink), s);
            int label = (int)(41 * s);
            var box = new Rectangle(label, 0, Width - label, Height);
            TextRenderer.DrawText(g, Text, Font, box, Enabled ? Thixis.Ink : Thixis.Muted,
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, box);
        }
    }

    internal sealed class SegmentBar : TableLayoutPanel
    {
        private sealed class Option : RadioButton
        {
            public Glyph Symbol;
            public Option(string label, Glyph glyph)
            {
                Text = label;
                Symbol = glyph;
                Dock = DockStyle.Fill;
                Cursor = Cursors.Hand;
                Margin = Padding.Empty;
                SetStyle(ControlStyles.Opaque, false);
                BackColor = Color.Transparent;
                DoubleBuffered = true;
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                Color color = !Enabled ? Thixis.Muted : Checked ? Thixis.Blue : Thixis.Ink;
                AcrylicButton.DrawCaption(e.Graphics, ClientRectangle, Text, Font, Symbol, color);
                if (Focused && ShowFocusCues)
                    ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(ClientRectangle, -7, -5));
            }
        }

        public readonly RadioButton First, Second;
        private readonly Tween slide;
        public SegmentBar(string first, Glyph a, string second, Glyph b)
        {
            DoubleBuffered = true;
            Dock = DockStyle.Fill;
            Margin = Padding.Empty;
            ColumnCount = 2;
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            First = new Option(first, a);
            Second = new Option(second, b);
            Controls.Add(First, 0, 0);
            Controls.Add(Second, 1, 0);
            slide = new Tween(this, 240);
            First.CheckedChanged += delegate { slide.To(First.Checked ? 0 : 1); };
            First.Checked = true;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            base.OnPaintBackground(e);
            Graphics g = e.Graphics;
            float s = g.DpiX / 96f;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Art.Tile(g, new RectangleF(s, s, Width - 2 * s, Height - 2 * s), 14 * s,
                Thixis.Dark ? Thixis.Input : Color.FromArgb(235, 246, 244), Color.FromArgb(125, Thixis.Line), s);
            float x = 5 * s + (Width / 2f - 2 * s) * slide.Value;
            var tab = new RectangleF(x, 5 * s, Width / 2f - 8 * s, Height - 10 * s);
            for (int i = 1; i <= 3; i++)
            {
                var shadow = RectangleF.Inflate(tab, i * s, i * s);
                shadow.Offset(0, s);
                Art.Tile(g, shadow, (10 + i) * s, Color.FromArgb(19 - 4 * i, Thixis.Dark ? Color.Black : Thixis.Blue), Color.Transparent, 0);
            }
            Art.Tile(g, tab, 10 * s, Thixis.Dark ? Thixis.Selection : Color.White,
                Thixis.Dark ? Thixis.Line : Color.White, s);
        }
    }

    // Keep native text editing, paste/IME, password masking and keyboard focus.
    internal sealed class Field : Panel
    {
        private readonly Control editor;
        private readonly Tween glow;
        public Glyph Symbol;
        private string hint;

        // Windows' cue banner has a fixed, low-contrast color on dark fields.
        // Leave editing to the native control and paint only the empty hint.
        private sealed class DarkHint : NativeWindow
        {
            private readonly Field field;
            private readonly TextBox box;
            private bool composing;

            public DarkHint(Field owner, TextBox input)
            {
                field = owner;
                box = input;
                box.HandleCreated += delegate { AssignHandle(box.Handle); };
                box.HandleDestroyed += delegate { composing = false; ReleaseHandle(); };
                if (box.IsHandleCreated) AssignHandle(box.Handle);
                // The native edit may invalidate only the typed characters.
                box.TextChanged += delegate { box.Invalidate(); };
            }

            protected override void WndProc(ref Message m)
            {
                const int WM_PAINT = 0xF, WM_PRINTCLIENT = 0x318;
                const int WM_IME_STARTCOMPOSITION = 0x10D, WM_IME_ENDCOMPOSITION = 0x10E;
                if (m.Msg == WM_IME_STARTCOMPOSITION || m.Msg == WM_IME_ENDCOMPOSITION)
                {
                    composing = m.Msg == WM_IME_STARTCOMPOSITION;
                    box.Invalidate();
                }
                base.WndProc(ref m);
                if ((m.Msg != WM_PAINT && m.Msg != WM_PRINTCLIENT) || composing ||
                    box.TextLength != 0 || String.IsNullOrEmpty(field.hint)) return;
                using (Graphics g = m.WParam == IntPtr.Zero ? box.CreateGraphics() : Graphics.FromHdc(m.WParam))
                    TextRenderer.DrawText(g, field.hint, box.Font, box.ClientRectangle, Thixis.Muted, box.BackColor,
                        TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine |
                        TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr window, int msg, IntPtr wParam, string text);

        public Field(Control input, Glyph glyph, string placeholder)
        {
            editor = input;
            Height = 42;
            Symbol = glyph;
            hint = placeholder;
            Dock = DockStyle.Fill;
            Margin = Padding.Empty;
            DoubleBuffered = true;
            ResizeRedraw = true;
            glow = new Tween(this, 150);
            TextBox box = editor as TextBox;
            if (box != null)
            {
                box.BorderStyle = BorderStyle.None;
                if (Thixis.Dark) new DarkHint(this, box);
                else box.HandleCreated += delegate { SetHint(hint); };
            }
            editor.Dock = DockStyle.None;
            editor.BackColor = Thixis.Input;
            editor.ForeColor = Thixis.Ink;
            editor.GotFocus += delegate { glow.To(1); };
            editor.LostFocus += delegate { glow.To(0); };
            editor.EnabledChanged += delegate { Invalidate(); };
            Controls.Add(editor);
            MouseDown += delegate { editor.Focus(); };
        }

        public void SetHint(string value)
        {
            hint = value;
            if (!editor.IsHandleCreated || !(editor is TextBox)) return;
            if (Thixis.Dark) editor.Invalidate();
            else SendMessage(editor.Handle, 0x1501, (IntPtr)1, value); // EM_SETCUEBANNER
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            return new Size(0, Font.Height + (int)(21 * DeviceDpi / 96f));
        }

        protected override void OnLayout(LayoutEventArgs levent)
        {
            base.OnLayout(levent);
            if (editor == null) return;
            float scale = DeviceDpi / 96f;
            editor.SetBounds((int)(40 * scale), Math.Max(0, (Height - editor.Height) / 2),
                Math.Max(1, Width - (int)(52 * scale)), editor.Height);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float s = g.DpiX / 96f;
            var r = new RectangleF(2 * s, 2 * s, Width - 4 * s, Height - 4 * s);
            Color rim = Art.Mix(Thixis.Line, Thixis.Lake, glow.Value);
            Art.Tile(g, r, 11 * s, Thixis.Input, rim, (1 + glow.Value) * s);
            Art.Icon(g, Symbol, 13 * s, Height / 2f - 9 * s, 18 * s, Thixis.Blue);
        }
    }
}
