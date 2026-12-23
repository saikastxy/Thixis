using System;
using System.Net;
using LanDesktop.Controller;
using LanDesktop.Direct;

internal static class TrustedNetworkTests
{
    private static int checks;
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        checks++;
    }

    private static LanSubnet Create(string address, int index, string mask = "255.255.255.0")
    {
        return LanSubnet.Create(Ipv4.Read(IPAddress.Parse(address)), Ipv4.Read(IPAddress.Parse(mask)), index);
    }

    public static void Main()
    {
        Guid network = Guid.NewGuid(), adapter = Guid.NewGuid();
        LanSubnet old = Create("192.168.2.125", 6), next = Create("192.168.2.145", 22);
        Func<LanSubnet, string> read = s => TrustedNetwork.Identity(s, network, adapter, false);
        string saved = read(old);
        Check(saved != null && saved == read(next), "a DHCP renewal or new interface index is recoverable");
        Check(TrustedNetwork.Identity(old, network, adapter, true) == network + "/" + adapter +
            "/192.168.2.125/255.255.255.0", "startup settings retain the exact previously approved address");
        Check(TrustedNetwork.Identity(old, network, adapter, true) != TrustedNetwork.Identity(next, network, adapter, true),
            "runtime rebind does not broaden startup permission");
        Check(read(Create("192.168.3.145", 22)) != saved && read(Create("192.168.2.145", 22, "255.255.254.0")) != saved,
            "different subnet or mask denied");
        Check(TrustedNetwork.Identity(next, Guid.NewGuid(), adapter, false) != saved &&
            TrustedNetwork.Identity(next, network, Guid.NewGuid(), false) != saved, "profile and adapter must match");
        Check(TrustedNetwork.Identity(next, Guid.Empty, adapter, false) == null &&
            TrustedNetwork.Identity(next, network, Guid.Empty, false) == null, "missing network identity denied");
        var state = new NetworkSnapshot();
        Check(TrustedNetwork.Resolve(saved, state, read) == null, "offline");
        state.Subnets.Add(next);
        state.Subnets.Add(Create("192.168.3.145", 22));
        Check(TrustedNetwork.Resolve(saved, state, read) == next, "only matching subnet recovers");
        Check(TrustedNetwork.Resolve(null, state, read) == null &&
            TrustedNetwork.Resolve(saved, state, s => null) == null, "no fallback to the IP alone");
        state.Subnets.Add(old);
        Check(TrustedNetwork.Resolve(saved, state, read) == null, "ambiguous renewed address denied");
        state.Subnets.Remove(old);
        state.Subnets.Add(Create("192.168.2.145", 42));
        Check(TrustedNetwork.Resolve(saved, state, s => s.InterfaceIndex == 42 ? null : read(s)) == null,
            "duplicate address on another adapter denied");
        Console.WriteLine("Passed {0} trusted network checks.", checks);
    }
}
