using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using LanDesktop.Direct;

internal static class ControlCodeTests
{
    private static int checks;
    private const string Code = "客厅-PC 2026";

    private static void Check(bool success, string name)
    {
        if (!success) throw new Exception(name);
        checks++;
    }

    // Exercise Schannel and the real blocking protocol without a listener on a network interface.
    private static void Exchange(Action<Stream> host, Action<Stream> viewer,
        out Exception hostError, out Exception viewerError)
    {
        Exception first = null, second = null;
        using (BlockingCollection<byte[]> toHost = new BlockingCollection<byte[]>())
        using (BlockingCollection<byte[]> toViewer = new BlockingCollection<byte[]>())
        using (Stream server = new ProtocolTests.TestPipe(toHost, toViewer))
        using (Stream client = new ProtocolTests.TestPipe(toViewer, toHost))
        {
            Thread hostWorker = new Thread(delegate() {
                try { host(server); }
                catch (Exception ex) { first = ex; }
                finally { server.Dispose(); }
            });
            Thread viewerWorker = new Thread(delegate() {
                try { viewer(client); }
                catch (Exception ex) { second = ex; }
                finally { client.Dispose(); }
            });
            hostWorker.IsBackground = viewerWorker.IsBackground = true;
            hostWorker.Start();
            viewerWorker.Start();
            Check(hostWorker.Join(20000) && viewerWorker.Join(20000), "Both peers finished");
        }
        hostError = first;
        viewerError = second;
    }

    private static void TestTls(X509Certificate2 certificate, string entered, bool match)
    {
        Exception hostError, viewerError;
        bool approved = false, authenticated = false;
        Exchange(delegate(Stream wire) {
            using (SslStream tls = ControlCode.OpenHost(wire, certificate, Code))
            {
                approved = true;
                DesktopProtocol.WriteDecision(tls, true);
                if (DesktopProtocol.ReadInput(tls).Kind != InputKind.ReleaseAll)
                    throw new Exception("Viewer message");
            }
        }, delegate(Stream wire) {
            using (SslStream tls = ControlCode.OpenViewer(wire, entered))
            {
                authenticated = true;
                if (tls.SslProtocol != SslProtocols.Tls12 || !DesktopProtocol.ReadDecision(tls))
                    throw new Exception("Host message");
                DesktopProtocol.WriteInput(tls, new DesktopInput(InputKind.ReleaseAll));
            }
        }, out hostError, out viewerError);
        Check(approved == match && authenticated == match, "No application stream before mutual proof");
        if (match)
            Check(hostError == null && viewerError == null, "TLS desktop round-trip: " + hostError + " " + viewerError);
        else
            Check(hostError is AuthenticationException && viewerError is AuthenticationException,
                "Both endpoints rejected the wrong code: " + hostError + " " + viewerError);
    }

    private static void TestBinding()
    {
        Exception hostError, viewerError;
        byte[] hostHash = new byte[32];
        byte[] viewerHash = new byte[32];
        viewerHash[31] = 1;
        Exchange(wire => ControlCode.AuthenticateHost(wire, hostHash, Code),
            wire => ControlCode.AuthenticateViewer(wire, viewerHash, Code), out hostError, out viewerError);
        Check(hostError is AuthenticationException && viewerError is AuthenticationException,
            "A shared control code cannot bridge two different TLS certificates");
    }

    private static void TestHostProof()
    {
        Exception hostError, viewerError;
        Exchange(delegate(Stream wire) {
            using (BinaryReader reader = new BinaryReader(wire))
            {
                if (reader.ReadBytes(4 + 256).Length != 4 + 256) throw new EndOfStreamException();
                byte[] challenge = new byte[16 + 256];
                challenge[challenge.Length - 1] = 2;
                wire.Write(challenge, 0, challenge.Length);
                if (reader.ReadBytes(32).Length != 32) throw new EndOfStreamException();
                // A peer saying "accepted" still has to prove knowledge of the control code.
                wire.WriteByte(1);
                wire.Write(new byte[32], 0, 32);
                wire.Flush();
            }
        }, wire => ControlCode.AuthenticateViewer(wire, new byte[32], Code), out hostError, out viewerError);
        Check(hostError == null && viewerError is AuthenticationException, "Viewer requires a valid host proof");
    }

    public static void Main()
    {
        foreach (string value in new[] { Code, "12345678", "  带空格的控制码  ", new string('边', 64) })
            Check(ControlCode.Validate(value) == value, "Retain user-selected code exactly");
        foreach (string value in new[] { null, "1234567", "        ", "1234567\r", new string('x', 65), "1234567\uD800" })
        {
            try { ControlCode.Validate(value); }
            catch (ArgumentException) { checks++; continue; }
            throw new Exception("Malformed control code accepted");
        }
        // SRP rejects a zero client public value before producing a challenge.
        byte[] badHello = new byte[4 + 256];
        Array.Copy(System.Text.Encoding.ASCII.GetBytes("LDC2"), badHello, 4);
        bool rejected = false;
        try { ControlCode.AuthenticateHost(new MemoryStream(badHello), new byte[32], Code); }
        catch (AuthenticationException) { rejected = true; }
        Check(rejected, "Rejected invalid group element");
        using (X509Certificate2 certificate = DesktopProtocol.CreateCertificate())
        {
            TestTls(certificate, Code, true);
            TestTls(certificate, Code.ToLowerInvariant(), false);
            TestTls(certificate, Code, true);
        }
        TestBinding();
        TestHostProof();
        Console.WriteLine("Passed {0} control code checks.", checks);
    }
}
