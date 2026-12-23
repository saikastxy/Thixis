#if !THIXIS_CHECKS
#error DeviceIdentityTests must use an isolated THIXIS_CHECKS key.
#endif
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using LanDesktop.Direct;

internal static class DeviceIdentityTests
{
    private static int checks;

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
        checks++;
    }

    private static void CheckTls(X509Certificate2 certificate)
    {
        const string code = "TestDevice2026";
        using (var requests = new BlockingCollection<byte[]>())
        using (var replies = new BlockingCollection<byte[]>())
        using (var host = new ProtocolTests.TestPipe(requests, replies))
        using (var viewer = new ProtocolTests.TestPipe(replies, requests))
        {
            Task server = Task.Run(delegate {
                using (SslStream tls = ControlCode.OpenHost(host, certificate, code))
                    DesktopProtocol.WriteDecision(tls, true);
            });
            using (SslStream tls = ControlCode.OpenViewer(viewer, code))
            {
                Check(DesktopProtocol.ReadDecision(tls), "TLS with nonexportable CNG key");
                Check(DesktopProtocol.DeviceId(tls.RemoteCertificate) == DesktopProtocol.DeviceId(certificate),
                    "Authenticated remote identity");
                Check(DesktopProtocol.ReconnectHint(tls.RemoteCertificate).SequenceEqual(
                    DesktopProtocol.ReconnectHint(certificate)), "Authenticated share hint");
            }
            Check(server.Wait(10000), "Host handshake finished");
        }
    }

    private static void CheckUnsuitableKey(string name)
    {
        using (CngKey temporary = CngKey.Create(CngAlgorithm.Rsa))
        {
            bool rejected = false;
            try { using (DesktopProtocol.CreateCertificate(temporary)) { } }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected, "Never mark an ephemeral key as a reconnect identity");
        }
        var settings = new CngKeyCreationParameters { ExportPolicy = CngExportPolicies.AllowExport };
        using (CngKey key = CngKey.Create(CngAlgorithm.Rsa, name, settings))
        {
            try
            {
                bool rejected = false;
                try { using (DesktopDeviceIdentity.CreateCertificate()) { } }
                catch (InvalidOperationException) { rejected = true; }
                Check(rejected, "Reject an exportable device key");
                using (CngKey original = CngKey.Open(name))
                    Check(original.ExportPolicy == CngExportPolicies.AllowExport, "Do not overwrite a rejected key");
            }
            finally { key.Delete(); }
        }
    }

    public static void Main()
    {
        string name = DesktopDeviceIdentity.TestKeyName;
        Check(!CngKey.Exists(name), "Fresh test identity");
        CheckUnsuitableKey(name);
        using (var invitation = DesktopProtocol.CreateCertificate())
        {
            Check(!DesktopProtocol.SupportsReconnect(invitation) &&
                DesktopProtocol.DeviceId(invitation) == null && DesktopProtocol.ReconnectHint(invitation) == null,
                "Invitations never advertise persistent identity or reconnect");
            Check(!CngKey.Exists(name), "No device key created for invitations");
        }
        string device;
        byte[] hint;
        using (var first = DesktopDeviceIdentity.CreateCertificate())
        using (SHA256 sha = SHA256.Create())
        {
            Check(DesktopProtocol.SupportsReconnect(first), "Advertise reconnect");
            Check(first.HasPrivateKey && (first.NotAfter - first.NotBefore).TotalHours < 25, "Short-lived sharing certificate");
            Check(DesktopProtocol.SupportsFileTransfer(first) && DesktopProtocol.SupportsSharedTerminal(first) &&
                DesktopProtocol.SupportsPresence(first) && DesktopProtocol.SessionHost(first) == Environment.MachineName,
                "Existing capabilities preserved");
            device = DesktopProtocol.DeviceId(first);
            Check(device == BitConverter.ToString(sha.ComputeHash(first.GetPublicKey())).Replace("-", ""),
                "Device ID is the full SHA-256 of the RSA public key");
            hint = DesktopProtocol.ReconnectHint(first);
            Check(hint.SequenceEqual(sha.ComputeHash(first.RawData)), "Hint is the full certificate digest");
            CheckTls(first);
        }
        using (CngKey key = CngKey.Open(name))
            Check(!key.IsMachineKey && !key.IsEphemeral && key.ExportPolicy == CngExportPolicies.None,
                "Persistent current-user nonexportable key");
        using (var second = DesktopDeviceIdentity.CreateCertificate())
        {
            Check(DesktopProtocol.DeviceId(second) == device, "Reopening a share preserves device identity");
            Check(!DesktopProtocol.ReconnectHint(second).SequenceEqual(hint), "New share rotates the hint");
            CheckTls(second);
        }
        using (var unavailable = DesktopDeviceIdentity.CreateCertificate(false))
            Check(!DesktopProtocol.SupportsReconnect(unavailable) &&
                DesktopProtocol.ReconnectHint(unavailable) == null, "No reconnect if network identity is unavailable");
        using (CngKey key = CngKey.Open(name)) key.Delete();
        using (var other = DesktopDeviceIdentity.CreateCertificate())
            Check(DesktopProtocol.DeviceId(other) != device, "A different key changes identity even on the same host");
        using (CngKey key = CngKey.Open(name)) key.Delete();
        Console.WriteLine("Passed {0} desktop device identity checks.", checks);
    }
}
