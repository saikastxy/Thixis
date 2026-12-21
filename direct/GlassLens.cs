using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace LanDesktop.Controller
{
    // A capsule's signed distance controls hit testing, coverage, the bevel normal
    // and the refraction profile. Only the source patch changes between frames.
    internal sealed class GlassLens : IDisposable
    {
        private struct Sample
        {
            public int Index, RaisedIndex;
            public byte Tint, Shade, Coverage, Diffusion;
        }

        private readonly Sample[] map;
        private readonly int[] source, output, offsets;
        private byte[] row = new byte[0];
        private readonly Bitmap patch;
        private readonly int width, height;
        private readonly Rectangle bounds;

        internal static double Distance(double x, double y, double w, double h)
        {
            double radius = Math.Min(w, h) / 2;
            double dx = Math.Max(Math.Abs(x - w / 2) - (w / 2 - radius), 0);
            double dy = Math.Max(Math.Abs(y - h / 2) - (h / 2 - radius), 0);
            return Math.Sqrt(dx * dx + dy * dy) - radius;
        }

        public GlassLens(Size size)
        {
            width = size.Width;
            height = size.Height;
            bounds = new Rectangle(Point.Empty, size);
            patch = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            map = new Sample[width * height];
            source = new int[map.Length];
            output = new int[map.Length];
            offsets = new int[width];

            double bevel = Math.Min(width, height) * .27;
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                double px = x + .5, py = y + .5;
                double d = Distance(px, py, width, height);
                if (d >= .5) continue;
                // Screen-space gradient of the SDF is the outward unit normal.
                double nx = Distance(px + .5, py, width, height) - Distance(px - .5, py, width, height);
                double ny = Distance(px, py + .5, width, height) - Distance(px, py - .5, width, height);
                double edge = Math.Max(0, 1 + Math.Min(0, d) / bevel);
                double bend = bevel * .69 * edge * edge;
                double light = -nx * .48 - ny * .86;
                double rim = Math.Max(0, 1 - Math.Abs(d + 1) / 1.6);
                double highlight = rim * (.50 + .46 * light) + edge * edge * .20 * Math.Abs(light);
                // Let more of the refracted desktop through while keeping the rim bright.
                double tint = .52 - .24 * edge + highlight + .04 * (.5 - py / height);
                double shade = Math.Max(0, -light) * edge * .10 + Math.Max(0, d + 1) * .09;
                map[y * width + x] = new Sample {
                    Index = SampleIndex(x - nx * bend, y - ny * bend),
                    RaisedIndex = SampleIndex(x - nx * (bend + bevel * .5 * edge), y - ny * (bend + bevel * .5 * edge)),
                    Tint = (byte)(255 * Math.Min(1, tint)),
                    Shade = (byte)(255 * shade),
                    Diffusion = d <= -2.5 ? (byte)(120 * (1 - edge)) : (byte)0,
                    Coverage = (byte)(255 * Math.Min(1, .5 - d))
                };
            }
        }

        public Size Size { get { return bounds.Size; } }

        private int SampleIndex(double x, double y)
        {
            int sx = Math.Max(1, Math.Min(width - 2, (int)Math.Round(x)));
            int sy = Math.Max(1, Math.Min(height - 2, (int)Math.Round(y)));
            return sy * width + sx;
        }

        // Packed integer math keeps the lens filter local and cheap.
        private static int Blend(int a, int b, int weight)
        {
            int inverse = 256 - weight;
            int rb = (((a & 0xff00ff) * inverse + (b & 0xff00ff) * weight) >> 8) & 0xff00ff;
            int green = (((a & 0xff00) * inverse + (b & 0xff00) * weight) >> 8) & 0xff00;
            return rb | green;
        }

        // DrawImage can convert an entire 4K 24bpp frame even for a tiny crop.
        // Read only the spans under this lens, respecting native stride and format.
        private void ReadPatch(BitmapData frame, Rectangle display, Rectangle box)
        {
            if (frame == null || display.IsEmpty)
            {
                for (int i = 0; i < source.Length; i++) source[i] = 0xd8d8d8;
                return;
            }
            double sx = (double)frame.Width / display.Width, sy = (double)frame.Height / display.Height;
            int bpp = Image.GetPixelFormatSize(frame.PixelFormat) / 8;
            int first = 0;
            for (int x = 0; x < width; x++)
            {
                int px = Math.Max(0, Math.Min(frame.Width - 1, (int)((box.X + x + .5 - display.X) * sx)));
                if (x == 0) first = px;
                offsets[x] = (px - first) * bpp;
            }
            int length = offsets[width - 1] + bpp;
            if (row.Length < length) row = new byte[length];
            int dst = 0;
            for (int y = 0; y < height; y++)
            {
                int py = Math.Max(0, Math.Min(frame.Height - 1, (int)((box.Y + y + .5 - display.Y) * sy)));
                Marshal.Copy(IntPtr.Add(frame.Scan0, frame.Stride * py + first * bpp), row, 0, length);
                for (int x = 0; x < width; x++)
                {
                    int k = offsets[x];
                    source[dst++] = row[k] | row[k + 1] << 8 | row[k + 2] << 16;
                }
            }
        }

        public void Draw(Graphics canvas, BitmapData frame, Rectangle display, Rectangle box,
            Color tint, float hover, float press)
        {
            ReadPatch(frame, display, box);
            var data = patch.LockBits(bounds, ImageLockMode.WriteOnly, patch.PixelFormat);
            try
            {
                int wash = tint.ToArgb();
                int lift = (int)(28 * hover), indent = (int)(28 * press);
                int bend = (int)(196 * hover * (1 - press));
                for (int i = 0; i < map.Length; i++)
                {
                    Sample tap = map[i];
                    if (tap.Coverage == 0) continue;
                    int j = tap.Index;
                    int blur = Blend(Blend(source[j - 1], source[j + 1], 128),
                        Blend(source[j - width], source[j + width], 128), 128);
                    int refracted = Blend(source[j], blur, 168);
                    // Soften fine strokes behind the label without blurring the rim.
                    // Only interior samples have two pixels of clearance on all sides.
                    if (tap.Diffusion != 0)
                    {
                        int a = 2 * width - 2, b = 2 * width + 2;
                        int diagonals = Blend(Blend(source[j - a], source[j + a], 128),
                            Blend(source[j - b], source[j + b], 128), 128);
                        refracted = Blend(refracted, diagonals, tap.Diffusion);
                    }
                    if (bend != 0 && tap.RaisedIndex != j)
                        refracted = Blend(refracted, source[tap.RaisedIndex], bend);
                    int color = Blend(refracted, wash, Math.Min(256, tap.Tint + lift));
                    output[i] = (tap.Coverage << 24) | Blend(color, 0x303030, tap.Shade + indent);
                }
                Marshal.Copy(output, 0, data.Scan0, output.Length);
            }
            finally { patch.UnlockBits(data); }
            canvas.DrawImageUnscaled(patch, box.Location);
        }

        public void Dispose() { patch.Dispose(); }
    }
}
