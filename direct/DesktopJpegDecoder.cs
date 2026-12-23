using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using LanDesktop.Direct;

namespace LanDesktop.Controller
{
    internal sealed class DesktopJpegDecoder : IDisposable
    {
        private const DllImportSearchPath CodecPath = DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32;
        // Match the Windows display DC. StretchDIBits can enlarge a motion
        // preview directly without converting every 24-bit source pixel first.
        private const int Bgrx = 3, StopOnWarning = 8192;
        private readonly IntPtr[] decoders = new IntPtr[JpegRestarts.MaxBands];
        private byte[] scratch;

        [DllImport("turbojpeg.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(CodecPath)]
        private static extern IntPtr tjInitDecompress();
        [DllImport("turbojpeg.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(CodecPath)]
        private static extern int tjDecompressHeader3(IntPtr handle, ref byte jpeg, uint length,
            out int width, out int height, out int sampling, out int colorSpace);
        [DllImport("turbojpeg.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(CodecPath)]
        private static extern int tjDecompress2(IntPtr handle, ref byte jpeg, uint length, IntPtr pixels,
            int width, int stride, int height, int pixelFormat, int flags);
        [DllImport("turbojpeg.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(CodecPath)]
        private static extern int tjDestroy(IntPtr handle);

        public DesktopJpegDecoder()
        {
            try { decoders[0] = tjInitDecompress(); }
            catch (DllNotFoundException) { }
            catch (BadImageFormatException) { }
            catch (EntryPointNotFoundException) { }
        }

        // Takes ownership of the optional retired image, including on errors.
        // The caller owns the result; never reuse an image still being painted.
        public Bitmap Decode(DesktopFrame frame, Bitmap reusable = null)
        {
            Bitmap image = reusable;
            try
            {
                IntPtr decoder = decoders[0];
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
                if (length == 0 || tjDecompressHeader3(decoder, ref frame.Jpeg[0], length,
                    out width, out height, out sampling, out space) != 0)
                    throw new InvalidDataException("无法读取桌面 JPEG 画面。");
                CheckDimensions(frame, width, height);
                if (image != null && (image.Width != width || image.Height != height ||
                    image.PixelFormat != PixelFormat.Format32bppRgb))
                {
                    image.Dispose();
                    image = null;
                }
                if (image == null) image = new Bitmap(width, height, PixelFormat.Format32bppRgb);
                BitmapData data = image.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, image.PixelFormat);
                try
                {
                    if (data.Stride <= 0 || !DecodePixels(frame, data))
                        throw new InvalidDataException("无法解码桌面 JPEG 画面。");
                }
                finally { image.UnlockBits(data); }
                Bitmap ready = image;
                image = null;
                return ready;
            }
            finally { if (image != null) image.Dispose(); }
        }

        private bool DecodePixels(DesktopFrame frame, BitmapData data)
        {
            JpegRestarts scan = frame.Restarts;
            if (scan == null || Environment.ProcessorCount < 2)
                return tjDecompress2(decoders[0], ref frame.Jpeg[0], (uint)frame.Jpeg.Length, data.Scan0,
                    frame.Width, data.Stride, frame.Height, Bgrx, StopOnWarning) == 0;

            int count = scan.Ends.Length, header = scan.HeaderBytes;
            for (int i = 1; i < count; i++)
                if (decoders[i] == IntPtr.Zero && (decoders[i] = tjInitDecompress()) == IntPtr.Zero) return false;

            // Give each worker a complete JPEG in a disjoint slice. Reuse one
            // bounded buffer and leave the original frame intact for screenshots.
            int bytes = frame.Jpeg.Length + (count - 1) * header;
            if (scratch == null || scratch.Length < bytes)
                scratch = new byte[Math.Min(DesktopProtocol.MaxFrameBytes + (count - 1) * header, bytes + bytes / 4)];
            return Parallel.For(0, count, (i, state) => {
                int start = i == 0 ? header : scan.Ends[i - 1];
                int offset = start - header + i * header;
                int length = header + scan.Ends[i] - start;
                int y = i * scan.Rows, rows = Math.Min(scan.Rows, frame.Height - y);
                Buffer.BlockCopy(frame.Jpeg, 0, scratch, offset, header);
                Buffer.BlockCopy(frame.Jpeg, start, scratch, offset + header, length - header);
                scratch[offset + scan.HeightOffset] = (byte)(rows >> 8);
                scratch[offset + scan.HeightOffset + 1] = (byte)rows;
                scratch[offset + length - 1] = 0xd9;

                // Verify the exact output bounds before decoding into the shared bitmap.
                int width, height, sampling, space;
                if (tjDecompressHeader3(decoders[i], ref scratch[offset], (uint)length,
                    out width, out height, out sampling, out space) != 0 || width != frame.Width || height != rows ||
                    tjDecompress2(decoders[i], ref scratch[offset], (uint)length, IntPtr.Add(data.Scan0, y * data.Stride),
                        width, data.Stride, height, Bgrx, StopOnWarning) != 0)
                    state.Stop();
            }).IsCompleted;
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
            for (int i = 0; i < decoders.Length; i++)
                if (decoders[i] != IntPtr.Zero) { tjDestroy(decoders[i]); decoders[i] = IntPtr.Zero; }
            scratch = null;
        }
    }
}
