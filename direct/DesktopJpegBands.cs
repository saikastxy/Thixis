using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace LanDesktop.Direct
{
    // In 4:4:4 JPEG each MCU covers 8x8 pixels. Every restart resets the DC
    // predictors and aligns to a byte boundary, exactly like a fresh scan.
    // Join parallel baseline scans into one standard, independently decodable JPEG.
    internal sealed class DesktopJpegBands : IDisposable
    {
        private const int Bgr = 1, FullChroma = 0;
        private const DllImportSearchPath CodecPath = DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32;
        [DllImport("turbojpeg.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(CodecPath)]
        private static extern IntPtr tjInitCompress();
        [DllImport("turbojpeg.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(CodecPath)]
        private static extern int tjCompress2(IntPtr handle, IntPtr source, int width, int pitch, int height,
            int pixelFormat, ref IntPtr destination, ref uint size, int sampling, int quality, int flags);
        [DllImport("turbojpeg.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(CodecPath)]
        private static extern void tjFree(IntPtr buffer);
        [DllImport("turbojpeg.dll", CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(CodecPath)]
        private static extern int tjDestroy(IntPtr handle);
        [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int memcmp(IntPtr a, IntPtr b, UIntPtr length);

        private sealed class Band
        {
            public IntPtr Compressor = tjInitCompress(), Output;
            public int Size;
            private uint capacity;

            public void Encode(IntPtr source, int width, int stride, int height, int quality)
            {
                uint length = capacity;
                if (Compressor == IntPtr.Zero || tjCompress2(Compressor, source, width, stride, height,
                    Bgr, ref Output, ref length, FullChroma, quality, 0) != 0)
                    throw new IOException("无法编码桌面 JPEG 画面。");
                capacity = Math.Max(capacity, length);
                Size = checked((int)length);
            }
        }

        private readonly Band[] bands = new Band[JpegRestarts.MaxBands];
        public DesktopJpegBands() { bands[0] = new Band(); }
        public bool Available { get { return bands[0].Compressor != IntPtr.Zero; } }

        private static int RowsPerBand(int width, int height)
        {
            // Avoid scheduling work for thumbnails. DRI is a 16-bit MCU count,
            // so a very wide or tall desktop may require extra bands.
            int count = Math.Min(JpegRestarts.MaxBands, Math.Min(Environment.ProcessorCount, width * height / 400000));
            if (count < 2) return height;
            int maxRows = 8 * (65535 / ((width + 7) / 8));
            return Math.Min(maxRows, 8 * ((height + 8 * count - 1) / (8 * count)));
        }

        public int Encode(MemoryStream jpeg, IntPtr source, int width, int stride, int height, int quality)
        {
            int rows = RowsPerBand(width, height);
            if (rows >= height) return EncodeSingle(jpeg, source, width, stride, height, quality);
            int count = (height + rows - 1) / rows;
            if (count > bands.Length) return EncodeSingle(jpeg, source, width, stride, height, quality);
            Parallel.For(0, count, i => {
                if (bands[i] == null) bands[i] = new Band();
                int y = i * rows;
                bands[i].Encode(IntPtr.Add(source, y * stride), width, stride, Math.Min(rows, height - y), quality);
            });

            // With fixed Huffman tables, all bands have identical headers apart
            // from the height. Keep the first, insert DRI before SOS, replace
            // each intermediate EOI with RSTn and retain the final EOI.
            int heightField, sos, header;
            if (!ReadHeader(bands[0], out heightField, out sos, out header))
                return EncodeSingle(jpeg, source, width, stride, height, quality);
            int size = header + 6;
            IntPtr first = bands[0].Output;
            int afterHeight = heightField + 2;
            for (int i = 0; i < count; i++)
            {
                // Do not splice scans if an alternative codec build uses
                // image-specific tables or emits a different header layout.
                IntPtr part = bands[i].Output;
                if (bands[i].Size <= header + 2 ||
                    memcmp(first, part, (UIntPtr)heightField) != 0 ||
                    memcmp(IntPtr.Add(first, afterHeight), IntPtr.Add(part, afterHeight),
                        (UIntPtr)(header - afterHeight)) != 0)
                    return EncodeSingle(jpeg, source, width, stride, height, quality);
                size += bands[i].Size - header;
            }
            if (size > DesktopProtocol.MaxFrameBytes) return size;
            jpeg.SetLength(size);
            byte[] data = jpeg.GetBuffer();
            Marshal.Copy(first, data, 0, sos);
            Put16(data, heightField, height);
            Put16(data, sos, 0xffdd);
            Put16(data, sos + 2, 4);
            Put16(data, sos + 4, ((width + 7) / 8) * (rows / 8));
            Marshal.Copy(IntPtr.Add(first, sos), data, sos + 6, header - sos);
            int offset = header + 6;
            for (int i = 0; i < count; i++)
            {
                int length = bands[i].Size - header;
                Marshal.Copy(IntPtr.Add(bands[i].Output, header), data, offset, length);
                offset += length;
                if (i + 1 < count) data[offset - 1] = (byte)(0xd0 + i);
            }
            jpeg.Position = size;
            return size;
        }

        private int EncodeSingle(MemoryStream jpeg, IntPtr source, int width, int stride, int height, int quality)
        {
            Band first = bands[0];
            first.Encode(source, width, stride, height, quality);
            if (first.Size <= DesktopProtocol.MaxFrameBytes)
            {
                jpeg.SetLength(first.Size);
                Marshal.Copy(first.Output, jpeg.GetBuffer(), 0, first.Size);
                jpeg.Position = first.Size;
            }
            return first.Size;
        }

        private static void Put16(byte[] data, int offset, int value)
        {
            data[offset] = (byte)(value >> 8);
            data[offset + 1] = (byte)value;
        }

        private static bool ReadHeader(Band first, out int heightField, out int sos, out int header)
        {
            heightField = sos = header = 0;
            IntPtr data = first.Output;
            for (int p = 2; p + 4 <= first.Size; )
            {
                int marker = Marshal.ReadByte(data, p + 1);
                int length = Marshal.ReadByte(data, p + 2) * 256 + Marshal.ReadByte(data, p + 3);
                if (length < 2 || length > first.Size - p - 2) return false;
                if (marker == 0xc0 && length == 17) heightField = p + 5;
                if (marker == 0xda)
                {
                    sos = p;
                    header = p + 2 + length;
                    return heightField > 0;
                }
                p += 2 + length;
            }
            return false;
        }

        public void Dispose()
        {
            foreach (Band band in bands)
            {
                if (band == null) continue;
                if (band.Output != IntPtr.Zero) { tjFree(band.Output); band.Output = IntPtr.Zero; }
                if (band.Compressor != IntPtr.Zero) { tjDestroy(band.Compressor); band.Compressor = IntPtr.Zero; }
            }
        }
    }
}
