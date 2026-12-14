using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using LanDesktop.Direct;

namespace LanDesktop.Controller
{
    internal sealed class DesktopJpegDecoder : IDisposable
    {
        private const DllImportSearchPath CodecPath = DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32;
        private const int Bgr = 1, StopOnWarning = 8192;
        private IntPtr decoder;

        [DllImport("turbojpeg.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(CodecPath)]
        private static extern IntPtr tjInitDecompress();
        [DllImport("turbojpeg.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(CodecPath)]
        private static extern int tjDecompressHeader3(IntPtr handle, byte[] jpeg, uint length,
            out int width, out int height, out int sampling, out int colorSpace);
        [DllImport("turbojpeg.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(CodecPath)]
        private static extern int tjDecompress2(IntPtr handle, byte[] jpeg, uint length, IntPtr pixels,
            int width, int stride, int height, int pixelFormat, int flags);
        [DllImport("turbojpeg.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(CodecPath)]
        private static extern int tjDestroy(IntPtr handle);

        public DesktopJpegDecoder()
        {
            try { decoder = tjInitDecompress(); }
            catch (DllNotFoundException) { }
            catch (BadImageFormatException) { }
            catch (EntryPointNotFoundException) { }
        }

        public Bitmap Decode(DesktopFrame frame)
        {
            if (decoder == IntPtr.Zero)
            {
                using (MemoryStream bytes = new MemoryStream(frame.Jpeg, false))
                using (Bitmap source = (Bitmap)Image.FromStream(bytes, false, true))
                {
                    CheckDimensions(frame, source.Width, source.Height);
                    return source.Clone(new Rectangle(Point.Empty, source.Size), source.PixelFormat);
                }
            }
            int width, height, sampling, space;
            uint length = (uint)frame.Jpeg.Length;
            if (tjDecompressHeader3(decoder, frame.Jpeg, length, out width, out height, out sampling, out space) != 0)
                throw new InvalidDataException("无法读取桌面 JPEG 画面。");
            CheckDimensions(frame, width, height);
            Bitmap image = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            try
            {
                BitmapData data = image.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, image.PixelFormat);
                try
                {
                    if (data.Stride <= 0 || tjDecompress2(decoder, frame.Jpeg, length, data.Scan0, width,
                        data.Stride, height, Bgr, StopOnWarning) != 0)
                        throw new InvalidDataException("无法解码桌面 JPEG 画面。");
                }
                finally { image.UnlockBits(data); }
                return image;
            }
            catch { image.Dispose(); throw; }
        }

        private static void CheckDimensions(DesktopFrame frame, int width, int height)
        {
            if (width != frame.Width || height != frame.Height || width < 1 || height < 1 ||
                width > DesktopProtocol.MaxDimension || height > DesktopProtocol.MaxDimension ||
                (long)width * height > DesktopProtocol.MaxPixels)
                throw new InvalidDataException("桌面画面的尺寸与帧头不一致。");
        }

        public void Dispose()
        {
            if (decoder != IntPtr.Zero) { tjDestroy(decoder); decoder = IntPtr.Zero; }
        }
    }
}
