using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyProduct("Thixis")]
[assembly: AssemblyTitle("Thixis")]

namespace LanDesktop.Direct
{
    internal static class Thixis
    {
        // Read the application preference once so every window in a session
        // uses the same colors, including the cached acrylic backdrop.
        public static readonly bool Dark = UseDarkTheme();
        public static readonly Color Canvas = Dark ? Color.FromArgb(15, 23, 26) : Color.White;
        public static readonly Color Card = Dark ? Color.FromArgb(25, 37, 41) : Color.White;
        public static readonly Color Input = Dark ? Color.FromArgb(16, 28, 32) : Color.White;
        public static readonly Color Selection = Dark ? Color.FromArgb(30, 69, 70) : Color.FromArgb(222, 247, 241);
        public static readonly Color Ink = Dark ? Color.FromArgb(232, 245, 244) : Art.Ink;
        public static readonly Color Muted = Dark ? Color.FromArgb(169, 193, 193) : Color.FromArgb(76, 104, 106);
        public static readonly Color Blue = Dark ? Color.FromArgb(100, 227, 212) : Color.FromArgb(0, 114, 111);
        public static readonly Color Lake = Dark ? Color.FromArgb(49, 207, 191) : Color.FromArgb(0, 166, 157);
        public static readonly Color Line = Dark ? Color.FromArgb(68, 96, 99) : Color.FromArgb(192, 217, 215);
        public static readonly Color Alert = Dark ? Color.FromArgb(255, 156, 165) : Color.FromArgb(180, 43, 55);
        public static readonly Color Ready = Dark ? Color.FromArgb(111, 226, 183) : Color.FromArgb(0, 122, 97);
        public static readonly Icon AppIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);

        private static bool UseDarkTheme()
        {
            if (SystemInformation.HighContrast) return SystemColors.Window.GetBrightness() < .5f;
            try
            {
                return Object.Equals(Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    "AppsUseLightTheme", 1), 0);
            }
            catch (UnauthorizedAccessException) { return false; }
            catch (System.Security.SecurityException) { return false; }
            catch (System.IO.IOException) { return false; }
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        public static extern int SetWindowTheme(IntPtr window, string app, string classes);

        public static void StyleTitleBar(IntPtr window)
        {
            if (!Dark || SystemInformation.HighContrast) return;
            int enable = 1;
            // DWMWA_USE_IMMERSIVE_DARK_MODE was 19 on early Windows 10 builds.
            if (DwmSetWindowAttribute(window, 20, ref enable, sizeof(int)) != 0)
                DwmSetWindowAttribute(window, 19, ref enable, sizeof(int));
        }

        [DllImport("user32.dll")]
        private static extern bool SystemParametersInfo(uint action, uint param, out int result, uint flags);

        public static bool Motion
        {
            get
            {
                int enabled;
                return !SystemInformation.HighContrast && !SystemInformation.TerminalServerSession &&
                    SystemParametersInfo(0x1042, 0, out enabled, 0) && enabled != 0; // SPI_GETCLIENTAREAANIMATION
            }
        }

        public static void Style(Control control)
        {
            if (control is Panel || control is UserControl || control is Label)
                control.BackColor = Color.Transparent;
            LinkLabel link = control as LinkLabel;
            if (link != null)
            {
                link.LinkBehavior = LinkBehavior.HoverUnderline;
                link.LinkColor = link.VisitedLinkColor = Blue;
                link.ActiveLinkColor = Ink;
                link.DisabledLinkColor = Muted;
            }
            TextBox input = control as TextBox;
            if (input != null || control is ListControl || control is ListView)
            {
                control.ForeColor = Ink;
                control.BackColor = Input;
                if (input != null && input.BorderStyle != BorderStyle.None)
                {
                    input.BorderStyle = BorderStyle.FixedSingle;
                    if (input.ReadOnly) input.BackColor = Dark ? Card : Color.FromArgb(245, 251, 250);
                }
            }
            foreach (Control child in control.Controls) Style(child);
        }

