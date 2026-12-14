using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Forms;
using LanDesktop.Direct;

namespace LanDesktop.Controller
{
    internal enum GlassAction { None, Fold, Disconnect, ResetInput, Clipboard, Files, Terminal, Pixels, Status }

    // The glass is composited after the frame; it never becomes part of the
    // decoded desktop or its input coordinate system.
    internal sealed class GlassToolbar : IDisposable
    {
        private sealed class Item
        {
            public readonly GlassAction Action;
            public readonly Tween Hover, Press;
            public Rectangle Bounds;
            public GlassLens Lens;
            public Item(ViewerSurface owner, GlassAction action)
            {
                Action = action;
                Hover = new Tween(owner, 155);
                Press = new Tween(owner, 105);
            }
        }

        private readonly ViewerSurface surface;
        private readonly Action<GlassAction> invoke;
        private readonly Item[] items = new Item[(int)GlassAction.Status + 1];
        private readonly ToolTip hint = new ToolTip();
        private readonly Timer delay = new Timer { Interval = 360 };
        private readonly Font caption = new Font("Microsoft YaHei UI", 9.5f);
        private Item hovered, held;
        private MouseButtons heldButton;
        private bool connected, files, offer, ended, bottom, labels;
        private string state = "正在连接被控端…";
        private float scale;
        internal bool Folded { get; private set; }
        internal bool Holding { get { return held != null; } }

        public GlassToolbar(ViewerSurface control, Action<GlassAction> perform)
        {
            surface = control;
            invoke = perform;
            for (int i = 1; i < items.Length; i++) items[i] = new Item(surface, (GlassAction)i);
            delay.Tick += delegate {
                delay.Stop();
                if (hovered == null || Holding || !surface.Visible || !surface.IsHandleCreated) return;
                Rectangle box = hovered.Bounds;
                int y = box.Top < surface.Height / 2 ? box.Bottom + 5 : box.Top - (int)(44 * scale);
                hint.Show(Description(hovered.Action), surface, Math.Max(0, Math.Min(box.Left,
                    surface.ClientSize.Width - (int)(220 * scale))), y, 3800);
            };
        }

        public void Update(string text, bool approved, bool hasFiles, bool pending, bool stopped)
        {
            if (text == state && connected == approved && files == hasFiles && offer == pending && ended == stopped)
                return;
            state = text;
            connected = approved;
            files = hasFiles;
            offer = pending;
            ended = stopped;
            if (ended) Folded = false;
            Refit();
            surface.Invalidate();
        }

        public void Refit()
        {
            Rectangle view = Rectangle.Intersect(surface.FrameBounds, surface.ClientRectangle);
            if (view.Width < 320 || view.Height < 110) view = surface.ClientRectangle;
            for (int i = 1; i < items.Length; i++) items[i].Bounds = Rectangle.Empty;
            if (view.Width < 140 || view.Height < 80) return;

            scale = Math.Min(surface.DeviceDpi / 96f, Math.Min(view.Width / 380f, view.Height / 116f));
            int gap = Math.Max(3, (int)(8 * scale));
            int margin = (int)(15 * scale), height = (int)Math.Round(42 * scale);
            labels = view.Width >= 840 * scale && scale >= .95f;
            int x = view.Right - margin;
            int y = bottom ? view.Bottom - margin - height : view.Top + margin;
            for (int i = 1; i < (int)GlassAction.Status; i++)
            {
                Item item = items[i];
                if (item.Action == GlassAction.Fold && !connected) continue;
                if (Folded && item.Action != GlassAction.Fold && item.Action != GlassAction.ResetInput) continue;
                if (!connected && item.Action != GlassAction.Disconnect && item.Action != GlassAction.Clipboard) continue;
                if (item.Action == GlassAction.Files && !files) continue;
                int width = height;
                if (labels && !Folded && item.Action != GlassAction.Fold)
                    width = (int)((item.Action == GlassAction.ResetInput ? 118 : item.Action == GlassAction.Clipboard ? 101 : 90) * scale);
                x -= width;
                item.Bounds = new Rectangle(x, y, width, height);
                x -= gap;
            }
            if (connected && !Folded && !surface.FrameBounds.IsEmpty)
            {
                int heightInfo = (int)(34 * scale);
                int w = Math.Min((int)(313 * scale), view.Width - 2 * margin);
                items[(int)GlassAction.Status].Bounds = new Rectangle(view.Left + margin,
                    bottom ? view.Top + margin : view.Bottom - margin - heightInfo, w, heightInfo);
            }
            if (hovered != null && hovered.Bounds.IsEmpty) Hover(null);
        }

