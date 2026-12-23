using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Forms;
using LanDesktop.Direct;

namespace LanDesktop.Controller
{
    internal enum GlassAction { None, Fold, Pixels, Performance, Terminal, Files, Clipboard, ResetInput, Disconnect, Status }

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
        private bool connected, files, offer, ended, onLeft, performance, retrying;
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
                string text = Description(hovered.Action);
                Size size = TextRenderer.MeasureText(text, caption);
                int gap = (int)(8 * scale);
                int x = onLeft ? box.Right + gap : box.Left - size.Width - 2 * gap;
                int y = box.Top + (box.Height - size.Height - gap) / 2;
                if (hovered.Action == GlassAction.Status) { x = box.Left; y = box.Top - size.Height - 2 * gap; }
                hint.Show(text, surface, Math.Max(0, Math.Min(x, surface.ClientSize.Width - size.Width - gap)),
                    Math.Max(0, y), 3800);
            };
        }

        public void Update(string text, bool approved, bool hasFiles, bool pending, bool stopped,
            bool hasPerformance = false, bool recovering = false)
        {
            if (connected == approved && files == hasFiles && offer == pending && ended == stopped &&
                performance == hasPerformance && retrying == recovering)
            {
                if (text == state) return;
                if (connected && !surface.FrameBounds.IsEmpty)
                {
                    // The FPS counter changes without affecting the toolbar layout.
                    state = text;
                    Rectangle status = BoundsOf(GlassAction.Status);
                    if (!status.IsEmpty) surface.Invalidate(status);
                    return;
                }
            }
            state = text;
            connected = approved;
            performance = hasPerformance;
            files = hasFiles;
            offer = pending;
            ended = stopped;
            retrying = recovering;
            if (ended || retrying) Folded = false;
            Refit();
            surface.Invalidate();
        }

        private bool ShowButton(GlassAction action)
        {
            if (retrying) return action == GlassAction.Disconnect;
            if (surface.Access.ViewOnly && action == GlassAction.ResetInput) return false;
            if (!surface.Access.CanUseTerminal && action == GlassAction.Terminal) return false;
            if (!surface.Access.CanManage && (action == GlassAction.Files || action == GlassAction.Clipboard)) return false;
            if (!connected) return action == GlassAction.Disconnect || action == GlassAction.Clipboard;
            if (Folded) return action == GlassAction.Fold || action == GlassAction.ResetInput;
            if (action == GlassAction.Performance) return performance;
            return action != GlassAction.Files || files;
        }

        public void Refit()
        {
            Rectangle view = Rectangle.Intersect(surface.FrameBounds, surface.ClientRectangle);
            if (view.Width < 140 || view.Height < 80) view = surface.ClientRectangle;
            for (int i = 1; i < items.Length; i++) items[i].Bounds = Rectangle.Empty;
            if (view.Width < 140 || view.Height < 80) { Hover(null); return; }

            // Center the visible buttons as one column, independent of the FPS readout.
            int count = 0;
            for (int i = 1; i < (int)GlassAction.Status; i++)
                if (ShowButton(items[i].Action)) count++;
            const int buttonHeight = 40, spacing = 6, endPadding = 21;
            float columnHeight = count * buttonHeight + (count - 1) * spacing + 2 * endPadding;
            float dpi = surface.DeviceDpi / 96f;
            scale = Math.Min(dpi, Math.Min(view.Width / 180f, view.Height / columnHeight));
            int gap = Math.Max(1, (int)(spacing * scale));
            int height = (int)Math.Round(buttonHeight * scale);
            bool labels = !Folded && view.Width >= 840 * dpi && scale >= .95f * dpi;
            int width = labels ? (int)(106 * dpi) : height;
            int x = onLeft ? view.Left + gap : view.Right - gap - width;
            int y = view.Top + (view.Height - count * height - (count - 1) * gap) / 2;
            for (int i = 1; i < (int)GlassAction.Status; i++)
            {
                Item item = items[i];
                if (!ShowButton(item.Action)) continue;
                item.Bounds = new Rectangle(x, y, width, height);
                y += height + gap;
            }
            if (connected && !Folded && !surface.FrameBounds.IsEmpty)
            {
                int margin = (int)(12 * scale);
                int heightInfo = Math.Min((int)(34 * dpi), view.Height / 4);
                // Leave room for role, viewer count, desktop FPS, resolution and MCP.
                int members = surface.Presence == null ? 0 : DesktopEdgeStyle.Count(surface.Presence.Connected);
                int preferred = members == 0 ? 352 : 404 + members * 25;
                int w = Math.Min((int)(preferred * dpi), view.Width - 2 * margin - width - gap);
                int top = view.Bottom - margin - heightInfo;
                int left = view.Left + margin;
                if (onLeft && top < y) left += width + gap;
                items[(int)GlassAction.Status].Bounds = new Rectangle(left, top, w, heightInfo);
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
                case GlassAction.Fold: return "收起";
                case GlassAction.Pixels: return surface.OriginalPixels ? "适应" : "100%";
                case GlassAction.Performance: return "性能";
                case GlassAction.Terminal: return "终端";
                case GlassAction.Files: return offer ? "待收" : "文件";
                case GlassAction.Clipboard: return "剪贴板";
                case GlassAction.ResetInput: return "重置键鼠";
                case GlassAction.Disconnect: return retrying ? "取消" : ended ? "关闭" : "断开";
                default: return "";
            }
        }

        internal string Description(GlassAction action)
        {
            switch (action)
            {
                case GlassAction.Pixels: return surface.OriginalPixels ? "适应窗口" : "原始像素 100%";
                case GlassAction.Performance: return "被控端性能";
                case GlassAction.Terminal: return "远程终端";
                case GlassAction.Files: return offer ? "文件传输 · 有文件待接收" : "文件传输";
                case GlassAction.Clipboard: return "远程剪贴板";
                case GlassAction.ResetInput: return "重置键鼠 · Ctrl + Shift + F12";
                case GlassAction.Disconnect: return retrying ? "取消重连并关闭窗口" : ended ? "关闭窗口" : "断开连接";
                case GlassAction.Fold: return (Folded ? "展开工具" : "收起工具") +
                    (onLeft ? " · 右键移到右侧" : " · 右键移到左侧");
                case GlassAction.Status: return state +
                    (surface.Presence == null ? "" : "\n" + DesktopEdgeStyle.Describe(surface.Presence)) +
                    (surface.Access.Hint == null ? "" : "\n" + surface.Access.Hint) +
                    "\n点击收起工具";
                default: return "";
            }
        }

        private Glyph Symbol(GlassAction action)
        {
            switch (action)
            {
                case GlassAction.Pixels: return surface.OriginalPixels ? Glyph.Fit : Glyph.Zoom;
                case GlassAction.Performance: return Glyph.Performance;
                case GlassAction.Terminal: return Glyph.Terminal;
                case GlassAction.Files: return Glyph.Folder;
                case GlassAction.Clipboard: return Glyph.Clipboard;
                case GlassAction.ResetInput: return Glyph.Refresh;
                case GlassAction.Disconnect: return Glyph.Power;
                case GlassAction.Fold: return Folded != onLeft ? Glyph.Expand : Glyph.Collapse;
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
                    onLeft = !onLeft;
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
                if (connected && !surface.Access.ViewOnly) invoke(action);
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

        public void Paint(Graphics g, Bitmap frame, Rectangle? damage = null)
        {
            if (frame == null)
            {
                int center = surface.ClientSize.Height / 2;
                float side = 46 * scale;
                int inset = BoundsOf(GlassAction.Disconnect).Width + (int)(16 * scale);
                float x = (surface.Width - side) / 2, y = center - side / 2;
                float edge = Math.Max(inset, surface.Width / 2f - 216 * scale);
                Thixis.DotMatrix(g, edge, x - 18 * scale, y, 5, scale);
                Thixis.DotMatrix(g, x + side + 18 * scale, surface.Width - edge, y, 5, scale);
                Art.Mark(g, x, center - side, side, Thixis.Ink, Thixis.Teal);
                TextRenderer.DrawText(g, state, surface.Font, new Rectangle(inset, center + 12,
                    Math.Max(1, surface.ClientSize.Width - 2 * inset), Math.Max(1, center - 25)), Thixis.Ink,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            }
            // Include the drop shadows. A pointer-only repaint away from the
            // toolbar does not need to lock the desktop or evaluate any lenses.
            Rectangle clip = damage ?? surface.ClientRectangle;
            int margin = 1 + (int)Math.Ceiling(5 * scale);
            clip.Inflate(margin, margin);
            int first = 1;
            while (first < items.Length && (items[first].Bounds.IsEmpty || !clip.IntersectsWith(items[first].Bounds))) first++;
            if (first == items.Length) return;
            BitmapData data = null;
            try
            {
                if (frame != null && !surface.FrameBounds.IsEmpty && !SystemInformation.HighContrast)
                {
                    PixelFormat format = Image.GetPixelFormatSize(frame.PixelFormat) == 32 ?
                        frame.PixelFormat : PixelFormat.Format24bppRgb;
                    data = frame.LockBits(new Rectangle(Point.Empty, frame.Size), ImageLockMode.ReadOnly, format);
                }
                DrawItems(g, data, clip, first);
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

        private void DrawButton(Graphics g, Item item, BitmapData frame, Color wash)
        {
            Rectangle r = item.Bounds;
            float hot = item.Hover.Value, down = item.Press.Value;
            for (int k = 1; k <= 3; k++)
            {
                RectangleF halo = RectangleF.Inflate(r, k * scale, k * scale);
                halo.Offset(0, (1 + hot - down) * scale);
                Art.Tile(g, halo, halo.Height / 2, Color.FromArgb(12 - k * 3, Color.Black), Color.Transparent, 0);
            }
            if (frame == null)
                Art.Tile(g, r, r.Height / 2f, wash, Thixis.Line, scale);
            else
            {
                if (item.Lens == null || item.Lens.Size != r.Size)
                {
                    if (item.Lens != null) item.Lens.Dispose();
                    item.Lens = new GlassLens(r.Size);
                }
                item.Lens.Draw(g, frame, surface.FrameBounds, r, wash, hot, down);
            }
            Color rim = Color.FromArgb((int)((Thixis.Dark ? 68 : 145) + 80 * hot), Color.White);
            Art.Tile(g, RectangleF.Inflate(r, -.5f * scale, -.5f * scale), r.Height / 2f,
                Color.Transparent, rim, scale);
        }

        private void DrawItems(Graphics g, BitmapData frame, Rectangle clip, int first)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            bool dark = Thixis.Dark, contrast = SystemInformation.HighContrast;
            Color normalInk = Art.Gray(dark ? 250 : 16);
            Color disconnectInk = dark ? Color.FromArgb(255, 184, 188) : Color.FromArgb(136, 18, 32);
            Color disconnectWash = dark ? Color.FromArgb(55, 24, 29) : Color.FromArgb(255, 240, 241);
            for (int i = first; i < items.Length; i++)
            {
                Item item = items[i];
                Rectangle r = item.Bounds;
                if (r.IsEmpty || !clip.IntersectsWith(r)) continue;
                float hot = item.Hover.Value, down = item.Press.Value;
                bool danger = item.Action == GlassAction.Disconnect;
                Color ink = danger ? disconnectInk : normalInk;
                if (contrast)
                {
                    bool selected = hot > 0 || down > 0;
                    ink = selected ? SystemColors.HighlightText : SystemColors.WindowText;
                    Art.Tile(g, RectangleF.Inflate(r, -scale, -scale), r.Height / 2f,
                        selected ? SystemColors.Highlight : SystemColors.Window, ink, scale);
                }
                else
                {
                    Color wash = danger ? disconnectWash : Thixis.Card;
                    DrawButton(g, item, frame, Art.Mix(wash, normalInk, .07f * hot + .06f * down));
                }
                if (item.Action == GlassAction.Status)
                {
                    Rectangle line = Rectangle.Inflate(r, -(int)(13 * scale), 0);
                    if (surface.Presence != null)
                    {
                        int count = DesktopEdgeStyle.Count(surface.Presence.Connected);
                        float diameter = Math.Min(16 * scale, Math.Min(line.Height / 2f, line.Width / (count * 1.5f + 3)));
                        if (diameter >= 10)
                        {
                            DesktopEdgeStyle.DrawMembers(g, surface.Presence, line.Left, line.Top + line.Height / 2f, diameter);
                            int used = (int)(count * diameter * 1.5f + 4 * scale);
                            line.X += used;
                            line.Width -= used;
                        }
                    }
                    DrawText(g, state, line, ink, surface.Presence == null);
                    continue;
                }
                bool compact = r.Width == r.Height;
                float size = compact ? Math.Min(22 * surface.DeviceDpi / 96f, r.Height * .65f) : 20 * scale;
                size *= 1 + .05f * hot - .10f * down;
                float cx = r.X + (compact ? r.Width * .5f : 22 * scale);
                float cy = r.Y + r.Height / 2f;
                Art.Icon(g, Symbol(item.Action), cx - size / 2, cy - size / 2, size, ink);
                if (!compact)
                {
                    var line = Rectangle.FromLTRB(r.X + (int)(37 * scale), r.Y, r.Right - (int)(7 * scale), r.Bottom);
                    DrawText(g, Label(item.Action), line, ink, false);
                }
                if (offer && (item.Action == GlassAction.Files || (Folded && item.Action == GlassAction.Fold)))
                {
                    float d = 11 * scale;
                    Art.Tile(g, new RectangleF(r.Right - 1.4f * d, r.Y, d, d), d / 2,
                        contrast ? ink : Thixis.Teal, contrast ? SystemColors.Window : Thixis.Canvas, 1.6f * scale);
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
