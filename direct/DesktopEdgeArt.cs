using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace LanDesktop.Direct
{
    // Four disjoint strips keep both redraws and the layered windows off the
    // desktop interior. All coordinates are relative to the displayed image.
    internal sealed class DesktopEdgeArt : IDisposable
    {
        // Four bytes per pixel, shared by all role combinations and rotations.
        private struct MaskPixel
        {
            public ushort Offset;
            public byte Glow, Dot;
        }

        public readonly Rectangle[] Bounds;
        private readonly MaskPixel[][] mask = new MaskPixel[4][];
        private readonly int[][] pixels = new int[4][];
        private readonly int[] ramp;
        private readonly int perimeter, topCentre;
        private Bitmap[] strips;
        private Color[] palette;
        private int dottedSlots;

        public DesktopEdgeArt(Size size, float scale)
        {
            if (size.Width < 3 || size.Height < 3) throw new ArgumentOutOfRangeException("size");
            if (!(scale > 0) || float.IsInfinity(scale)) throw new ArgumentOutOfRangeException("scale");
            int w = size.Width, h = size.Height;
            int depth = (int)Math.Min((Math.Min(w, h) - 1) / 2, Math.Ceiling(36 * scale));
            Bounds = new[] {
                new Rectangle(0, 0, w, depth), new Rectangle(0, h - depth, w, depth),
                new Rectangle(0, depth, depth, h - 2 * depth),
                new Rectangle(w - depth, depth, depth, h - 2 * depth)
            };
            int length = 2 * (w + h);
            perimeter = Math.Min(length, UInt16.MaxValue + 1);
            topCentre = (int)((double)(w / 2) * perimeter / length);
            ramp = new int[perimeter * 2];
            var glow = new int[depth];
            var stretch = new double[depth];
            for (int d = 0; d < depth; d++)
            {
                double line = Math.Min(1, Math.Max(0, scale * 1.7 - d));
                double fade = Math.Pow(1 - (d + .5) / depth, 3.5);
                glow[d] = (int)(232 * line + 90 * (1 - line) * fade);
                stretch[d] = (double)perimeter / (length - 8 * d);
            }
            for (int i = 0; i < Bounds.Length; i++)
            {
                Rectangle bounds = Bounds[i];
                MaskPixel[] strip = mask[i] = new MaskPixel[bounds.Width * bounds.Height];
                pixels[i] = new int[strip.Length];
                int n = 0;
                for (int y = bounds.Top; y < bounds.Bottom; y++)
                    for (int x = bounds.Left; x < bounds.Right; x++)
                    {
                        int r = w - x - 1, b = h - y - 1;
                        int d = Math.Min(Math.Min(x, r), Math.Min(y, b));
                        // Clockwise distance around the contour through this
                        // pixel. Normalise it back to the outer perimeter.
                        int span = d == y ? x - d : d == r ? w + y - 3 * d :
                            d == b ? w + h + r - 5 * d : 2 * w + h + b - 7 * d;
                        strip[n].Offset = (ushort)(span * stretch[d]);
                        strip[n++].Glow = (byte)glow[d];
                    }
            }
            Dots(w, h, depth, scale);
        }

        // Vogel's sunflower spiral. One continuous pattern across the desktop
        // avoids seams between strips, including the four corners.
        private void Dots(int width, int height, int depth, float scale)
        {
            double step = 6.2 * scale / Math.Sqrt(Math.PI);
            double goldenAngle = Math.PI * (3 - Math.Sqrt(5));
            double cos = Math.Cos(goldenAngle), sin = Math.Sin(goldenAngle);
            double u = 1, v = 0;
            int limit = (int)((width * (double)width + height * (double)height) / (4 * step * step));
            for (int i = 0; i < limit; i++)
            {
                double orbit = step * Math.Sqrt(i);
                double cx = width * .5 + orbit * u, cy = height * .5 + orbit * v;
                // Advance one golden angle without repeating trigonometry.
                double next = u * cos - v * sin;
                v = v * cos + u * sin;
                u = next;
                double d = Math.Min(Math.Min(cx, width - cx), Math.Min(cy, height - cy));
                if (d < 2 * scale || d >= depth) continue;
                double strength = 1 - d / depth;
                double radius = (.64 + .84 * strength) * scale + .5;
                for (int y = Math.Max(0, (int)(cy - radius)); y < Math.Min(height, cy + radius); y++)
                    for (int x = Math.Max(0, (int)(cx - radius)); x < Math.Min(width, cx + radius); x++)
                    {
                        int strip = y < depth ? 0 : y >= height - depth ? 1 : x < depth ? 2 : 3;
                        Rectangle bounds = Bounds[strip];
                        if (!bounds.Contains(x, y)) continue;
                        int index = (y - bounds.Top) * bounds.Width + x - bounds.Left;
                        double dx = x + .5 - cx, dy = y + .5 - cy;
                        double coverage = Math.Min(1, radius - Math.Sqrt(dx * dx + dy * dy));
                        MaskPixel pixel = mask[strip][index];
                        int extra = (int)(188 * strength * coverage) - pixel.Glow;
                        if (extra > pixel.Dot) mask[strip][index].Dot = (byte)extra;
                    }
            }
        }

        private void SetPalette(Color[] colors, int dotted)
        {
            if (palette != null && palette.Length == colors.Length && dottedSlots == dotted)
            {
                int i = 0;
                while (i < colors.Length && palette[i] == colors[i]) i++;
                if (i == colors.Length) return;
            }
            if (palette == null || palette.Length != colors.Length) palette = new Color[colors.Length];
            colors.CopyTo(palette, 0);
            dottedSlots = dotted;
            // Equal arcs, starting with the first participant centered above
            // the image. Blend across each boundary with a smoothstep.
            for (int i = 0; i < perimeter; i++)
            {
                double slot = (double)(i + perimeter - topCentre) * colors.Length / perimeter;
                int current = (int)slot;
                int first = current % colors.Length, second = (current + 1) % colors.Length;
                Color a = colors[first], b = colors[second];
                double t = Math.Min(1, Math.Max(0, (slot - current - .3) / .4));
                t = t * t * (3 - 2 * t);
                // The high byte carries the Agent dot weight, interpolated in
                // lockstep with RGB even for two slots with identical colors.
                int from = dotted >> first & 1, to = dotted >> second & 1;
                int weight = (int)((from + (to - from) * t) * 255 + .5);
                int rgb = (int)(a.R + (b.R - a.R) * t + .5) << 16 |
                    (int)(a.G + (b.G - a.G) * t + .5) << 8 | (int)(a.B + (b.B - a.B) * t + .5);
                ramp[i] = ramp[i + perimeter] = weight << 24 | rgb;
            }
        }

        // Bit i is set when colors[i] represents an Agent. People get only
        // the fine outline and soft glow.
        public void Render(Color[] colors, double turns, int dotted = -1)
        {
            if (colors == null || colors.Length < 1 || colors.Length > 8)
                throw new ArgumentException("Expected one to eight colors.", "colors");
            SetPalette(colors, dotted);
            int start = perimeter - (int)((turns - Math.Floor(turns)) * perimeter);
            for (int i = 0; i < mask.Length; i++)
            {
                MaskPixel[] source = mask[i];
                int[] target = pixels[i];
                for (int j = 0; j < source.Length; j++)
                {
                    MaskPixel sample = source[j];
                    int rgb = ramp[start + sample.Offset];
                    int alpha = sample.Glow + (sample.Dot * ((rgb >> 24 & 255) + 1) >> 8);
                    // Scale red and blue simultaneously. PArgb is required
                    // by both GDI+ and UpdateLayeredWindow (AC_SRC_ALPHA).
                    int factor = alpha + 1;
                    target[j] = alpha << 24 |
                        (((rgb & 0xff00ff) * factor >> 8) & 0xff00ff) |
                        (((rgb & 0xff00) * factor >> 8) & 0xff00);
                }
            }
            if (strips != null) UpdateBitmaps();
        }

        public void CopyTo(int strip, IntPtr destination)
        {
            Marshal.Copy(pixels[strip], 0, destination, pixels[strip].Length);
        }

        // The host writes directly into its top-down DIBs. Only materialize
        // bitmaps for the viewer, which paints into a GDI+ context.
        public Bitmap[] Strips
        {
            get
            {
                if (strips == null)
                {
                    strips = new Bitmap[Bounds.Length];
                    for (int i = 0; i < strips.Length; i++)
                        strips[i] = new Bitmap(Bounds[i].Width, Bounds[i].Height, PixelFormat.Format32bppPArgb);
                    UpdateBitmaps();
                }
                return strips;
            }
        }

        private void UpdateBitmaps()
        {
            for (int i = 0; i < strips.Length; i++)
            {
                Bitmap bitmap = strips[i];
                BitmapData data = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size),
                    ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
                try { CopyTo(i, data.Scan0); }
                finally { bitmap.UnlockBits(data); }
            }
        }

        public void Dispose()
        {
            if (strips != null)
                foreach (Bitmap strip in strips) if (strip != null) strip.Dispose();
        }
    }
}
