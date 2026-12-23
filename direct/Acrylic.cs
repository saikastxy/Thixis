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
        // uses the same colors, including the cached panel background.
        public static readonly bool Dark = UseDarkTheme();
        public static readonly Color Canvas = Art.Gray(Dark ? 23 : 250);
        public static readonly Color Card = Dark ? Art.Gray(34) : Color.White;
        public static readonly Color Input = Dark ? Art.Gray(24) : Color.White;
        public static readonly Color Selection = Art.Gray(Dark ? 60 : 234);
        public static readonly Color Ink = Dark ? Art.Gray(242) : Art.Ink;
        public static readonly Color Muted = Art.Gray(Dark ? 184 : 98);
        public static readonly Color Accent = Art.Gray(Dark ? 213 : 66);
        public static readonly Color Focus = Art.Gray(Dark ? 164 : 110);
        public static readonly Color Line = Art.Gray(Dark ? 80 : 211);
        public static readonly Color Alert = Dark ? Color.White : Color.Black;
        public static readonly Color Teal = Dark ? Art.DarkTeal : Art.LightTeal;
        public static readonly Color Ready = Teal;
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
                link.LinkBehavior = LinkBehavior.AlwaysUnderline;
                link.LinkColor = link.VisitedLinkColor = Accent;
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
                    if (input.ReadOnly) input.BackColor = Dark ? Card : Art.Gray(247);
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

        // Only decorate space left over after laying out the labels and controls.
        public static void DotMatrix(Graphics g, float left, float right, float centerY, int rows, float scale)
        {
            if (scale <= 0 || right - left < 5 * 12 * scale || SystemInformation.HighContrast) return;
            float step = 12 * scale, diameter = 2 * scale;
            int columns = (int)((right - left) / step);
            float x0 = (left + right - (columns - 1) * step - diameter) / 2;
            float y0 = centerY - ((rows - 1) * step + diameter) / 2;
            var previous = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var dot = new SolidBrush(Art.Gray(Dark ? 73 : 206)))
                for (int y = 0; y < rows; y++)
                    for (int x = 0; x < columns; x++)
                        g.FillEllipse(dot, x0 + x * step, y0 + y * step, diameter, diameter);
            g.SmoothingMode = previous;
        }
    }

    internal class AcrylicWindow : ThixisWindow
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

        protected override string HeaderRole { get { return Brand == null ? null : Brand.Role; } }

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
                Art.Icon(e.Graphics, Glyph.Info, 30 * s, layout.Height - 37 * s, 18 * s, Thixis.Muted);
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
            Rectangle panel = mainCard == null ? Rectangle.Inflate(BodyBounds, -(int)(7 * s), -(int)(7 * s)) :
                mainCard.Bounds;
            if (mainCard != null && mainCard.Parent != null) panel.Offset(mainCard.Parent.Location);
            if (backdrop == null || backdrop.Size != ClientSize || panel != panelBounds)
            {
                if (backdrop != null) backdrop.Dispose();
                panelBounds = panel;
                backdrop = PanelBackground(ClientSize, panel, s);
            }
            e.Graphics.DrawImageUnscaled(backdrop, 0, 0);
        }

        // Transparent children reuse the same flat panel and hairline border.
        private static Bitmap PanelBackground(Size size, Rectangle panel, float s)
        {
            Bitmap result = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(result))
            {
                g.Clear(Thixis.Canvas);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Art.Tile(g, panel, 8 * s, Thixis.Card, Thixis.Line, s);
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
        private Color tone = Thixis.Accent;
        private DesktopPresence presence;
        private ToolTip members;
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
            if (presence == null && caption == Text && tone == color) return;
            presence = null;
            if (members != null) members.RemoveAll();
            Text = caption;
            tone = color;
            AccessibleName = "Thixis " + Role + "，" + caption;
            Invalidate();
        }

        public void Connected(DesktopPresence state)
        {
            if (presence == state) return;
            presence = state;
            Text = DesktopEdgeStyle.Count(state.Connected) + " 个控制端";
            string description = DesktopEdgeStyle.Describe(state);
            AccessibleName = "Thixis " + Role + "，" + Text + "，" + description;
            if (members == null) members = new ToolTip { InitialDelay = 250, AutoPopDelay = 12000 };
            members.SetToolTip(this, description);
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && members != null) members.Dispose();
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            float s = g.DpiX / 96f;
            float cy = Height / 2f;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Art.Mark(g, 6 * s, cy - 20 * s, 40 * s, Thixis.Ink, Thixis.Teal);
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine |
                TextFormatFlags.NoPrefix;
            int w = TextRenderer.MeasureText(g, Text, Font, Size.Empty, flags).Width;
            float left = Width - w - 25 * s;
            using (var face = new Font("Segoe UI", 23, FontStyle.Bold))
            using (var role = new Font(Font.FontFamily, 11, FontStyle.Bold))
            using (var pen = new Pen(Thixis.Line, s))
            {
                int x = (int)(60 * s);
                TextRenderer.DrawText(g, "Thixis", face, new Rectangle(x, 0, Width, Height), Thixis.Ink, flags);
                x += TextRenderer.MeasureText(g, "Thixis", face, Size.Empty, flags).Width + (int)(18 * s);
                g.DrawLine(pen, x, cy - 10 * s, x, cy + 10 * s);
                x += (int)(17 * s);
                int roleWidth = TextRenderer.MeasureText(g, Role, role, Size.Empty, flags).Width;
                if (presence != null)
                {
                    int columns = Math.Min(2, DesktopEdgeStyle.Count(presence.Connected));
                    int titleWidth = Math.Max(w, roleWidth);
                    float column = Math.Min(166 * s, (Width - x - titleWidth - 14 * s) / columns);
                    left = Width - column * columns;
                    var line = new Rectangle(x, (int)(cy - 21 * s), titleWidth + 3, (int)(21 * s));
                    TextRenderer.DrawText(g, Role, role, line, Thixis.Ink, flags);
                    line.Offset(0, line.Height);
                    TextRenderer.DrawText(g, Text, Font, line, Thixis.Muted, flags);
                    Thixis.DotMatrix(g, x + titleWidth + 20 * s, left - 20 * s, cy, 5, s);
                    DesktopEdgeStyle.DrawMembers(g, presence, left, cy, 22 * s, column);
                    return;
                }
                int available = Math.Max(0, (int)(left - 14 * s) - x);
                TextRenderer.DrawText(g, Role, role, new Rectangle(x, 0, available, Height),
                    Thixis.Muted, flags | TextFormatFlags.EndEllipsis);
                Thixis.DotMatrix(g, x + roleWidth + 20 * s, left - 20 * s, cy, 5, s);
            }
            if (String.IsNullOrEmpty(Text)) return;
            using (var dot = new SolidBrush(tone))
                g.FillEllipse(dot, left, cy - 3.5f * s, 7 * s, 7 * s);
            TextRenderer.DrawText(g, Text, Font, new Rectangle((int)(left + 16 * s), 0, w + 4, Height),
                tone == Thixis.Ready ? Thixis.Ink : tone, flags);
        }
    }
}