        internal Rectangle BoundsOf(GlassAction action) { return items[(int)action].Bounds; }

        public GlassAction Hit(Point position)
        {
            for (int i = 1; i < items.Length; i++)
            {
                Rectangle r = items[i].Bounds;
                if (r.Contains(position) && GlassLens.Distance(position.X - r.X + .5, position.Y - r.Y + .5,
                    r.Width, r.Height) <= 0) return items[i].Action;
            }
            return GlassAction.None;
        }

        private string Label(GlassAction action)
        {
            switch (action)
            {
                case GlassAction.Pixels: return surface.OriginalPixels ? "适应" : "100%";
                case GlassAction.Terminal: return "终端";
                case GlassAction.Files: return offer ? "待收" : "文件";
                case GlassAction.Clipboard: return "剪贴板";
                case GlassAction.ResetInput: return "重置键鼠";
                case GlassAction.Disconnect: return ended ? "关闭" : "断开";
                default: return "";
            }
        }

        internal string Description(GlassAction action)
        {
            switch (action)
            {
                case GlassAction.Pixels: return surface.OriginalPixels ? "适应窗口" : "原始像素 100%";
                case GlassAction.Terminal: return "远程终端";
                case GlassAction.Files: return offer ? "文件传输 · 有文件待接收" : "文件传输";
                case GlassAction.Clipboard: return "远程剪贴板";
                case GlassAction.ResetInput: return "重置键鼠 · Ctrl + Shift + F12";
                case GlassAction.Disconnect: return ended ? "关闭窗口" : "断开连接";
                case GlassAction.Fold: return (Folded ? "展开工具" : "收起工具") +
                    (bottom ? " · 右键移到右上角" : " · 右键移到右下角");
                case GlassAction.Status: return state + "\n点击收起工具";
                default: return "";
            }
        }

        private Glyph Symbol(GlassAction action)
        {
            switch (action)
            {
                case GlassAction.Pixels: return surface.OriginalPixels ? Glyph.Fit : Glyph.Zoom;
                case GlassAction.Terminal: return Glyph.Terminal;
                case GlassAction.Files: return Glyph.Folder;
                case GlassAction.Clipboard: return Glyph.Clipboard;
                case GlassAction.ResetInput: return Glyph.Refresh;
                case GlassAction.Disconnect: return Glyph.Power;
                case GlassAction.Fold: return Folded ? Glyph.Expand : Glyph.Collapse;
                default: return Glyph.Info;
            }
        }

        private void Hover(Item next)
        {
            if (hovered == next) return;
            delay.Stop();
            if (hovered != null)
            {
                hovered.Hover.To(0);
                if (surface.IsHandleCreated) hint.Hide(surface);
            }
            hovered = next;
            if (next != null)
            {
                next.Hover.To(1);
                delay.Start();
            }
        }

        public bool Move(Point location)
        {
            Item hit = items[(int)Hit(location)];
            Hover(hit);
            return hit != null || Holding;
        }

        public bool Down(MouseEventArgs e)
        {
            if (Holding) return true;
            Item hit = items[(int)Hit(e.Location)];
            if (hit == null) return false;
            delay.Stop();
            hint.Hide(surface);
            held = hit;
            heldButton = e.Button;
            hit.Press.To(1);
            surface.Capture = true;
            return true;
        }

        public void Cancel()
        {
            Hover(null);
            if (held != null) held.Press.To(0);
            held = null;
        }

        public bool Up(MouseEventArgs e)
        {
            if (!Holding) return false;
            if (e.Button != heldButton) return true;
            var action = held.Action;
            Cancel();
            surface.Capture = false;
            if (Hit(e.Location) == action)
            {
                if (e.Button == MouseButtons.Right && action == GlassAction.Fold)
                {
                    bottom = !bottom;
                    Refit();
                    surface.Invalidate();
                }
                else if (e.Button == MouseButtons.Left) Run(action);
            }
            return true;
        }

        internal void Run(GlassAction action)
        {
            if (action == GlassAction.ResetInput)
            {
                // The shortcut must work even when the frame is stalled or the view is too small.
                if (connected) invoke(action);
                return;
            }
            if (action == GlassAction.None || BoundsOf(action).IsEmpty) return;
            if (action == GlassAction.Fold || action == GlassAction.Status)
            {
                Folded = !Folded;
                Refit();
                surface.Invalidate();
            }
            else invoke(action);
        }

