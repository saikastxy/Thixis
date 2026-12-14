using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace LanDesktop.Direct
{
    internal enum InputKind : byte
    {
        Move = 1, ButtonDown, ButtonUp, Wheel, KeyDown, KeyUp, ReleaseAll, Viewport
    }

    internal sealed class DesktopInput
    {
        public readonly InputKind Kind;
        public readonly int X, Y, Value;

        public DesktopInput(InputKind kind, int x = 0, int y = 0, int value = 0)
        {
            Kind = kind;
            X = x;
            Y = y;
            Value = value;
        }
    }

    internal sealed class DesktopFrame
    {
        public readonly int Width, Height;
        public readonly byte[] Jpeg;

        public DesktopFrame(int width, int height, byte[] jpeg)
        {
            Width = width;
            Height = height;
            Jpeg = jpeg;
        }
    }

    internal static class DesktopProtocol
    {
        public const int Port = 45831;
        public const int MaxDimension = 8192;
        public const int MaxPixels = 16 * 1024 * 1024;
        public const int MaxFrameBytes = 8 * 1024 * 1024;
        public const byte EnableFileTransfer = (byte)'T';
        public const byte EnableTerminalShortcut = (byte)'U';
        public const byte OpenViewerTerminal = (byte)'O';
        // Advertise the optional protocol in the authenticated certificate, leaving the
        // wire format untouched for older viewers. This reserved name is never resolved.
        private const string FileTransferName = "file-transfer-v1.landesktop.invalid";
        private const string ViewportCapability = "urn:landesktop:viewport:v1";
        // Framework's GetNameInfo returns only the first name of each kind. Keep
        // the original DNS and URI entries readable by earlier versions.
        private const string TerminalShortcutName = "terminal-shortcut-v1@landesktop.invalid";
        private const string AgentFilesName = "agent-files-v1@landesktop.invalid";
        private const int PinDigits = 32;
        private const int SecretBytes = 8;
        private static readonly byte[] Hello = { (byte)'L', (byte)'D', (byte)'S', 1 };

        public static X509Certificate2 CreateCertificate()
        {
            using (RSA rsa = new RSACng(2048))
            {
                CertificateRequest request = new CertificateRequest("CN=LanDesktop",
                    rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                request.CertificateExtensions.Add(new X509KeyUsageExtension(
                    X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                    new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
                SubjectAlternativeNameBuilder capabilities = new SubjectAlternativeNameBuilder();
                capabilities.AddDnsName(FileTransferName);
                capabilities.AddUri(new Uri(ViewportCapability));
                capabilities.AddUserPrincipalName(TerminalShortcutName);
                capabilities.AddEmailAddress(AgentFilesName);
                request.CertificateExtensions.Add(capabilities.Build());
                DateTimeOffset now = DateTimeOffset.UtcNow;
                using (X509Certificate2 generated = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1)))
                {
                    // Desktop .NET Framework Schannel needs a named private key. The import
                    // creates a temporary user key, owned by the returned certificate, outside any store.
                    string password = Guid.NewGuid().ToString("N");
                    byte[] pfx = generated.Export(X509ContentType.Pfx, password);
                    try { return new X509Certificate2(pfx, password, X509KeyStorageFlags.UserKeySet); }
                    finally { Array.Clear(pfx, 0, pfx.Length); }
                }
            }
        }

        public static bool SupportsFileTransfer(X509Certificate certificate)
        {
            if (certificate == null) return false;
            using (X509Certificate2 copy = new X509Certificate2(certificate))
            {
                return String.Equals(copy.GetNameInfo(X509NameType.DnsFromAlternativeName, false),
                    FileTransferName, StringComparison.OrdinalIgnoreCase);
            }
        }

        public static bool SupportsViewport(X509Certificate certificate)
        {
            if (certificate == null) return false;
            using (X509Certificate2 copy = new X509Certificate2(certificate))
                return String.Equals(copy.GetNameInfo(X509NameType.UrlName, false),
                    ViewportCapability, StringComparison.OrdinalIgnoreCase);
        }

        public static bool SupportsTerminalShortcut(X509Certificate certificate)
        {
            if (certificate == null) return false;
            using (X509Certificate2 copy = new X509Certificate2(certificate))
                return String.Equals(copy.GetNameInfo(X509NameType.UpnName, false),
                    TerminalShortcutName, StringComparison.OrdinalIgnoreCase);
        }

        public static bool SupportsAgentFiles(X509Certificate certificate)
        {
            if (certificate == null) return false;
            using (X509Certificate2 copy = new X509Certificate2(certificate))
                return String.Equals(copy.GetNameInfo(X509NameType.EmailName, false),
                    AgentFilesName, StringComparison.OrdinalIgnoreCase);
        }

        public static void WriteTag(Stream stream, byte tag)
        {
            stream.WriteByte(tag);
            stream.Flush();
        }

        public static void WriteFileTransferHello(Stream stream)
        {
            WriteTag(stream, EnableFileTransfer);
        }

        public static byte ReadTag(Stream stream)
        {
            int tag = stream.ReadByte();
            if (tag < 0) throw new EndOfStreamException();
            return (byte)tag;
        }

        private static string Pin(X509Certificate certificate)
        {
            using (SHA256 sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(certificate.GetRawCertData()), 0, PinDigits / 2).Replace("-", "");
        }

        public static string PairingCode(X509Certificate certificate)
        {
            byte[] secret = new byte[SecretBytes];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(secret);
            string full = Pin(certificate) + BitConverter.ToString(secret).Replace("-", "");
            List<string> groups = new List<string>();
            for (int offset = 0; offset < full.Length; offset += 4) groups.Add(full.Substring(offset, 4));
            return String.Join("-", groups);
        }

        public static string NormalizeCode(string code)
        {
            StringBuilder digits = new StringBuilder(PinDigits + 2 * SecretBytes);
            foreach (char c in code ?? "")
            {
                if (c == '-' || c == ' ') continue;
                if (digits.Length == PinDigits + 2 * SecretBytes ||
                    !((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                    throw new ArgumentException("请输入被控端显示的完整配对码。");
                digits.Append(Char.ToUpperInvariant(c));
            }
            if (digits.Length != PinDigits + 2 * SecretBytes)
                throw new ArgumentException("请输入被控端显示的完整配对码。");
            return digits.ToString();
        }

        private static byte[] ClientHello(string code)
        {
            byte[] message = new byte[Hello.Length + SecretBytes];
            Array.Copy(Hello, message, Hello.Length);
            for (int i = 0; i < SecretBytes; i++)
                message[Hello.Length + i] = Convert.ToByte(code.Substring(PinDigits + 2 * i, 2), 16);
            return message;
        }

        public static SslStream OpenHost(Stream stream, X509Certificate2 certificate, string code)
        {
            byte[] expected = ClientHello(NormalizeCode(code));
            SslStream tls = new SslStream(stream, false);
            try
            {
                tls.AuthenticateAsServer(certificate, false, SslProtocols.Tls12, false);
                byte[] incoming = ReadBytes(tls, expected.Length);
                int mismatch = 0;
                for (int i = 0; i < expected.Length; i++) mismatch |= incoming[i] ^ expected[i];
                if (mismatch != 0) throw new AuthenticationException("连接版本或配对码不匹配。");
                return tls;
            }
            catch { tls.Dispose(); throw; }
        }

        public static SslStream OpenViewer(Stream stream, string code)
        {
            string normalized = NormalizeCode(code);
            string expectedPin = normalized.Substring(0, PinDigits);
            SslStream tls = new SslStream(stream, false, delegate(object sender, X509Certificate certificate,
                X509Chain chain, SslPolicyErrors errors) {
                    return certificate != null && String.Equals(expectedPin, Pin(certificate), StringComparison.Ordinal);
                });
            try
            {
                // A fresh validation context per invitation keeps Schannel's TLS session cache
                // scoped to the pinned identity, even on two hosts sharing the same display name.
                tls.AuthenticateAsClient(expectedPin + ".landesktop.invalid", null, SslProtocols.Tls12, false);
                byte[] hello = ClientHello(normalized);
                tls.Write(hello, 0, hello.Length);
                tls.Flush();
                return tls;
            }
            catch { tls.Dispose(); throw; }
        }

        public static void WriteDecision(Stream stream, bool allowed)
        {
            stream.WriteByte(allowed ? (byte)'A' : (byte)'D');
            stream.Flush();
        }

        public static bool ReadDecision(Stream stream)
        {
            int decision = stream.ReadByte();
            if (decision == -1) throw new EndOfStreamException();
            if (decision == 'D') return false;
            if (decision == 'A') return true;
            throw new InvalidDataException("无法识别被控端的连接答复。");
        }

        private static byte[] ReadBytes(Stream stream, int count)
        {
            byte[] bytes = new byte[count];
            int offset = 0;
            while (offset < count)
            {
                int read = stream.Read(bytes, offset, count - offset);
                if (read == 0) throw new EndOfStreamException();
                offset += read;
            }
            return bytes;
        }

        private static int UInt16(byte[] data, int offset)
        {
            return (data[offset] << 8) | data[offset + 1];
        }

        private static void Put16(byte[] data, int offset, int value)
        {
            data[offset] = (byte)(value >> 8);
            data[offset + 1] = (byte)value;
        }

        private static void CheckFrameSize(int width, int height, int length)
        {
            if (width < 1 || height < 1 || width > MaxDimension || height > MaxDimension ||
                (long)width * height > MaxPixels || length < 4 || length > MaxFrameBytes)
                throw new InvalidDataException("桌面画面大小超出限制。");
        }

        // Both encoders produce one baseline JPEG scan. Validate the SOF
        // dimensions before giving the image to a decoder that may allocate a full bitmap.
        private static bool MatchesJpeg(byte[] jpeg, int width, int height, int count)
        {
            if (jpeg[0] != 255 || jpeg[1] != 216) return false;
            int offset = 2;
            bool haveSize = false;
            while (offset + 4 <= count)
            {
                if (jpeg[offset++] != 255) return false;
                int marker = jpeg[offset++];
                if (marker == 255) { offset--; continue; }
                int length = UInt16(jpeg, offset);
                if (length < 2 || length > count - offset) return false;
                if (marker == 0xc0)
                {
                    if (haveSize || length < 11 || jpeg[offset + 2] != 8 ||
                        UInt16(jpeg, offset + 3) != height || UInt16(jpeg, offset + 5) != width) return false;
                    int components = jpeg[offset + 7];
                    if ((components != 1 && components != 3) || length != 8 + components * 3) return false;
                    haveSize = true;
                }
                else if (marker == 0xda)
                {
                    if (!haveSize || length < 8) return false;
                    offset += length;
                    while (offset + 1 < count)
                    {
                        if (jpeg[offset++] != 255) continue;
                        int next = jpeg[offset++];
                        if (next == 255) { offset--; continue; }
                        if (next == 0 || (next >= 0xd0 && next <= 0xd7)) continue;
                        return next == 0xd9 && offset == count;
                    }
                    return false;
                }
                else if (marker != 0xc4 && marker != 0xdb && marker != 0xdd &&
                    !(marker >= 0xe0 && marker <= 0xef) && marker != 0xfe) return false;
                offset += length;
            }
            return false;
        }

        public static void WriteFrame(Stream stream, int width, int height, byte[] jpeg)
        {
            WriteFrame(stream, width, height, jpeg, jpeg == null ? 0 : jpeg.Length);
        }

        public static void WriteFrame(Stream stream, int width, int height, byte[] jpeg, int length)
        {
            CheckFrameSize(width, height, length);
            if (jpeg == null || length > jpeg.Length || !MatchesJpeg(jpeg, width, height, length))
                throw new InvalidDataException("桌面 JPEG 画面格式错误。");
            byte[] header = new byte[9];
            header[0] = (byte)'F';
            Put16(header, 1, width);
            Put16(header, 3, height);
            Put16(header, 5, length >> 16);
            Put16(header, 7, length);
            stream.Write(header, 0, header.Length);
            stream.Write(jpeg, 0, length);
            stream.Flush();
        }

        public static DesktopFrame ReadFrame(Stream stream)
        {
            return ReadFrame(stream, ReadTag(stream));
        }

        public static DesktopFrame ReadFrame(Stream stream, int tag)
        {
            byte[] header = ReadBytes(stream, 8);
            if (tag != 'F') throw new InvalidDataException("无法识别桌面画面。");
            int width = UInt16(header, 0), height = UInt16(header, 2);
            int length = (UInt16(header, 4) << 16) | UInt16(header, 6);
            CheckFrameSize(width, height, length);
            byte[] jpeg = ReadBytes(stream, length);
            if (!MatchesJpeg(jpeg, width, height, length)) throw new InvalidDataException("桌面 JPEG 画面格式错误。");
            return new DesktopFrame(width, height, jpeg);
        }

        private static bool ValidInput(DesktopInput input)
        {
            if (input.X < 0 || input.X > 65535 || input.Y < 0 || input.Y > 65535) return false;
            switch (input.Kind)
            {
                case InputKind.Move: return input.Value == 0;
                case InputKind.ButtonDown:
                case InputKind.ButtonUp: return input.Value >= 1 && input.Value <= 3;
                case InputKind.Wheel: return input.Value != 0 && input.Value >= Int16.MinValue && input.Value <= Int16.MaxValue;
                case InputKind.KeyDown:
                case InputKind.KeyUp: return input.X == 0 && input.Y == 0 && input.Value >= 1 && input.Value <= 254;
                case InputKind.ReleaseAll: return input.X == 0 && input.Y == 0 && input.Value == 0;
                case InputKind.Viewport: return input.X >= 1 && input.X <= MaxDimension &&
                    input.Y >= 1 && input.Y <= MaxDimension && input.Value == 0;
                default: return false;
            }
        }

        public static void WriteInput(Stream stream, DesktopInput input)
        {
            if (!ValidInput(input)) throw new InvalidDataException("无法识别键鼠输入。");
            byte[] bytes = new byte[7];
            bytes[0] = (byte)input.Kind;
            Put16(bytes, 1, input.X);
            Put16(bytes, 3, input.Y);
            Put16(bytes, 5, input.Value);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
        }

        public static DesktopInput ReadInput(Stream stream)
        {
            return ReadInput(stream, ReadTag(stream));
        }

        public static DesktopInput ReadInput(Stream stream, int tag)
        {
            byte[] bytes = ReadBytes(stream, 6);
            DesktopInput input = new DesktopInput((InputKind)tag, UInt16(bytes, 0),
                UInt16(bytes, 2), unchecked((short)UInt16(bytes, 4)));
            if (!ValidInput(input)) throw new InvalidDataException("无法识别键鼠输入。");
            return input;
        }
    }
}
