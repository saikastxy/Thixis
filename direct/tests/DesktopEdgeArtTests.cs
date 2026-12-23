using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using LanDesktop.Direct;

internal static class DesktopEdgeArtTests
{
    private static readonly Color[] Colors = {
        Color.FromArgb(49, 207, 191), Color.FromArgb(172, 140, 255),
        Color.FromArgb(255, 179, 71), Color.FromArgb(244, 117, 165)
    };

    private static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }

    private static void Geometry(Size size, float scale)
    {
        using (var edge = new DesktopEdgeArt(size, scale))
        {
            edge.Render(Colors, 0);
            var frame = new Rectangle(Point.Empty, size);
            var centre = new Point(size.Width / 2, size.Height / 2);
            int area = 0, depth = edge.Bounds[0].Height;
            Check(edge.Bounds.Length == 4 && depth >= 1 && depth <= Math.Ceiling(scale * 36), "Edge width");
            for (int i = 0; i < edge.Bounds.Length; i++)
            {
                Rectangle box = edge.Bounds[i];
                Check(frame.Contains(box) && !box.Contains(centre) && edge.Strips[i].Size == box.Size,
                    "Strip must stay on the perimeter");
                for (int j = 0; j < i; j++) Check(!box.IntersectsWith(edge.Bounds[j]), "Overlapping strips");
                area += box.Width * box.Height;
            }
            Check(area == size.Width * size.Height - (size.Width - 2 * depth) * (size.Height - 2 * depth),
                "Missing edge pixels");
        }
    }

    private static int[] ReadStrip(DesktopEdgeArt edge, int i)
    {
        // Compare the host's top-down DIB with the viewer's cached bitmap.
        Bitmap strip = edge.Strips[i];
        var data = strip.LockBits(new Rectangle(Point.Empty, strip.Size),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            int[] image = new int[strip.Width * strip.Height], dib = new int[image.Length];
            Marshal.Copy(data.Scan0, image, 0, image.Length);
            IntPtr buffer = Marshal.AllocHGlobal(image.Length * 4);
            try { edge.CopyTo(i, buffer); Marshal.Copy(buffer, dib, 0, dib.Length); }
            finally { Marshal.FreeHGlobal(buffer); }
            Check(image.SequenceEqual(dib), "Host and viewer strips disagree");
            return image;
        }
        finally { strip.UnlockBits(data); }
    }

    private static void Mask()
    {
        using (var edge = new DesktopEdgeArt(new Size(640, 360), 1))
        {
            edge.Render(new[] { Colors[0] }, 0);
            int[] first = ReadStrip(edge, 0);
            edge.Render(new[] { Colors[0] }, .75);
            Check(first.SequenceEqual(ReadStrip(edge, 0)), "Single color changes during rotation");
            int[] alpha = first.Select(pixel => (pixel >> 24) & 255).ToArray();
            // The ends of the top strip are also the outermost left/right edges.
            Check(alpha[320] > 200 && alpha.Skip(alpha.Length - 640 + 36).Take(640 - 72).Max() < 16,
                "Edge does not fade");
            var near = alpha.Skip(640 * 6 + 36).Take(640 - 72);
            Check(near.Max() > 120 && near.Min() < 60, "Missing dots over soft glow");
            edge.Render(Colors, .33);
            Check(alpha.SequenceEqual(ReadStrip(edge, 0).Select(pixel => (pixel >> 24) & 255)),
                "Color changes moved the mask");
            for (int i = 0; i < 4; i++)
                foreach (int pixel in ReadStrip(edge, i))
                {
                    Color c = Color.FromArgb(pixel);
                    Check(c.R <= c.A && c.G <= c.A && c.B <= c.A, "Invalid premultiplied alpha");
                }
        }
    }

    private static void Rotation()
    {
        using (var edge = new DesktopEdgeArt(new Size(960, 540), 1.5f))
        {
            Bitmap top = edge.Strips[0];
            for (int count = 2; count <= Colors.Length; count++)
            {
                Color[] palette = Colors.Take(count).ToArray();
                for (int i = 0; i <= count; i++)
                {
                    edge.Render(palette, (double)i / count);
                    Color expected = palette[(count - i) % count], actual = top.GetPixel(480, 0);
                    Check(Math.Abs(expected.R - actual.R) <= 2 && Math.Abs(expected.G - actual.G) <= 2 &&
                        Math.Abs(expected.B - actual.B) <= 2, "Unequal sectors or wrong direction");
                }
                edge.Render(palette, .5 / count);
                int red = top.GetPixel(480, 0).R;
                Check(red > palette[0].R + 20 && red < palette[count - 1].R - 20, "Missing boundary blend");
            }
        }
    }

    private static int TopOpacity(Bitmap top)
    {
        // Average over a few dots around the centre of the top edge.
        int sum = 0;
        for (int y = 4; y < 14; y++)
            for (int x = top.Width / 2 - 6; x <= top.Width / 2 + 6; x++)
                sum += top.GetPixel(x, y).A;
        return sum;
    }

    private static void AgentSectors()
    {
        using (var edge = new DesktopEdgeArt(new Size(640, 360), 1))
        {
            Color[] pair = { Colors[0], Colors[0] };
            edge.Render(pair, 0, 0);
            Bitmap top = edge.Strips[0];
            int manual = TopOpacity(top);
            Check(manual > 0 && top.GetPixel(320, 0).A > 200, "Manual outline and glow");
            for (int x = 36; x < 604; x++)
                Check(top.GetPixel(x, 6).A == top.GetPixel(320, 6).A, "Dots on manual segment");
            edge.Render(pair, 0, 1);
            int agent = TopOpacity(top);
            Check(agent > manual + 100, "Changing roles without changing colors should update the mask");
            edge.Render(pair, 0, 2);
            Check(TopOpacity(top) == manual, "Dots on the wrong side of a same-color pair");
            edge.Render(pair, .25, 2);
            int blend = TopOpacity(top);
            Check(Math.Abs(2 * blend - manual - agent) < (agent - manual) / 5, "Dot strength must blend at boundary");
            Color[] eight = Colors.Concat(Colors).ToArray();
            for (int i = 0; i < 8; i++)
            {
                edge.Render(eight, i / 8.0, 1 << 7);
                Check(TopOpacity(top) == (i == 1 ? agent : manual), "Eighth Agent arc must rotate with its color");
            }
        }
    }

    private static void Preview(string path)
    {
        using (var image = new Bitmap(1366, 768))
        using (var edge = new DesktopEdgeArt(image.Size, 1.25f))
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.FromArgb(35, 35, 35));
            g.FillRectangle(Brushes.WhiteSmoke, 0, image.Height / 2, image.Width, image.Height / 2);
            edge.Render(Colors, .13, 5);
            for (int i = 0; i < edge.Bounds.Length; i++)
                g.DrawImageUnscaled(edge.Strips[i], edge.Bounds[i].Location);
            image.Save(path, ImageFormat.Png);
        }
    }

    public static void Main(string[] args)
    {
        Geometry(new Size(3, 3), 1);
        Geometry(new Size(24, 9), 1.5f);
        Geometry(new Size(803, 601), 1);
        Geometry(new Size(540, 960), 2);
        Mask();
        Rotation();
        AgentSectors();
        if (args.Length == 1) Preview(args[0]);
        Console.WriteLine("Desktop edge rendering checks passed.");
    }
}
