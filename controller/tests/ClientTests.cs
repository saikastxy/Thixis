using System;
using System.Collections.Generic;
using System.Linq;
using LanDesktop.Controller;

internal static class ClientTests
{
    private static int count;

    private static uint Address(string text)
    {
        uint value;
        if (!Ipv4.TryParse(text, out value)) throw new Exception("Invalid test address: " + text);
        return value;
    }

    private static void Check(bool condition, string name)
    {
        count++;
        if (!condition) throw new Exception(name);
    }

    private static void Main()
    {
        foreach (string text in new[] { "127.1", "0xA.0.0.1", "192.168.001.10", "192.168.3.256",
            "192.168.1.1:3389", "192.168.1.", "1.-1.2.3", "１９２.168.1.1", "rdp.example", "::1" })
        {
            uint result;
            Check(!Ipv4.TryParse(text, out result), text);
        }
        foreach (string text in new[] { "172.15.255.255", "172.32.0.0", "100.64.0.1", "8.8.8.8",
            "127.0.0.1", "169.254.1.1", "192.167.255.255", "11.0.0.0" })
            Check(Ipv4.PrivatePrefix(Address(text)) == 0, text);
        foreach (string text in new[] { "10.0.0.1", "172.16.0.1", "172.31.255.254", "192.168.5.8" })
            Check(Ipv4.PrivatePrefix(Address(text)) > 0 && Ipv4.Format(Address(text)) == text, text);

        uint own = Address("192.168.2.130");
        foreach (string mask in new[] { "255.255.0.255", "255.0.0.0", "0.0.0.0", "255.255.255.255", "255.255.255.254" })
            Check(LanSubnet.Create(own, Address(mask), 8) == null, mask);
        NetworkSnapshot snapshot = new NetworkSnapshot();
        snapshot.Subnets.Add(LanSubnet.Create(own, Address("255.255.255.128"), 8));
        snapshot.OwnAddresses.Add(own);
        snapshot.OwnAddresses.Add(Address("192.168.2.140"));
        foreach (string text in new[] { "192.168.2.128", "192.168.2.255", "192.168.2.130",
            "192.168.2.140", "192.168.2.25", "192.168.3.155", "8.8.8.8" })
            Check(!snapshot.IsDirectTarget(Address(text), 8, 0), text);
        Check(snapshot.IsDirectTarget(Address("192.168.2.129"), 8, 0), "direct");
        Check(snapshot.IsDirectTarget(Address("192.168.2.254"), 8, own), "direct local next hop");
        Check(!snapshot.IsDirectTarget(Address("192.168.2.129"), 15, 0), "other interface");
        Check(!snapshot.IsDirectTarget(Address("192.168.2.129"), 8, Address("192.168.2.250")), "through router");

        foreach (string user in new[] { "user\r\nredirectclipboard:i:1", "\tuser", "name\0", "x\u2028y",
            new string('a', 257), "name\u202Ey" })
        {
            bool rejected = false;
            try { RdpProfile.Build(own, user, 800, 600); }
            catch (ArgumentException) { rejected = true; }
            Check(rejected, "unsafe username");
        }
        HashSet<string> settings = new HashSet<string>(RdpProfile.Build(Address("10.1.2.3"), " MYHOST\\用户 ",
            1024, 768).Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries));
        foreach (string expected in new[] { "full address:s:10.1.2.3:3389", "username:s:MYHOST\\用户",
            "authentication level:i:2", "redirectclipboard:i:0", "redirectdrives:i:0", "devicestoredirect:s:",
            "drivestoredirect:s:", "redirectcomports:i:0", "redirectsmartcards:i:0", "redirectwebauthn:i:0",
            "redirectprinters:i:0", "camerastoredirect:s:", "audiocapturemode:i:0", "redirectlocation:i:0",
            "gatewayusagemethod:i:0", "autoreconnection enabled:i:0", "prompt for credentials:i:1",
            "remoteapplicationmode:i:0", "loadbalanceinfo:s:", "usbdevicestoredirect:s:" })
            Check(settings.Contains(expected), expected);
        Check(!settings.Any(line => line.StartsWith("password", StringComparison.OrdinalIgnoreCase)), "no password");
        Check(!RdpProfile.Build(own, null, 1000, 700).Contains("username:s:"), "omit optional username");
        Check(RdpProfile.Build(own, "xfce-user", 1000, 700).Contains("username:s:xfce-user\r\n"), "Linux user");
        Check(RdpProfile.LoginAccount(" desk01 ", "RDSHOST") == @"RDSHOST\desk01", "registered local user");
        Check(RdpProfile.LoginAccount(@"DOMAIN\desk01", "RDSHOST") == @"DOMAIN\desk01", "explicit domain");
        Check(RdpProfile.LoginAccount("desk01@domain.test", "RDSHOST") == "desk01@domain.test", "explicit UPN");
        Check(RdpProfile.LoginAccount(" ", "RDSHOST") == "", "account supplied at logon");
        Check(RdpProfile.LoginAccount("desk01", null) == "desk01", "Linux or manually entered host");
        Console.WriteLine("Passed {0} controller checks.", count);
    }
}
