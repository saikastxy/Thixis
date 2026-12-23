using System;
using System.Globalization;
using System.IO;
using System.Net.Security;
using System.Numerics;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace LanDesktop.Direct
{
    internal static class ControlCode
    {
        // SRP-6a, RFC 5054 Appendix A 2048-bit group, with SHA-256.
        // All group elements on the wire and in hashes are unsigned, big-endian, PAD(N) wide.
        private const int Width = 256;
        private const int SaltSize = 16;
        private const int HashSize = 32;
        private static readonly BigInteger N = BigInteger.Parse(
            "0AC6BDB41324A9A9BF166DE5E1389582FAF72B6651987EE07FC3192943DB56050" +
            "A37329CBB4A099ED8193E0757767A13DD52312AB4B03310DCD7F48A9DA04FD50" +
            "E8083969EDB767B0CF6095179A163AB3661A05FBD5FAAAE82918A9962F0B93B" +
            "855F97993EC975EEAA80D740ADBF4FF747359D041D5C33EA71D281E446B14773" +
            "BCA97B43A23FB801676BD207A436C6481F1D2B9078717461A5B9D32E688F8774" +
            "8544523B524B0D57D5EA77A2775D2ECFA032CFBDBF52FB3786160279004E57A" +
            "E6AF874E7303CE53299CCC041C7BC308D82A5698F3A8D0C38271AE35F8E9DBF" +
            "BB694B5C803D89F7AE435DE236D525F54759B65E372FCD68EF20FA7111F9E4AFF73",
            NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        private static readonly BigInteger G = 2;
        private static readonly BigInteger Multiplier = Number(Hash(Pad(N), Pad(G)));
        private static readonly byte[] Version = Encoding.ASCII.GetBytes("LDC2");
        private static readonly byte[] Identity = Encoding.ASCII.GetBytes("LanDesktop:");
        private static readonly byte[] ViewerRole = Encoding.ASCII.GetBytes("LanDesktop viewer proof");
        private static readonly byte[] HostRole = Encoding.ASCII.GetBytes("LanDesktop host proof");
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        public static string Validate(string code)
        {
            if (String.IsNullOrWhiteSpace(code) || code.Length < 8 || code.Length > 64 ||
                Array.Exists(code.ToCharArray(), Char.IsControl))
                throw new ArgumentException("控制码须为 8 至 64 个可输入字符，且不能全为空格。");
            try { Utf8.GetByteCount(code); }
            catch (EncoderFallbackException) { throw new ArgumentException("控制码包含无效字符。"); }
            return code;
        }

        public static SslStream OpenHost(Stream stream, X509Certificate2 certificate, string code)
        {
            Validate(code);
            SslStream tls = new SslStream(stream, false);
            try
            {
                tls.AuthenticateAsServer(certificate, false, SslProtocols.Tls12, false);
                AuthenticateHost(tls, Hash(certificate.RawData), code);
                return tls;
            }
            catch { tls.Dispose(); throw; }
        }

        public static SslStream OpenViewer(Stream stream, string code, Predicate<X509Certificate> expected = null)
        {
            Validate(code);
            // The self-signed TLS endpoint is provisional until its certificate is authenticated
            // by the SRP proof. No application data, password or reusable verifier is sent here.
            // When reconnecting, reject an unrelated endpoint before attempting
            // control-code authentication. Even a matching pin still requires SRP.
            SslStream tls = new SslStream(stream, false, (sender, cert, chain, errors) =>
                cert != null && (expected == null || expected(cert)));
            try
            {
                tls.AuthenticateAsClient(Guid.NewGuid().ToString("N") + ".landesktop.invalid",
                    null, SslProtocols.Tls12, false);
                AuthenticateViewer(tls, Hash(tls.RemoteCertificate.GetRawCertData()), code);
                return tls;
            }
            catch { tls.Dispose(); throw; }
        }

        internal static void AuthenticateHost(Stream wire, byte[] certificateHash, string code)
        {
            if (!Equal(Read(wire, Version.Length), Version)) throw Failure();
            byte[] publicA = Read(wire, Width);
            BigInteger a = PublicValue(publicA);
            byte[] salt = RandomBytes(SaltSize);
            BigInteger verifier = BigInteger.ModPow(G, PasswordExponent(salt, code), N);
            BigInteger secretB = Exponent();
            BigInteger b = (Multiplier * verifier + BigInteger.ModPow(G, secretB, N)) % N;
            byte[] publicB = Pad(b);
            Write(wire, salt, publicB);

            BigInteger u = Scrambler(publicA, publicB);
            BigInteger shared = BigInteger.ModPow(a * BigInteger.ModPow(verifier, u, N) % N, secretB, N);
            Confirm(wire, certificateHash, salt, publicA, publicB, shared, true);
        }

        internal static void AuthenticateViewer(Stream wire, byte[] certificateHash, string code)
        {
            BigInteger secretA = Exponent();
            byte[] publicA = Pad(BigInteger.ModPow(G, secretA, N));
            Write(wire, Version, publicA);
            byte[] salt = Read(wire, SaltSize);
            byte[] publicB = Read(wire, Width);
            BigInteger b = PublicValue(publicB);
            BigInteger u = Scrambler(publicA, publicB);
            BigInteger x = PasswordExponent(salt, code);
            BigInteger basis = (b - (Multiplier * BigInteger.ModPow(G, x, N) % N) + N) % N;
            BigInteger shared = BigInteger.ModPow(basis, secretA + u * x, N);
            Confirm(wire, certificateHash, salt, publicA, publicB, shared, false);
        }

        private static BigInteger PasswordExponent(byte[] salt, string code)
        {
            byte[] password = Utf8.GetBytes(code);
            try { return Number(Hash(salt, Hash(Identity, password))); }
            finally { Array.Clear(password, 0, password.Length); }
        }

        private static BigInteger Scrambler(byte[] publicA, byte[] publicB)
        {
            BigInteger u = Number(Hash(publicA, publicB));
            if (u.IsZero) throw Failure();
            return u;
        }

        private static BigInteger PublicValue(byte[] bytes)
        {
            BigInteger value = Number(bytes);
            if (value <= 1 || value >= N - 1) throw Failure();
            return value;
        }

        private static void Confirm(Stream wire, byte[] certificateHash, byte[] salt,
            byte[] publicA, byte[] publicB, BigInteger shared, bool host)
        {
            if (shared <= 1 || shared >= N - 1) throw Failure();
            byte[] transcript = Hash(Version, certificateHash, salt, publicA, publicB);
            byte[] key = Hash(Pad(shared));
            try
            {
                using (HMACSHA256 mac = new HMACSHA256(key))
                {
                    byte[] viewerProof = mac.ComputeHash(Hash(ViewerRole, transcript));
                    byte[] hostProof = mac.ComputeHash(Hash(HostRole, transcript));
                    if (host)
                    {
                        if (!Equal(Read(wire, HashSize), viewerProof))
                        {
                            wire.WriteByte(0);
                            wire.Flush();
                            throw Failure();
                        }
                        wire.WriteByte(1);
                        Write(wire, hostProof);
                    }
                    else
                    {
                        Write(wire, viewerProof);
                        if (wire.ReadByte() != 1 || !Equal(Read(wire, HashSize), hostProof)) throw Failure();
                    }
                }
            }
            finally { Array.Clear(key, 0, key.Length); }
        }

        private static AuthenticationException Failure()
        {
            return new AuthenticationException("控制码或被控端身份验证失败。");
        }

        private static bool Equal(byte[] left, byte[] right)
        {
            int different = 0;
            for (int i = 0; i < left.Length; i++) different |= left[i] ^ right[i];
            return different == 0;
        }

        private static BigInteger Exponent()
        {
            BigInteger result;
            do { result = Number(RandomBytes(32)); } while (result.IsZero);
            return result;
        }

        private static byte[] RandomBytes(int count)
        {
            byte[] output = new byte[count];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(output);
            return output;
        }

        private static BigInteger Number(byte[] bytes)
        {
            byte[] little = new byte[bytes.Length + 1];
            for (int i = 0; i < bytes.Length; i++) little[i] = bytes[bytes.Length - 1 - i];
            return new BigInteger(little);
        }

        private static byte[] Pad(BigInteger value)
        {
            byte[] little = value.ToByteArray();
            byte[] big = new byte[Width];
            for (int i = 0; i < Math.Min(Width, little.Length); i++) big[Width - 1 - i] = little[i];
            return big;
        }

        private static byte[] Hash(params byte[][] parts)
        {
            using (SHA256 hash = SHA256.Create())
            {
                foreach (byte[] part in parts) hash.TransformBlock(part, 0, part.Length, null, 0);
                hash.TransformFinalBlock(new byte[0], 0, 0);
                return hash.Hash;
            }
        }

        private static byte[] Read(Stream wire, int count)
        {
            byte[] result = new byte[count];
            int offset = 0;
            while (offset < count)
            {
                int received = wire.Read(result, offset, count - offset);
                if (received == 0) throw new EndOfStreamException();
                offset += received;
            }
            return result;
        }

        private static void Write(Stream wire, params byte[][] parts)
        {
            foreach (byte[] part in parts) wire.Write(part, 0, part.Length);
            wire.Flush();
        }
    }
}