        public static TableLayoutPanel Row(params float[] widths)
        {
            var result = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = widths.Length,
                Margin = Padding.Empty, RowCount = 1, BackColor = Color.Transparent };
            result.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            foreach (float width in widths)
                result.ColumnStyles.Add(width == 0 ? new ColumnStyle(SizeType.AutoSize) :
                    new ColumnStyle(width < 0 ? SizeType.Absolute : SizeType.Percent, Math.Abs(width)));
            return result;
        }
    }

    internal class AcrylicWindow : Form
    {
        private Bitmap backdrop;
        private Rectangle panelBounds;
        protected BrandHeader Brand { get; private set; }
        private TableLayoutPanel mainCard;

        public AcrylicWindow()
        {
            Icon = Thixis.AppIcon;
            DoubleBuffered = true;
            ResizeRedraw = true;
            BackColor = Thixis.Canvas;
            ForeColor = Thixis.Ink;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Thixis.StyleTitleBar(Handle);
        }

        protected TableLayoutPanel MainLayout(string role, Label status)
        {
            Text = "Thixis · " + role;
            Font = new Font("Microsoft YaHei UI", 10);
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(700, 592);
            MinimumSize = new Size(634, 616);

            var layout = Thixis.Row(100);
            layout.RowStyles.Clear();
            layout.Padding = new Padding(24, 0, 24, 0);
            layout.RowCount = 3;
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 88));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 56));
            Brand = new BrandHeader { Role = role };
            layout.Controls.Add(Brand, 0, 0);
            mainCard = Thixis.Row(100);
            mainCard.RowStyles.Clear();
            mainCard.Padding = new Padding(23, 20, 23, 20);
            layout.Controls.Add(mainCard, 0, 1);
            status.Dock = DockStyle.Fill;
            status.UseMnemonic = false;
            status.AutoEllipsis = true;
            status.Margin = new Padding(30, 0, 3, 0);
            status.TextAlign = ContentAlignment.MiddleLeft;
            status.ForeColor = Thixis.Muted;
            layout.Controls.Add(status, 0, 2);
            layout.Paint += delegate(object sender, PaintEventArgs e) {
                float s = e.Graphics.DpiX / 96f;
                Art.Icon(e.Graphics, Glyph.Info, 30 * s, layout.Height - 37 * s, 18 * s, Thixis.Blue);
            };
            Controls.Add(layout);
            return mainCard;
        }

        protected override void OnLoad(EventArgs e)
        {
            if (!Text.StartsWith("Thixis", StringComparison.Ordinal)) Text = "Thixis · " + Text;
            Thixis.Style(this);
            base.OnLoad(e);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (ClientSize.Width < 1 || ClientSize.Height < 1) return;
            float s = e.Graphics.DpiX / 96f;
            Rectangle panel = mainCard == null ? Rectangle.Inflate(ClientRectangle, -(int)(7 * s), -(int)(7 * s)) :
                mainCard.Bounds;
            if (backdrop == null || backdrop.Size != ClientSize || panel != panelBounds)
            {
                if (backdrop != null) backdrop.Dispose();
                panelBounds = panel;
                backdrop = Acrylic(ClientSize, panel, s, mainCard != null);
            }
            e.Graphics.DrawImageUnscaled(backdrop, 0, 0);
        }

        // Composite the panel once so transparent child controls can
        // reuse its shadow without repeatedly painting every layer.
        private static Bitmap Acrylic(Size size, Rectangle panel, float s, bool main)
        {
            Bitmap result = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(result))
            {
                g.Clear(Thixis.Canvas);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float radius = (main ? 22 : 14) * s;
                int spread = main ? 18 : 7;
                Color shade = Thixis.Dark ? Color.Black : Color.FromArgb(22, 70, 69);
                Color rim = Thixis.Dark ? Color.FromArgb(47, 68, 72) : Color.FromArgb(226, 238, 237);
                for (int i = spread; i >= 0; i--)
                {
                    float d = i * s;
                    var shadow = RectangleF.Inflate(panel, d, d);
                    shadow.Offset(0, (main ? 5 : 2) * s);
                    int alpha = 1 + (int)(4 * Math.Pow(1 - (double)i / spread, 2));
                    Art.Tile(g, shadow, radius + d, Color.FromArgb(alpha, shade), Color.Transparent, 0);
                }
                Art.Tile(g, panel, radius, Thixis.Card, rim, s);
            }
            return result;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && backdrop != null) backdrop.Dispose();
            base.Dispose(disposing);
        }
    }

    internal sealed class BrandHeader : Control
    {
        public string Role;
        private Color tone = Thixis.Blue;
        public BrandHeader()
        {
            SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw, true);
            DoubleBuffered = true;
            Dock = DockStyle.Fill;
            Margin = Padding.Empty;
            BackColor = Color.Transparent;
            AccessibleRole = AccessibleRole.StaticText;
        }
        public void State(string caption, Color color)
        {
            if (caption == Text && tone == color) return;
            Text = caption;
            tone = color;
            AccessibleName = "Thixis " + Role + "，" + caption;
            Invalidate();
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            float s = g.DpiX / 96f;
            float cy = Height / 2f;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Art.Mark(g, 6 * s, cy - 20 * s, 40 * s, Thixis.Ink);
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
            using (var face = new Font("Segoe UI", 23, FontStyle.Bold))
            using (var role = new Font(Font.FontFamily, 11, FontStyle.Bold))
            using (var pen = new Pen(Color.FromArgb(100, Thixis.Blue), s))
            {
                int x = (int)(60 * s);
                TextRenderer.DrawText(g, "Thixis", face, new Rectangle(x, 0, Width, Height), Thixis.Ink, flags);
                x += TextRenderer.MeasureText(g, "Thixis", face, Size.Empty, flags).Width + (int)(18 * s);
                g.DrawLine(pen, x, cy - 10 * s, x, cy + 10 * s);
                TextRenderer.DrawText(g, Role, role, new Rectangle(x + (int)(17 * s), 0, Width, Height), Thixis.Muted, flags);
            }
            int w = TextRenderer.MeasureText(g, Text, Font, Size.Empty, flags).Width;
            float left = Width - w - 47 * s;
            Art.Tile(g, new RectangleF(left, cy - 16 * s, w + 43 * s, 32 * s), 16 * s,
                Color.FromArgb(17, tone), Color.FromArgb(30, tone), s);
            using (var dot = new SolidBrush(tone))
            using (var glow = new SolidBrush(Color.FromArgb(28, tone)))
            {
                g.FillEllipse(glow, left + 10 * s, cy - 7 * s, 14 * s, 14 * s);
                g.FillEllipse(dot, left + 13 * s, cy - 4 * s, 8 * s, 8 * s);
            }
            TextRenderer.DrawText(g, Text, Font, new Rectangle((int)(left + 29 * s), 0, w + 4, Height), tone, flags);
        }
    }
}
