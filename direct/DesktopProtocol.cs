using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace LanDesktop.Direct
{
    internal enum InputKind : byte
    {
        Move = 1, ButtonDown, ButtonUp, Wheel, KeyDown, KeyUp, ReleaseAll, Viewport, RequestPerformance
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

    // Each bit identifies one approved desktop connection for its lifetime.
    // Only the Host UI has addresses. The wire carries four masks, never IPs.
    internal sealed class DesktopPresence
    {
        public readonly int Connected, Manual, Agents, Self;
        public int Active { get { return Manual | Agents; } }
        public readonly string[] Addresses;

        public DesktopPresence(int connected, int manual, int agents, int self, string[] addresses = null)
        {
            Connected = connected;
            Manual = manual;
            Agents = agents;
            Self = self;
            Addresses = addresses;
        }
    }

    internal sealed class GpuSample
    {
        public string Name;
        public int Percent = -1;
        public long DedicatedUsed = -1, DedicatedTotal = -1, SharedUsed = -1;
    }

    // One reply per poll. -1 denotes an unavailable counter, including rates
    // before the second observation. Capacities and rates are in bytes and B/s.
    internal sealed class PerformanceSample
    {
        public const int MaxGpus = 8;
        public GpuSample[] Gpus = new GpuSample[0];
        public int RequestId, CpuPercent = -1;
        public long TotalMemory = -1, AvailableMemory = -1, TotalDisk = -1, FreeDisk = -1;
        public long ReceiveBytesPerSecond = -1, SendBytesPerSecond = -1, UptimeSeconds = -1;
    }

    // Optional index into one standard JPEG. Only whole MCU rows in a single
    // 4:4:4 scan can be decoded independently into disjoint destination rows.
    internal sealed class JpegRestarts
    {
        public const int MaxBands = 8;
        public readonly int HeightOffset, HeaderBytes, Rows;
        public readonly int[] Ends;

        public JpegRestarts(int heightOffset, int headerBytes, int rows, int count)
        {
            HeightOffset = heightOffset;
            HeaderBytes = headerBytes;
            Rows = rows;
            Ends = new int[count];
        }
    }

    internal sealed class DesktopFrame
    {
        public readonly int Width, Height;
        public readonly byte[] Jpeg;
        public readonly JpegRestarts Restarts;

        public DesktopFrame(int width, int height, byte[] jpeg, JpegRestarts restarts = null)
        {
            Width = width;
            Height = height;
            Jpeg = jpeg;
            Restarts = restarts;
        }
    }

    // Immutable after capture. Movement reuses the same shape on both ends.
    internal sealed class PointerShape
    {
        public readonly int Width, Height, HotX, HotY;
        // Premultiplied BGRA. With zero alpha the RGB bytes are a Windows XOR mask.
        public readonly byte[] Pixels;

        public PointerShape(int width, int height, int hotX, int hotY, byte[] pixels)
        {
            Width = width;
            Height = height;
            HotX = hotX;
            HotY = hotY;
            Pixels = pixels;
        }
    }

    internal sealed class DesktopPointer
    {
        public readonly int X, Y, ScreenWidth, ScreenHeight;
        public readonly PointerShape Shape;

        public DesktopPointer(int x, int y, int screenWidth, int screenHeight, PointerShape shape)
        {
            X = x;
            Y = y;
            ScreenWidth = screenWidth;
            ScreenHeight = screenHeight;
            Shape = shape;
        }

        public bool Matches(DesktopPointer other)
        {
            return other != null && Shape == other.Shape && X == other.X && Y == other.Y &&
                ScreenWidth == other.ScreenWidth && ScreenHeight == other.ScreenHeight;
        }
    }

    internal static class DesktopProtocol
    {
        public const int Port = 45831;
        public const int MaxDimension = 8192;
        public const int MaxPixels = 16 * 1024 * 1024;
        public const int MaxFrameBytes = 8 * 1024 * 1024;
        public const int MaxPointerSize = 256;
        public const int MaxViewers = 4;
        public const byte EnableControlStatus = (byte)'V', ControlStatus = (byte)'R';
        public const byte EnablePointer = (byte)'C', PointerUpdate = (byte)'P';
        public const byte EnableFrameDelta = 0xA4, FrameDelta = 0xA5;
        public const byte EnablePresence = 0xA6, PresenceUpdate = 0xA7, AgentActivity = 0xA8, AgentInput = 0xA9;
        // ReconnectV1 viewers opt in once. Ordinary desktop packets also prove liveness.
        internal const byte EnableHeartbeat = 0xAA, Heartbeat = 0xAB;
        internal const int HeartbeatMs = 3000, HeartbeatTimeoutMs = 9000;
        internal const int ReconnectWindowMs = 120000;
        public const byte PerformanceUpdate = (byte)'M';
        public const byte EnableFileTransfer = (byte)'T';
        public const byte EnableTerminalShortcut = (byte)'U';
        public const byte OpenViewerTerminal = (byte)'O';
        public const byte StartAgentTerminal = (byte)'A', StopAgentTerminal = (byte)'Z', TerminalReady = (byte)'B';
        // Only a viewer opting in to a per-desktop terminal may receive TerminalEnded.
        public const byte StartSharedTerminal = 0xA1, TerminalEnded = 0xA2;
        public const byte StartClipboard = (byte)'J', StopClipboard = (byte)'K', ClipboardReady = (byte)'L';
        public const int TerminalKeyBytes = 32;

        internal static string ReadTerminalKey(Stream stream)
        {
            int length = ReadTag(stream);
            if (length == 0) return null;
            if (length != TerminalKeyBytes) throw new InvalidDataException("桌面授权响应无效。");
            byte[] key = ReadBytes(stream, length);
            try { return Convert.ToBase64String(key); }
            finally { Array.Clear(key, 0, key.Length); }
        }
        // Advertise the optional protocol in the authenticated certificate, leaving the
        // wire format untouched for older viewers. This reserved name is never resolved.
        private const string FileTransferName = "file-transfer-v1.landesktop.invalid";
        private const string ViewportCapability = "urn:landesktop:viewport:v1";
        // Framework's GetNameInfo returns only the first name of each kind. Keep
        // the original DNS and URI entries readable by earlier versions.
        private const string TerminalShortcutName = "terminal-shortcut-v1@landesktop.invalid";
        private const string AgentFilesName = "agent-files-v1@landesktop.invalid";
        // Noncritical, application-specific extension. Older viewers ignore it.
        // Its DER UTF8String is covered by the certificate-bound authentication.
        private const string SessionV2 = "1.3.6.1.4.1.32473.45831.2";
        private const string PointerV1 = "1.3.6.1.4.1.32473.45831.3";
        private const string FrameDeltaV1 = "1.3.6.1.4.1.32473.45831.9";
        private const string PerformanceV1 = "1.3.6.1.4.1.32473.45831.4";
        private const string ClipboardV1 = "1.3.6.1.4.1.32473.45831.5";
        private const string ControlStatusV1 = "1.3.6.1.4.1.32473.45831.6";
        private const string SharedInputV1 = "1.3.6.1.4.1.32473.45831.7";
        private const string SharedTerminalV1 = "1.3.6.1.4.1.32473.45831.8";
        private const string PresenceV1 = "1.3.6.1.4.1.32473.45831.10";
        private const string ReconnectV1 = "1.3.6.1.4.1.32473.45831.11";
        private const int PinDigits = 32;
        private const int SecretBytes = 8;
        private static readonly byte[] Hello = { (byte)'L', (byte)'D', (byte)'S', 1 };

        public static X509Certificate2 CreateCertificate()
        {
            return CreateCertificate(null);
        }

        internal static X509Certificate2 CreateCertificate(CngKey deviceKey, bool reconnect = true)
        {
            if (deviceKey != null && (deviceKey.IsEphemeral || deviceKey.IsMachineKey ||
                deviceKey.Algorithm != CngAlgorithm.Rsa || deviceKey.KeySize < 2048 ||
                deviceKey.ExportPolicy != CngExportPolicies.None))
                throw new InvalidOperationException("控制码设备密钥不符合安全要求，已停止本次共享。");
            using (RSA rsa = deviceKey == null ? new RSACng(2048) : new RSACng(deviceKey))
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
                request.CertificateExtensions.Add(new X509Extension(PointerV1, new byte[] { 5, 0 }, false)); // DER NULL
                request.CertificateExtensions.Add(new X509Extension(PerformanceV1, new byte[] { 5, 0 }, false));
                request.CertificateExtensions.Add(new X509Extension(FrameDeltaV1, new byte[] { 5, 0 }, false));
                request.CertificateExtensions.Add(new X509Extension(ClipboardV1, new byte[] { 5, 0 }, false));
                request.CertificateExtensions.Add(new X509Extension(ControlStatusV1, new byte[] { 5, 0 }, false));
                request.CertificateExtensions.Add(new X509Extension(SharedInputV1, new byte[] { 5, 0 }, false));
                request.CertificateExtensions.Add(new X509Extension(SharedTerminalV1, new byte[] { 5, 0 }, false));
                request.CertificateExtensions.Add(new X509Extension(PresenceV1, new byte[] { 5, 0 }, false));
                if (deviceKey != null && reconnect)
                    request.CertificateExtensions.Add(new X509Extension(ReconnectV1, new byte[] { 5, 0 }, false));
                byte[] name = Encoding.UTF8.GetBytes(Environment.MachineName);
                if (name.Length > 0 && name.Length < 128)
                {
                    var der = new byte[2 + name.Length];
                    der[0] = 12;
                    der[1] = (byte)name.Length;
                    name.CopyTo(der, 2);
                    request.CertificateExtensions.Add(new X509Extension(SessionV2, der, false));
                }
                DateTimeOffset now = DateTimeOffset.UtcNow;
                // Each share gets a fresh serial number. The persistent CNG key is
                // already named, so Schannel can use it directly without exporting it.
                if (deviceKey != null) return request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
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

        public static string SessionHost(X509Certificate certificate)
        {
            if (certificate == null) return null;
            using (var copy = new X509Certificate2(certificate))
            {
                var extension = copy.Extensions[SessionV2];
                if (extension == null) return null;
                byte[] der = extension.RawData;
                if (der.Length < 3 || der.Length > 129 || der[0] != 12 || der[1] != der.Length - 2)
                    throw new InvalidDataException("主机名格式无效。");
                string name = new UTF8Encoding(false, true).GetString(der, 2, der[1]);
                foreach (char c in name)
                    if (Char.IsControl(c) || Char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)
                        throw new InvalidDataException("主机名含有控制字符。");
                return name;
            }
        }

        public static bool SupportsPointer(X509Certificate certificate)
        {
            return HasCapability(certificate, PointerV1);
        }

        public static bool SupportsPerformance(X509Certificate certificate)
        {
            return HasCapability(certificate, PerformanceV1);
        }

        public static bool SupportsFrameDelta(X509Certificate certificate)
        {
            return HasCapability(certificate, FrameDeltaV1);
        }

        public static bool SupportsClipboard(X509Certificate certificate)
        {
            return HasCapability(certificate, ClipboardV1);
        }

        public static bool SupportsControlStatus(X509Certificate certificate)
        {
            return HasCapability(certificate, ControlStatusV1);
        }

        // No new packets. With this capability the existing status bit identifies
        // the highest-priority controller; the Host arbitrates all viewers' input.
        public static bool SupportsSharedInput(X509Certificate certificate)
        {
            return HasCapability(certificate, SharedInputV1);
        }

        public static bool SupportsSharedTerminal(X509Certificate certificate)
        {
            return HasCapability(certificate, SharedTerminalV1);
        }

        public static bool SupportsPresence(X509Certificate certificate)
        {
            return HasCapability(certificate, PresenceV1);
        }

        internal static bool SupportsReconnect(X509Certificate certificate)
        {
            return HasCapability(certificate, ReconnectV1) && certificate.GetKeyAlgorithm() == "1.2.840.113549.1.1.1";
        }

        // SHA-256 of the DER RSAPublicKey. Only use this device ID after
        // authenticating the TLS certificate with the control code.
        internal static string DeviceId(X509Certificate certificate)
        {
            if (!SupportsReconnect(certificate)) return null;
            using (SHA256 sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(certificate.GetPublicKey())).Replace("-", "");
        }

        // Discovery is scoped to one share. Its hint alone never authenticates a peer.
        internal static byte[] ReconnectHint(X509Certificate certificate)
        {
            if (!SupportsReconnect(certificate)) return null;
            using (SHA256 sha = SHA256.Create()) return sha.ComputeHash(certificate.GetRawCertData());
        }

        private static bool HasCapability(X509Certificate certificate, string oid)
        {
            if (certificate == null) return false;
            using (var copy = new X509Certificate2(certificate))
            {
                var extension = copy.Extensions[oid];
                if (extension == null) return false;
                byte[] der = extension.RawData;
                return der.Length == 2 && der[0] == 5 && der[1] == 0;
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

        // Sent only to viewers that explicitly opted in after authentication.
        public static void WriteControlStatus(Stream stream, bool canControl, int count)
        {
            if (count < 1 || count > MaxViewers) throw new InvalidDataException("桌面连接数无效。");
            byte[] status = { ControlStatus, canControl ? (byte)1 : (byte)0, (byte)count };
            stream.Write(status, 0, status.Length);
            stream.Flush();
        }

        public static void ReadControlStatus(Stream stream, out bool canControl, out int count)
        {
            int role = ReadTag(stream);
            count = ReadTag(stream);
            if (role > 1 || count < 1 || count > MaxViewers) throw new InvalidDataException("桌面控制状态无效。");
            canControl = role == 1;
        }

        private static void ValidatePresence(DesktopPresence state)
        {
            if (state.Connected <= 0 || state.Connected >= (1 << MaxViewers) ||
                (state.Active & ~state.Connected) != 0 ||
                state.Self <= 0 || (state.Self & (state.Self - 1)) != 0 || (state.Self & state.Connected) == 0)
                throw new InvalidDataException("桌面连接活动状态无效。");
        }

        public static void WritePresence(Stream stream, DesktopPresence state)
        {
            ValidatePresence(state);
            byte[] bytes = { PresenceUpdate, (byte)state.Connected, (byte)state.Manual, (byte)state.Agents, (byte)state.Self };
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
        }

        public static DesktopPresence ReadPresence(Stream stream)
        {
            byte[] bytes = ReadBytes(stream, 4);
            var state = new DesktopPresence(bytes[0], bytes[1], bytes[2], bytes[3]);
            ValidatePresence(state);
            return state;
        }

        private static byte[] ReadBytes(Stream stream, int count)
        {
            byte[] bytes = new byte[count];
            ReadExactly(stream, bytes, 0, count);
            return bytes;
        }

        private static void ReadExactly(Stream stream, byte[] bytes, int offset, int count)
        {
            while (count > 0)
            {
                int read = stream.Read(bytes, offset, count);
                if (read == 0) throw new EndOfStreamException();
                offset += read;
                count -= read;
            }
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
        private static bool MatchesJpeg(byte[] jpeg, int width, int height, int count,
            out JpegRestarts restarts, bool index = false)
        {
            restarts = null;
            if (jpeg[0] != 255 || jpeg[1] != 216) return false;
            int offset = 2, heightOffset = 0, interval = 0;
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
                    if (components == 3 && jpeg[offset + 9] == 0x11 && jpeg[offset + 12] == 0x11 &&
                        jpeg[offset + 15] == 0x11) heightOffset = offset + 3;
                }
                else if (marker == 0xdd) interval = length == 4 ? UInt16(jpeg, offset + 2) : 0;
                else if (marker == 0xda)
                {
                    if (!haveSize || length < 8) return false;
                    // Reuse the mandatory validation pass. Unsupported layouts
                    // and unusual restart sequences still use the full decoder.
                    int columns = (width + 7) / 8, band = 0;
                    if (index && heightOffset != 0 && interval > 0 && interval % columns == 0 &&
                        length == 12 && jpeg[offset + 2] == 3 && offset + length <= 1024)
                    {
                        int rows = interval / columns * 8;
                        int bands = (height + rows - 1) / rows;
                        if (bands >= 2 && bands <= JpegRestarts.MaxBands)
                            restarts = new JpegRestarts(heightOffset, offset + length, rows, bands);
                    }
                    offset += length;
                    while (offset + 1 < count)
                    {
                        if (jpeg[offset++] != 255) continue;
                        int next = jpeg[offset++];
                        if (next == 255) { offset--; continue; }
                        if (next == 0) continue;
                        if (next >= 0xd0 && next <= 0xd7)
                        {
                            if (restarts != null && band < restarts.Ends.Length - 1 && next == 0xd0 + band)
                                restarts.Ends[band++] = offset;
                            else restarts = null;
                            continue;
                        }
                        if (restarts != null && band == restarts.Ends.Length - 1) restarts.Ends[band] = offset;
                        else restarts = null;
                        return next == 0xd9 && offset == count;
                    }
                    return false;
                }
                else if (marker != 0xc4 && marker != 0xdb &&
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
            WriteFrame(stream, width, height, jpeg, length, null, 0);
        }

        [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int memcmp(ref byte left, ref byte right, UIntPtr length);

        // Compare large blocks first, then refine the boundary down to 64 bytes.
        // Changes near the start of an entropy scan often change its byte length,
        // so match the suffix from the ends of the two actual payloads.
        private static int MatchingBytes(byte[] a, int aLength, byte[] b, int bLength, int limit, bool suffix)
        {
            int same = 0;
            for (int size = 65536; size >= 64; size >>= 2)
            {
                while (limit - same >= size)
                {
                    int x = suffix ? aLength - same - size : same;
                    int y = suffix ? bLength - same - size : same;
                    if (memcmp(ref a[x], ref b[y], (UIntPtr)size) != 0) break;
                    same += size;
                }
            }
            return same;
        }

        private static void Put24(byte[] data, int offset, int value)
        {
            data[offset] = (byte)(value >> 16);
            Put16(data, offset + 1, value);
        }

        // The base is always the last image sent on this connection. Both
        // queues remain free to discard frames, even for different-speed peers.
        internal static int WriteFrame(Stream stream, int width, int height, byte[] jpeg, int length,
            byte[] previous, int previousLength)
        {
            CheckFrameSize(width, height, length);
            JpegRestarts unused;
            if (jpeg == null || length > jpeg.Length || !MatchesJpeg(jpeg, width, height, length, out unused))
                throw new InvalidDataException("桌面 JPEG 画面格式错误。");
            if (previous != null && previousLength <= previous.Length && Math.Min(length, previousLength) >= 4096)
            {
                int limit = Math.Min(length, previousLength);
                int prefix = MatchingBytes(jpeg, length, previous, previousLength, limit, false);
                int suffix = MatchingBytes(jpeg, length, previous, previousLength, limit - prefix, true);
                if (prefix + suffix >= Math.Max(2048, length / 16))
                {
                    byte[] delta = new byte[10];
                    delta[0] = FrameDelta;
                    Put24(delta, 1, length);
                    Put24(delta, 4, prefix);
                    Put24(delta, 7, suffix);
                    stream.Write(delta, 0, delta.Length);
                    int changed = length - prefix - suffix;
                    if (changed > 0) stream.Write(jpeg, prefix, changed);
                    stream.Flush();
                    return delta.Length + changed;
                }
            }
            byte[] header = new byte[9];
            header[0] = (byte)'F';
            Put16(header, 1, width);
            Put16(header, 3, height);
            Put16(header, 5, length >> 16);
            Put16(header, 7, length);
            stream.Write(header, 0, header.Length);
            stream.Write(jpeg, 0, length);
            stream.Flush();
            return header.Length + length;
        }

        public static DesktopFrame ReadFrame(Stream stream)
        {
            return ReadFrame(stream, ReadTag(stream));
        }

        public static DesktopFrame ReadFrame(Stream stream, int tag, DesktopFrame previous = null)
        {
            int width, height, length;
            byte[] jpeg;
            if (tag == FrameDelta && previous != null)
            {
                byte[] delta = ReadBytes(stream, 9);
                width = previous.Width;
                height = previous.Height;
                length = (delta[0] << 16) | UInt16(delta, 1);
                int prefix = (delta[3] << 16) | UInt16(delta, 4);
                int suffix = (delta[6] << 16) | UInt16(delta, 7);
                CheckFrameSize(width, height, length);
                if (prefix + suffix > Math.Min(previous.Jpeg.Length, length))
                    throw new InvalidDataException("桌面画面增量范围无效。");
                jpeg = new byte[length];
                Buffer.BlockCopy(previous.Jpeg, 0, jpeg, 0, prefix);
                ReadExactly(stream, jpeg, prefix, length - prefix - suffix);
                Buffer.BlockCopy(previous.Jpeg, previous.Jpeg.Length - suffix, jpeg, length - suffix, suffix);
            }
            else
            {
                byte[] header = ReadBytes(stream, 8);
                if (tag != 'F') throw new InvalidDataException("无法识别桌面画面。");
                width = UInt16(header, 0);
                height = UInt16(header, 2);
                length = (UInt16(header, 4) << 16) | UInt16(header, 6);
                CheckFrameSize(width, height, length);
                jpeg = ReadBytes(stream, length);
            }
            JpegRestarts restarts;
            if (!MatchesJpeg(jpeg, width, height, length, out restarts, true))
                throw new InvalidDataException("桌面 JPEG 画面格式错误。");
            return new DesktopFrame(width, height, jpeg, restarts);
        }

        private static void CheckPointer(int x, int y, int width, int height, int kind)
        {
            if (kind < 0 || kind > 2 || width < 1 || width > 65535 || height < 1 || height > 65535 ||
                x < 0 || x >= width || y < 0 || y >= height || (kind == 0 && (x != 0 || y != 0)))
                throw new InvalidDataException("远程指针位置无效。");
        }

        private static int PointerBytes(int width, int height, int hotX, int hotY)
        {
            if (width < 1 || width > MaxPointerSize || height < 1 || height > MaxPointerSize ||
                hotX < 0 || hotX >= width || hotY < 0 || hotY >= height)
                throw new InvalidDataException("远程指针图像无效。");
            return width * height * 4;
        }

        // The stream is ordered. Only the writer and reader use the previous shape.
        // UI updates can be dropped freely after a packet has been reconstructed.
        public static void WritePointer(Stream stream, DesktopPointer pointer, DesktopPointer previous)
        {
            PointerShape shape = pointer.Shape;
            byte kind = shape == null ? (byte)0 : previous != null && previous.Shape == shape ? (byte)1 : (byte)2;
            CheckPointer(pointer.X, pointer.Y, pointer.ScreenWidth, pointer.ScreenHeight, kind);
            byte[] header = new byte[kind == 2 ? 18 : 10];
            header[0] = PointerUpdate;
            header[1] = kind;
            Put16(header, 2, pointer.X);
            Put16(header, 4, pointer.Y);
            Put16(header, 6, pointer.ScreenWidth);
            Put16(header, 8, pointer.ScreenHeight);
            if (kind == 2)
            {
                int length = PointerBytes(shape.Width, shape.Height, shape.HotX, shape.HotY);
                if (shape.Pixels == null || shape.Pixels.Length != length)
                    throw new InvalidDataException("远程指针图像长度无效。");
                Put16(header, 10, shape.Width);
                Put16(header, 12, shape.Height);
                Put16(header, 14, shape.HotX);
                Put16(header, 16, shape.HotY);
            }
            stream.Write(header, 0, header.Length);
            if (kind == 2) stream.Write(shape.Pixels, 0, shape.Pixels.Length);
            stream.Flush();
        }

        public static DesktopPointer ReadPointer(Stream stream, DesktopPointer previous)
        {
            byte[] header = ReadBytes(stream, 9);
            int kind = header[0], x = UInt16(header, 1), y = UInt16(header, 3);
            int screenWidth = UInt16(header, 5), screenHeight = UInt16(header, 7);
            CheckPointer(x, y, screenWidth, screenHeight, kind);
            PointerShape shape = null;
            if (kind == 1)
            {
                if (previous == null || previous.Shape == null)
                    throw new InvalidDataException("尚未收到远程指针图像。");
                shape = previous.Shape;
            }
            else if (kind == 2)
            {
                byte[] info = ReadBytes(stream, 8);
                int width = UInt16(info, 0), height = UInt16(info, 2), hotX = UInt16(info, 4), hotY = UInt16(info, 6);
                int length = PointerBytes(width, height, hotX, hotY);
                shape = new PointerShape(width, height, hotX, hotY, ReadBytes(stream, length));
            }
            return new DesktopPointer(x, y, screenWidth, screenHeight, shape);
        }

        private static bool ValidCapacity(long total, long available)
        {
            return (total == -1 && available == -1) || (total > 0 && available >= 0 && available <= total);
        }

        private static void CheckPerformance(PerformanceSample sample)
        {
            if (sample.RequestId < 1 || sample.RequestId > 65535 || sample.CpuPercent < -1 || sample.CpuPercent > 100 ||
                !ValidCapacity(sample.TotalMemory, sample.AvailableMemory) || !ValidCapacity(sample.TotalDisk, sample.FreeDisk) ||
                sample.ReceiveBytesPerSecond < -1 || sample.SendBytesPerSecond < -1 || sample.UptimeSeconds < -1)
                throw new InvalidDataException("被控端性能数据无效。");
        }

        private const int MaxGpuNameBytes = 192, GpuHeaderBytes = 26;
        private static readonly UTF8Encoding GpuUtf8 = new UTF8Encoding(false, true);

        public static bool ValidGpuName(string name)
        {
            if (String.IsNullOrEmpty(name) || name.Length > MaxGpuNameBytes) return false;
            try { if (GpuUtf8.GetByteCount(name) > MaxGpuNameBytes) return false; }
            catch (EncoderFallbackException) { return false; }
            for (int i = 0; i < name.Length; i++)
            {
                if (Char.IsControl(name[i]) || Char.GetUnicodeCategory(name, i) == System.Globalization.UnicodeCategory.Format)
                    return false;
                if (Char.IsHighSurrogate(name[i])) i++;
            }
            return true;
        }

        private static void CheckGpu(GpuSample gpu)
        {
            // DXGI capacity and WDDM usage come from independent sources.
            if (gpu == null || !ValidGpuName(gpu.Name) || gpu.Percent < -1 || gpu.Percent > 100 ||
                gpu.DedicatedUsed < -1 || gpu.DedicatedTotal < -1 || gpu.SharedUsed < -1)
                throw new InvalidDataException("被控端 GPU 数据无效。");
        }

        private static void PutInt64(byte[] data, ref int offset, long value)
        {
            for (int shift = 56; shift >= 0; shift -= 8) data[offset++] = (byte)(value >> shift);
        }

        // Network byte order: tag, poll ID, CPU, seven Int64s, GPU count.
        // Each GPU has a name length, load, three Int64s and UTF-8 name. 255 means unknown load.
        public static void WritePerformance(Stream stream, PerformanceSample sample)
        {
            CheckPerformance(sample);
            if (sample.Gpus == null || sample.Gpus.Length > PerformanceSample.MaxGpus)
                throw new InvalidDataException("被控端 GPU 数量无效。");
            byte[] packet = new byte[61 + sample.Gpus.Length * (GpuHeaderBytes + MaxGpuNameBytes)];
            packet[0] = PerformanceUpdate;
            Put16(packet, 1, sample.RequestId);
            packet[3] = unchecked((byte)sample.CpuPercent);
            int offset = 4;
            foreach (long value in new[] { sample.TotalMemory, sample.AvailableMemory, sample.TotalDisk, sample.FreeDisk,
                sample.ReceiveBytesPerSecond, sample.SendBytesPerSecond, sample.UptimeSeconds })
                PutInt64(packet, ref offset, value);
            packet[offset++] = (byte)sample.Gpus.Length;
            foreach (GpuSample gpu in sample.Gpus)
            {
                CheckGpu(gpu);
                int lengthOffset = offset++;
                packet[offset++] = unchecked((byte)gpu.Percent);
                PutInt64(packet, ref offset, gpu.DedicatedUsed);
                PutInt64(packet, ref offset, gpu.DedicatedTotal);
                PutInt64(packet, ref offset, gpu.SharedUsed);
                int written = GpuUtf8.GetBytes(gpu.Name, 0, gpu.Name.Length, packet, offset);
                packet[lengthOffset] = (byte)written;
                offset += written;
            }
            stream.Write(packet, 0, offset);
            stream.Flush();
        }

        private static long ReadInt64(byte[] data, int offset)
        {
            long value = 0;
            for (int i = 0; i < 8; i++) value = (value << 8) | data[offset + i];
            return value;
        }

        public static PerformanceSample ReadPerformance(Stream stream)
        {
            byte[] data = ReadBytes(stream, 60);
            var sample = new PerformanceSample {
                RequestId = UInt16(data, 0), CpuPercent = data[2] == 255 ? -1 : data[2],
                TotalMemory = ReadInt64(data, 3), AvailableMemory = ReadInt64(data, 11),
                TotalDisk = ReadInt64(data, 19), FreeDisk = ReadInt64(data, 27),
                ReceiveBytesPerSecond = ReadInt64(data, 35), SendBytesPerSecond = ReadInt64(data, 43),
                UptimeSeconds = ReadInt64(data, 51)
            };
            CheckPerformance(sample);
            int count = data[59];
            if (count > PerformanceSample.MaxGpus) throw new InvalidDataException("被控端 GPU 数量无效。");
            sample.Gpus = new GpuSample[count];
            for (int i = 0; i < count; i++)
            {
                byte[] header = ReadBytes(stream, GpuHeaderBytes);
                int length = header[0];
                if (length < 1 || length > MaxGpuNameBytes) throw new InvalidDataException("GPU 名称长度无效。");
                var gpu = new GpuSample {
                    Percent = header[1] == 255 ? -1 : header[1],
                    DedicatedUsed = ReadInt64(header, 2), DedicatedTotal = ReadInt64(header, 10),
                    SharedUsed = ReadInt64(header, 18)
                };
                try { gpu.Name = GpuUtf8.GetString(ReadBytes(stream, length)); }
                catch (DecoderFallbackException ex) { throw new InvalidDataException("GPU 名称编码无效。", ex); }
                CheckGpu(gpu);
                sample.Gpus[i] = gpu;
            }
            return sample;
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
                case InputKind.RequestPerformance: return input.X > 0 && input.Y == 0 && input.Value == 0;
                default: return false;
            }
        }

        public static void WriteInput(Stream stream, DesktopInput input, bool agent = false)
        {
            if (!ValidInput(input) || (agent && input.Kind >= InputKind.ReleaseAll))
                throw new InvalidDataException("无法识别键鼠输入。");
            int offset = agent ? 1 : 0;
            byte[] bytes = new byte[7 + offset];
            if (agent) bytes[0] = AgentInput;
            bytes[offset] = (byte)input.Kind;
            Put16(bytes, offset + 1, input.X);
            Put16(bytes, offset + 3, input.Y);
            Put16(bytes, offset + 5, input.Value);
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
