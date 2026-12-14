using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using LanDesktop.Direct;

internal static class ThixisIcon
{
    // Halve each axis with a 2x2 box average to keep the fine diagonals crisp.
    private static void Halve(Bitmap source, Bitmap target)
    {
        using (var g = Graphics.FromImage(target))
        {
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.DrawImage(source, new Rectangle(0, 0, target.Width, target.Height));
        }
    }

    public static void Main(string[] args)
    {
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };
        using (var output = new BinaryWriter(File.Create(args[0])))
        using (var pixels = new MemoryStream())
        {
            output.Write((short)0);
            output.Write((short)1);
            output.Write((short)sizes.Length);
            foreach (int size in sizes)
            using (var large = new Bitmap(size * 4, size * 4, PixelFormat.Format32bppPArgb))
            using (var half = new Bitmap(size * 2, size * 2, PixelFormat.Format32bppPArgb))
            using (var icon = new Bitmap(size, size, PixelFormat.Format32bppArgb))
            using (var encoded = new MemoryStream())
            {
                using (var g = Graphics.FromImage(large))
                {
                    g.ScaleTransform(4, 4);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    Art.Tile(g, new RectangleF(0, 0, size, size), size * .2f,
                        Color.FromArgb(166, 219, 211), Color.Transparent, 0);
                    int inset = size == 16 ? 1 : size / 8;
                    Art.Mark(g, inset, inset, size - 2 * inset);
                }
                Halve(large, half);
                Halve(half, icon);
                icon.Save(encoded, ImageFormat.Png);
                output.Write((byte)size);
                output.Write((byte)size);
                output.Write((short)0);
                output.Write((short)1);
                output.Write((short)32);
                output.Write((int)encoded.Length);
                output.Write(6 + 16 * sizes.Length + (int)pixels.Length);
                encoded.WriteTo(pixels);
            }
            pixels.WriteTo(output.BaseStream);
        }
    }
}
