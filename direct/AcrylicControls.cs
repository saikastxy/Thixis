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
                5 * s, Thixis.Input, Thixis.Line, s);
        }
    }

    // Keep pointer and keyboard feedback consistent without replacing the
    // native ButtonBase handling of clicks, focus, or radio groups.
    internal sealed class ButtonFeedback
    {
        private readonly Tween hover, press;
        public float Hover { get { return hover.Value; } }
        public float Press { get { return press.Value; } }

        public ButtonFeedback(ButtonBase button)
        {
            hover = new Tween(button, 130);
            press = new Tween(button, 85);
            button.MouseEnter += delegate { hover.To(1); };
            button.MouseLeave += delegate { hover.To(0); press.To(0); };
            button.MouseDown += delegate(object sender, MouseEventArgs e) {
                if (e.Button == MouseButtons.Left) press.To(1);
            };
            button.MouseUp += delegate { press.To(0); };
            button.MouseCaptureChanged += delegate { if (!button.Capture) press.To(0); };
            button.KeyDown += delegate(object sender, KeyEventArgs e) { if (e.KeyData == Keys.Space) press.To(1); };
            button.KeyUp += delegate(object sender, KeyEventArgs e) { if (e.KeyCode == Keys.Space) press.To(0); };
            button.LostFocus += delegate { press.To(0); };
            button.EnabledChanged += delegate { if (!button.Enabled) { hover.To(0); press.To(0); } };
        }
    }

    internal sealed class AcrylicButton : Button
    {
        public bool Primary { get; set; }
        public bool Danger { get; set; }
        public Glyph Symbol;
        private readonly ButtonFeedback feedback;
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
            feedback = new ButtonFeedback(this);
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            var size = base.GetPreferredSize(proposedSize);
            float scale = DeviceDpi / 96f;
            int text = TextRenderer.MeasureText(Text, Font).Width;
            return new Size(Math.Max(size.Width, text + (int)((Symbol == Glyph.None ? 22 : 48) * scale)),
                Math.Max(size.Height, Font.Height + (int)(15 * scale)));
        }

        // The button, selected segment, and switch thumb share a hairline
        // edge and a short shadow. Pressing a control flattens its shadow.
        internal static void DrawFace(Graphics g, RectangleF box, float radius, Color fill,
            Color border, bool enabled, float pressed)
        {
            if (box.Width <= 0 || box.Height <= 0) return;
            float s = g.DpiX / 96f;
            if (!enabled || SystemInformation.HighContrast)
            {
                Art.Tile(g, box, radius, fill, border, s);
                return;
            }
            var shadow = box;
            shadow.Offset(0, (1 - pressed) * 1.25f * s);
            Art.Tile(g, shadow, radius, Color.FromArgb(Thixis.Dark ? 55 : 24, Color.Black), Color.Transparent, 0);
            using (var shape = Art.Round(box, radius))
            using (var face = new LinearGradientBrush(box, Art.Mix(fill, Color.White, .04f),
                Art.Mix(fill, Color.Black, .025f), LinearGradientMode.Vertical))
            using (var edge = new Pen(border, s))
            {
                g.FillPath(face, shape);
                g.DrawPath(edge, shape);
            }
        }

        internal static void DrawFocus(Graphics g, RectangleF box, float radius)
        {
            float s = g.DpiX / 96f;
            Color ring = SystemInformation.HighContrast ? SystemColors.Highlight : Color.FromArgb(190, Thixis.Teal);
            Art.Tile(g, RectangleF.Inflate(box, 1.25f * s, 1.25f * s), radius + 1.25f * s,
                Color.Transparent, ring, 1.75f * s);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            float s = g.DpiX / 96f;
            float offset = 2.5f * s;
            if (Width <= offset * 2 || Height <= offset * 2) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float h = feedback.Hover, p = feedback.Press;
            var box = new RectangleF(offset, offset, Width - offset * 2, Height - offset * 2);
            Color fill, ink, border;
            if (SystemInformation.HighContrast)
            {
                bool highlight = Enabled && (Primary || p > 0);
                fill = highlight ? SystemColors.Highlight : SystemColors.Control;
                ink = !Enabled ? SystemColors.GrayText : highlight ? SystemColors.HighlightText : SystemColors.ControlText;
                border = highlight ? SystemColors.Highlight : ink;
            }
            else if (!Enabled)
            {
                ink = Art.Gray(Thixis.Dark ? 148 : 128);
                fill = Art.Gray(Thixis.Dark ? 44 : 244);
                border = Art.Gray(Thixis.Dark ? 61 : 226);
            }
            else if (Primary)
            {
                // Darken the light theme's teal slightly for white text.
                fill = Thixis.Dark ? Art.Mix(Thixis.Teal, Color.White, .12f * h)
                    : Art.Mix(Thixis.Teal, Color.Black, .06f + .06f * h);
                fill = Art.Mix(fill, Color.Black, .13f * p);
                border = Art.Mix(fill, Color.Black, .12f);
                ink = Thixis.Dark ? Art.Ink : Color.White;
            }
            else
            {
                ink = Danger ? (Thixis.Dark ? Color.FromArgb(255, 186, 181) : Color.FromArgb(175, 35, 38)) : Thixis.Ink;
                fill = Art.Mix(Thixis.Dark ? Art.Gray(68) : Color.White, Thixis.Ink, .05f * h);
                fill = Art.Mix(fill, Color.Black, (Thixis.Dark ? .20f : .09f) * p);
                border = Art.Mix(Thixis.Dark ? Art.Gray(90) : Art.Gray(210), Thixis.Focus, h * .48f);
            }
            float radius = Math.Min(10 * s, box.Height * .26f);
            DrawFace(g, box, radius, fill, border, Enabled, p);
            if (Focused && ShowFocusCues) DrawFocus(g, box, radius);
            DrawCaption(g, ClientRectangle, Text, Font, Symbol, ink);
        }

        internal static void DrawCaption(Graphics g, Rectangle box, string text, Font font, Glyph symbol, Color ink,
            Color? iconColor = null)
        {
            float s = g.DpiX / 96f;
            var flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix |
                TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter;
            int width = TextRenderer.MeasureText(g, text, font, new Size(Int32.MaxValue, Int32.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
            int icon = symbol == Glyph.None ? 0 : (int)((String.IsNullOrEmpty(text) ? 19 : 26) * s);
            int x = Math.Max(box.X + (int)(4 * s), box.X + (box.Width - width - icon) / 2);
            if (icon != 0)
                Art.Icon(g, symbol, x, box.Y + box.Height / 2f - 9.5f * s, 19 * s, iconColor ?? ink);
            int available = Math.Max(1, box.Right - x - icon - (int)(3 * s));
            if (available >= width) flags &= ~TextFormatFlags.EndEllipsis;
            TextRenderer.DrawText(g, text, font, new Rectangle(x + icon, box.Top, available, box.Height), ink, flags);
        }
    }

    internal sealed class AcrylicCheckBox : CheckBox
    {
        private readonly Tween progress;
        private readonly ButtonFeedback feedback;
        public AcrylicCheckBox()
        {
            SetStyle(ControlStyles.Opaque, false);
            BackColor = Color.Transparent;
            DoubleBuffered = true;
            AutoSize = true;
            Cursor = Cursors.Hand;
            feedback = new ButtonFeedback(this);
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
            float t = progress.Value, p = feedback.Press;
            var track = new RectangleF(2.5f * s, y - 9 * s, 32 * s, 18 * s);
            Color fill, edge, knob, ink;
            if (SystemInformation.HighContrast)
            {
                t = Checked ? 1 : 0;
                ink = Enabled ? SystemColors.ControlText : SystemColors.GrayText;
                fill = Checked && Enabled ? SystemColors.Highlight : SystemColors.Control;
                knob = edge = Checked && Enabled ? SystemColors.HighlightText : ink;
            }
            else
            {
                fill = Art.Mix(Art.Gray(Thixis.Dark ? 96 : 186), Thixis.Teal, t);
                fill = Enabled ? Art.Mix(fill, Thixis.Ink, .08f * feedback.Hover + .12f * p)
                    : Art.Mix(fill, Thixis.Card, .55f);
                edge = Color.FromArgb(Thixis.Dark ? 38 : 25, Thixis.Ink);
                knob = Enabled ? Color.White : Art.Gray(Thixis.Dark ? 145 : 246);
                ink = Enabled ? Thixis.Ink : Thixis.Muted;
            }
            Art.Tile(g, track, track.Height / 2, fill, edge, s);
            var thumb = new RectangleF(track.X + (1.5f + 14 * t) * s, y - 7.5f * s, 15 * s, 15 * s);
            AcrylicButton.DrawFace(g, thumb, thumb.Height / 2, knob,
                SystemInformation.HighContrast ? knob : Color.FromArgb(35, Color.Black), Enabled, p);
            if (Focused && ShowFocusCues) AcrylicButton.DrawFocus(g, track, track.Height / 2);
            int label = (int)(41 * s);
            var box = new Rectangle(label, 0, Width - label, Height);
            TextRenderer.DrawText(g, Text, Font, box, ink,
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);
        }
    }

    internal sealed class SegmentBar : TableLayoutPanel
    {
        private sealed class Option : RadioButton
        {
            private readonly Glyph symbol;
            private readonly ButtonFeedback feedback;
            public Option(string label, Glyph glyph)
            {
                Text = label;
                symbol = glyph;
                Dock = DockStyle.Fill;
                Cursor = Cursors.Hand;
                Margin = Padding.Empty;
                SetStyle(ControlStyles.Opaque, false);
                BackColor = Color.Transparent;
                DoubleBuffered = true;
                feedback = new ButtonFeedback(this);
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                float s = g.DpiX / 96f;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var box = new RectangleF(4 * s, 4 * s, Width - 8 * s, Height - 8 * s);
                Color ink, icon;
                if (SystemInformation.HighContrast)
                {
                    ink = icon = !Enabled ? SystemColors.GrayText :
                        Checked ? SystemColors.HighlightText : SystemColors.ControlText;
                }
                else
                {
                    float h = feedback.Hover, p = feedback.Press;
                    if (Enabled && (h > 0 || p > 0))
                        Art.Tile(g, box, 8 * s, Color.FromArgb((int)(10 * h + 20 * p), Thixis.Ink), Color.Transparent, 0);
                    ink = !Enabled ? Thixis.Muted : Checked ? Thixis.Ink : Art.Mix(Thixis.Muted, Thixis.Ink, h);
                    icon = Enabled && Checked ? Thixis.Teal : ink;
                }
                AcrylicButton.DrawCaption(g, ClientRectangle, Text, Font, symbol, ink, icon);
                if (Focused && ShowFocusCues) AcrylicButton.DrawFocus(g, box, 8 * s);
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
            slide = new Tween(this, 185);
            First.CheckedChanged += delegate { slide.To(First.Checked ? 0 : 1); };
            First.Checked = true;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            base.OnPaintBackground(e);
            Graphics g = e.Graphics;
            float s = g.DpiX / 96f;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool contrast = SystemInformation.HighContrast;
            Color track = contrast ? SystemColors.Control : Art.Gray(Thixis.Dark ? 25 : 235);
            Color edge = contrast ? SystemColors.ControlText : Color.FromArgb(20, Thixis.Ink);
            Art.Tile(g, new RectangleF(s, s, Width - 2 * s, Height - 2 * s), 11 * s, track, edge, s);
            float x = 4 * s + Width / 2f * slide.Value;
            var tab = new RectangleF(x, 4 * s, Width / 2f - 8 * s, Height - 8 * s);
            Color fill = Thixis.Dark ? Art.Gray(74) : Color.White;
            if (!Enabled) fill = Art.Mix(fill, track, .45f);
            if (contrast) fill = Enabled ? SystemColors.Highlight : SystemColors.Control;
            AcrylicButton.DrawFace(g, tab, 8 * s, fill, contrast ? SystemColors.Highlight : edge, Enabled, 0);
        }
    }

    internal sealed class AcrylicPicker : ComboBox
    {
        private readonly string placeholder;

        public AcrylicPicker(string placeholder)
        {
            this.placeholder = placeholder;
            DropDownStyle = ComboBoxStyle.DropDownList;
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint, true);
            SelectedIndexChanged += delegate { Invalidate(); };
            DropDownClosed += delegate { Invalidate(); };
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            float s = g.DpiX / 96;
            g.Clear(BackColor);
            var area = new Rectangle(0, 0, Math.Max(1, Width - (int)(26 * s)), Height);
            TextRenderer.DrawText(g, SelectedIndex < 0 ? placeholder : Text, Font, area,
                Enabled && SelectedIndex >= 0 ? Thixis.Ink : Thixis.Muted, TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix);
            g.TranslateTransform(Width - 12 * s, Height / 2f);
            g.RotateTransform(90);
            Art.Icon(g, Glyph.Collapse, -8 * s, -8 * s, 16 * s, Thixis.Accent);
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
            Color focus = SystemInformation.HighContrast ? Thixis.Ink : Thixis.Teal;
            Color rim = Art.Mix(Thixis.Line, focus, glow.Value);
            Art.Tile(g, r, 5 * s, Thixis.Input, rim, (1 + glow.Value) * s);
            Art.Icon(g, Symbol, 13 * s, Height / 2f - 9 * s, 18 * s, Art.Mix(Thixis.Accent, focus, glow.Value));
        }
    }
}