        public void Paint(Graphics g, Bitmap frame)
        {
            if (frame == null)
            {
                int center = surface.ClientSize.Height / 2;
                float side = 46 * scale;
                Art.Mark(g, (surface.Width - side) / 2, center - side, side, Thixis.Ink);
                TextRenderer.DrawText(g, state, surface.Font, new Rectangle(24, center + 12,
                    Math.Max(1, surface.ClientSize.Width - 48), Math.Max(1, center - 25)), Thixis.Ink,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            }
            BitmapData data = null;
            try
            {
                if (frame != null)
                {
                    PixelFormat format = Image.GetPixelFormatSize(frame.PixelFormat) == 32 ?
                        frame.PixelFormat : PixelFormat.Format24bppRgb;
                    data = frame.LockBits(new Rectangle(Point.Empty, frame.Size), ImageLockMode.ReadOnly, format);
                }
                DrawItems(g, data);
            }
            finally { if (data != null) frame.UnlockBits(data); }
        }

        private void DrawText(Graphics g, string text, Rectangle box, Color color, bool centered)
        {
            using (var ink = new SolidBrush(color))
            using (var format = new StringFormat(StringFormatFlags.NoWrap))
            {
                format.Alignment = centered ? StringAlignment.Center : StringAlignment.Near;
                format.LineAlignment = StringAlignment.Center;
                format.Trimming = StringTrimming.EllipsisCharacter;
                g.DrawString(text, caption, ink, box, format);
            }
        }

        private void DrawItems(Graphics g, BitmapData frame)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            for (int i = 1; i < items.Length; i++)
            {
                Item item = items[i];
                Rectangle r = item.Bounds;
                if (r.IsEmpty) continue;
                if (item.Lens == null || item.Lens.Size != r.Size)
                {
                    if (item.Lens != null) item.Lens.Dispose();
                    item.Lens = new GlassLens(r.Size);
                }
                float hot = item.Hover.Value, down = item.Press.Value;
                bool danger = item.Action == GlassAction.Disconnect;
                Color wash = danger ? Color.FromArgb(255, 242, 241) : Color.FromArgb(239, 255, 252);
                for (int k = 1; k <= 4; k++)
                {
                    RectangleF halo = RectangleF.Inflate(r, k * scale, k * scale);
                    halo.Offset(0, (2 + hot) * scale);
                    Art.Tile(g, halo, halo.Height / 2, Color.FromArgb(19 - k * 4, 3, 40, 47), Color.Transparent, 0);
                }
                item.Lens.Draw(g, frame, surface.FrameBounds, r, wash, hot, down);
                Art.Tile(g, RectangleF.Inflate(r, -.6f, -.6f), r.Height / 2f, Color.Transparent,
                    Color.FromArgb((int)(149 + 96 * hot), Color.White), 1.15f * scale);
                Color ink = danger ? Color.FromArgb(141, 21, 38) : Color.FromArgb(5, 50, 52);
                if (item.Action == GlassAction.Status)
                {
                    Rectangle line = Rectangle.Inflate(r, -(int)(13 * scale), 0);
                    DrawText(g, state, line, ink, true);
                    continue;
                }
                float size = (21 + hot * 2 - down * 4) * scale;
                float cx = r.X + (r.Width == r.Height ? r.Width * .5f : 23 * scale);
                float cy = r.Y + r.Height / 2f;
                Art.Icon(g, Symbol(item.Action), cx - size / 2, cy - size / 2, size, ink);
                if (r.Width != r.Height)
                {
                    var line = Rectangle.FromLTRB(r.X + (int)(37 * scale), r.Y, r.Right - (int)(7 * scale), r.Bottom);
                    DrawText(g, Label(item.Action), line, ink, false);
                }
                if (offer && (item.Action == GlassAction.Files || (Folded && item.Action == GlassAction.Fold)))
                {
                    float d = 11 * scale;
                    Art.Tile(g, new RectangleF(r.Right - 1.4f * d, r.Y, d, d), d / 2,
                        Color.FromArgb(238, 83, 47), Color.White, 1.6f * scale);
                }
            }
        }

        public void Dispose()
        {
            delay.Dispose();
            hint.Dispose();
            caption.Dispose();
            for (int i = 1; i < items.Length; i++)
                if (items[i].Lens != null) items[i].Lens.Dispose();
        }
    }
}
