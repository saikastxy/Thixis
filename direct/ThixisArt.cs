using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace LanDesktop.Direct
{
    internal enum Glyph
    {
        None, Desktop, Users, Key, Shield, Network, Refresh, Terminal, Folder, Document, Clipboard,
        Connect, Share, Stop, Eye, Hidden, Copy, Check, Zoom, Fit, Power, Collapse, Expand, Info, Performance
    }

    // Vector paths are shared by the app icon, the acrylic controls and the viewer.
    internal static class Art
    {
        public static GraphicsPath Round(RectangleF box, float radius)
        {
            GraphicsPath path = new GraphicsPath();
            float d = Math.Min(2 * radius, Math.Min(box.Width, box.Height));
            if (d <= 0) return path;
            path.AddArc(box.Left, box.Top, d, d, 180, 90);
            path.AddArc(box.Right - d, box.Top, d, d, 270, 90);
            path.AddArc(box.Right - d, box.Bottom - d, d, d, 0, 90);
            path.AddArc(box.Left, box.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static void Tile(Graphics g, RectangleF box, float radius, Color color, Color border, float width)
        {
            if (box.Width <= 0 || box.Height <= 0) return;
            using (var path = Round(box, radius))
            using (var brush = new SolidBrush(color))
            {
                g.FillPath(brush, path);
                if (border.A != 0)
                    using (var pen = new Pen(border, width)) g.DrawPath(pen, path);
            }
        }

        public static Color Mix(Color a, Color b, float t)
        {
            return Color.FromArgb((int)(a.A + (b.A - a.A) * t), (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }

        public static Color Gray(int value) { return Color.FromArgb(value, value, value); }
        public static readonly Color Ink = Gray(35);
        public static readonly Color LightTeal = Color.FromArgb(0, 133, 130);
        public static readonly Color DarkTeal = Color.FromArgb(49, 207, 191);

        // Centered on an 84-unit square. The T's cap and tip follow the 45-degree cuts of the X.
        private static PointF[] Cross(float end, float offset)
        {
            float inner = end - offset;
            return new[] {
                new PointF(-end, -inner), new PointF(-inner, -end), new PointF(0, -offset),
                new PointF(inner, -end), new PointF(end, -inner), new PointF(offset, 0),
                new PointF(end, inner), new PointF(inner, end), new PointF(0, offset),
                new PointF(-inner, end), new PointF(-end, inner), new PointF(-offset, 0)
            };
        }

        private static PointF[] Tee(float tip, float width)
        {
            float cap = 42 - tip, shoulder = 42 - width, half = width / 2;
            return new[] {
                new PointF(-cap, -42), new PointF(cap, -42), new PointF(cap - width, -shoulder),
                new PointF(half, -shoulder), new PointF(half, -tip - half), new PointF(0, -tip),
                new PointF(-half, -tip - half), new PointF(-half, -shoulder), new PointF(width - cap, -shoulder)
            };
        }

        private static readonly PointF[] MarkX = Cross(32, 6), MarkT = Tee(15, 5);
        private static readonly PointF[] Diamond = {
            new PointF(30, -36), new PointF(36, -42), new PointF(42, -36), new PointF(36, -30)
        };
        // For 16–24 px app icons the diamonds join the X and the T stems get heavier.
        private static readonly PointF[] SmallX = Cross(42, 7), SmallT = Tee(17, 7);

        public static void Mark(Graphics g, float x, float y, float size)
        {
            Mark(g, x, y, size, Ink, LightTeal);
        }

        public static void Mark(Graphics g, float x, float y, float size, Color color, Color accent)
        {
            if (size <= 0) return;
            var saved = g.Save();
            try
            {
                g.TranslateTransform(x + size / 2, y + size / 2);
                g.ScaleTransform(size / 84, size / 84);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                bool small = size < 24;
                using (var ink = new SolidBrush(color))
                using (var highlight = new SolidBrush(accent))
                {
                    g.FillPolygon(ink, small ? SmallX : MarkX);
                    for (int side = 0; side < 4; side++)
                    {
                        g.FillPolygon(ink, small ? SmallT : MarkT);
                        if (!small) g.FillPolygon(side == 0 ? highlight : ink, Diamond);
                        g.RotateTransform(90);
                    }
                }
            }
            finally { g.Restore(saved); }
        }

        public static void Icon(Graphics g, Glyph glyph, float x, float y, float size, Color color)
        {
            if (glyph == Glyph.None) return;
            var saved = g.Save();
            g.TranslateTransform(x, y);
            g.ScaleTransform(size / 24, size / 24);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (Pen p = new Pen(color, 1.9f) { LineJoin = LineJoin.Round,
                StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                switch (glyph)
                {
                    case Glyph.Desktop:
                    case Glyph.Connect:
                    case Glyph.Share:
                        using (var frame = Round(new RectangleF(2, 3, 20, 14), 2.5f)) g.DrawPath(p, frame);
                        g.DrawLine(p, 12, 17, 12, 21); g.DrawLine(p, 8, 21, 16, 21);
                        if (glyph == Glyph.Connect) { Lines(g, p, 11, 7, 14, 10, 11, 13); g.DrawLine(p, 8, 10, 14, 10); }
                        if (glyph == Glyph.Share) { Lines(g, p, 9, 10, 12, 7, 15, 10); g.DrawLine(p, 12, 7, 12, 13); }
                        break;
                    case Glyph.Users:
                        g.DrawEllipse(p, 5, 4, 7, 7); g.DrawArc(p, 1.5f, 14, 14, 11, 180, 180);
                        g.DrawArc(p, 12, 4, 7, 7, -63, 126); g.DrawArc(p, 10, 14, 12, 11, -69, 69);
                        break;
                    case Glyph.Key:
                        g.DrawEllipse(p, 2, 10, 11, 11); Lines(g, p, 12, 12, 21, 3, 22, 4);
                        g.DrawLine(p, 18, 6, 21, 9); g.DrawLine(p, 7, 16, 7.2f, 16);
                        break;
                    case Glyph.Shield:
                        Lines(g, p, 12, 2, 21, 6, 20, 14, 17, 18, 12, 22, 7, 18, 4, 14, 3, 6, 12, 2);
                        Lines(g, p, 8, 12, 11, 15, 16, 9);
                        break;
                    case Glyph.Network:
                        g.DrawEllipse(p, 2, 2, 20, 20); g.DrawEllipse(p, 8, 2, 8, 20); g.DrawLine(p, 2, 12, 22, 12);
                        break;
                    case Glyph.Refresh:
                        g.DrawArc(p, 3, 3, 18, 18, 180, 142); Lines(g, p, 20, 3, 20, 8, 15, 8);
                        g.DrawArc(p, 3, 3, 18, 18, 0, 142); Lines(g, p, 4, 21, 4, 16, 9, 16);
                        break;
                    case Glyph.Performance:
                        Lines(g, p, 2, 13, 6, 13, 9, 4, 14, 20, 17, 10, 19, 13, 22, 13);
                        break;
                    case Glyph.Terminal:
                        using (var frame = Round(new RectangleF(2, 4, 20, 16), 3)) g.DrawPath(p, frame);
                        Lines(g, p, 7, 9, 10, 12, 7, 15); g.DrawLine(p, 13, 15, 17, 15);
                        break;
                    case Glyph.Folder:
                        Lines(g, p, 2, 18, 2, 5, 3, 4, 9, 4, 12, 7, 21, 7, 22, 8, 22, 18, 20, 20, 4, 20, 2, 18);
                        g.DrawLine(p, 3, 11, 21, 11);
                        break;
                    case Glyph.Document:
                        Lines(g, p, 5, 2, 14, 2, 19, 7, 19, 22, 5, 22, 5, 2);
                        Lines(g, p, 14, 2, 14, 7, 19, 7);
                        g.DrawLine(p, 9, 12, 15, 12);
                        g.DrawLine(p, 9, 16, 13, 16);
                        break;
                    case Glyph.Clipboard:
                        using (var clip = Round(new RectangleF(8, 2, 8, 5), 2)) g.DrawPath(p, clip);
                        Lines(g, p, 7, 5, 4, 5, 4, 20, 5, 21, 19, 21, 20, 20, 20, 5, 17, 5);
                        g.DrawLine(p, 9, 12, 15, 12); g.DrawLine(p, 9, 16, 13, 16);
                        break;
                    case Glyph.Stop:
                        using (var stop = Round(new RectangleF(5, 5, 14, 14), 3)) g.DrawPath(p, stop);
                        break;
                    case Glyph.Power:
                        g.DrawArc(p, 3, 3, 18, 18, -54, 288); g.DrawLine(p, 12, 2, 12, 11);
                        break;
                    case Glyph.Eye:
                    case Glyph.Hidden:
                        g.DrawBezier(p, 2, 12, 7, 3, 17, 3, 22, 12); g.DrawBezier(p, 2, 12, 7, 21, 17, 21, 22, 12);
                        g.DrawEllipse(p, 9, 9, 6, 6);
                        if (glyph == Glyph.Hidden) g.DrawLine(p, 4, 4, 20, 20);
                        break;
                    case Glyph.Copy:
                        using (var paper = Round(new RectangleF(8, 8, 13, 13), 2)) g.DrawPath(p, paper);
                        Lines(g, p, 4, 16, 3, 15, 3, 4, 4, 3, 15, 3, 16, 4);
                        break;
                    case Glyph.Check: Lines(g, p, 4, 12, 10, 18, 20, 6); break;
                    case Glyph.Zoom: g.DrawEllipse(p, 3, 3, 14, 14); g.DrawLine(p, 15, 15, 21, 21);
                        g.DrawLine(p, 7, 10, 13, 10); g.DrawLine(p, 10, 7, 10, 13); break;
                    case Glyph.Fit:
                        Lines(g, p, 3, 9, 3, 4, 8, 4); Lines(g, p, 16, 4, 21, 4, 21, 9);
                        Lines(g, p, 3, 15, 3, 20, 8, 20); Lines(g, p, 16, 20, 21, 20, 21, 15);
                        break;
                    case Glyph.Collapse: Lines(g, p, 9, 5, 16, 12, 9, 19); break;
                    case Glyph.Expand: Lines(g, p, 15, 5, 8, 12, 15, 19); break;
                    case Glyph.Info:
                        g.DrawEllipse(p, 2, 2, 20, 20); g.DrawLine(p, 12, 11, 12, 17); g.DrawLine(p, 12, 7, 12, 7.2f);
                        break;
                }
            }
            g.Restore(saved);
        }

        private static void Lines(Graphics g, Pen p, params int[] xy)
        {
            var points = new Point[xy.Length / 2];
            for (int i = 0; i < points.Length; i++) points[i] = new Point(xy[2 * i], xy[2 * i + 1]);
            g.DrawLines(p, points);
        }
    }
}
