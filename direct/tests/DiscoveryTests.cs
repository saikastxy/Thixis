using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LanDesktop.Controller;
using LanDesktop.Direct;

internal static class DiscoveryTests
{
    private static int count;

    private static void Check(bool condition, string description)
    {
        count++;
        if (!condition) throw new Exception(description);
    }

    private static void CheckSocketReply(DiscoveryMode mode)
    {
        // Only these two local sockets participate. Use an ephemeral service port so a running Host can coexist.
        using (Socket host = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        using (Socket viewer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
            host.ReceiveTimeout = viewer.ReceiveTimeout = 3000;
            host.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            host.Bind(new IPEndPoint(IPAddress.Any, 0));
            viewer.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            IPEndPoint endpoint = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)host.LocalEndPoint).Port);
            byte[] query = LanDiscovery.NewQuery(mode);
            viewer.SendTo(query, endpoint);
            byte[] buffer = new byte[LanDiscovery.PacketSize + 1];
            EndPoint source = new IPEndPoint(IPAddress.Any, 0);
            SocketFlags flags = SocketFlags.None;
            IPPacketInformation info;
            int size = host.ReceiveMessageFrom(buffer, 0, buffer.Length, ref flags, ref source, out info);
            Check(info.Interface > 0 && endpoint.Address.Equals(info.Address), "Winsock inbound destination and interface");
            Check(source.Equals(viewer.LocalEndPoint) && LanDiscovery.IsQuery(buffer, size, mode), "received matching local query");
            LanDiscovery.SendFrom(host, Ipv4.Read(info.Address), info.Interface, LanDiscovery.Reply(buffer, "Host"), (IPEndPoint)source);
            size = viewer.ReceiveFrom(buffer, ref source);
            Check(source.Equals(endpoint), "reply uses selected address and the original UDP service port");
            DiscoveredHost found = LanDiscovery.ReadReply(buffer, size, query, ((IPEndPoint)source).Address);
            Check(found.Name == "Host" && found.Address == "127.0.0.1" &&
                found.WindowsAccounts == (mode == DiscoveryMode.IndependentDesktop), "received valid solicited response");
        }
    }

    private static string ReadName(byte[] packet, int length, byte[] query)
    {
        DiscoveredHost host = LanDiscovery.ReadReply(packet, length, query, IPAddress.Loopback);
        return host == null ? null : host.Name;
    }

    private static void CheckIndependent()
    {
        DiscoveryMode mode = DiscoveryMode.IndependentDesktop;
        Check(LanDiscovery.ServicePort(mode) == 45833 && LanDiscovery.ServicePort(DiscoveryMode.CurrentDesktop) == 45832,
            "independent and console responders can listen concurrently");
        byte[] independent = LanDiscovery.NewQuery(mode);
        Check(independent.Length == 128 && Encoding.ASCII.GetString(independent, 0, 12) == "LanDesktop\u0001I",
            "portable independent query");
        byte[] shared = (byte[])independent.Clone();
        shared[11] = (byte)'Q';
        Check(!LanDiscovery.IsQuery(independent, independent.Length) && !LanDiscovery.IsQuery(shared, shared.Length, mode),
            "only answer queries for the enabled service");
        byte[] reply = LanDiscovery.Reply(independent, "DESK-01");
        Check(reply.Length == 35 && Encoding.ASCII.GetString(reply, 0, 12) == "LanDesktop\u0001D", "Windows wire format");
        Check(ReadName(reply, reply.Length, shared) == null, "do not list RDP host for console despite matching nonce");
        Check(ReadName(reply, reply.Length, LanDiscovery.NewQuery(mode)) == null, "reject unsolicited independent reply");
        reply[11] = (byte)'H';
        Check(ReadName(reply, reply.Length, independent) == null, "do not list console host for RDP despite matching nonce");
        reply[11] = (byte)'L';
        IPAddress address = IPAddress.Parse("192.168.1.20");
        Check(!LanDiscovery.HasRdpListener(address, new IPEndPoint[0]), "stopped RDP is not advertised");
        Check(LanDiscovery.HasRdpListener(address, new[] { new IPEndPoint(IPAddress.Any, 3389) }), "IPv4 wildcard RDP listener");
        Check(LanDiscovery.HasRdpListener(address, new[] { new IPEndPoint(address, 3389) }), "selected IPv4 RDP listener");
        Check(!LanDiscovery.HasRdpListener(address, new[] { new IPEndPoint(IPAddress.Loopback, 3389),
            new IPEndPoint(IPAddress.IPv6Any, 3389), new IPEndPoint(address, 3390) }), "other interfaces and ports excluded");
        DiscoveredHost linux = LanDiscovery.ReadReply(reply, reply.Length, independent, address);
        Check(linux.Name == "DESK-01" && linux.Address == address.ToString() && !linux.WindowsAccounts, "Linux short login");
        foreach (string invalid in new[] { ".", "nt.test", "bad name", "MYDOMAIN\\other", "a@b", new string('x', 16) })
        {
            byte[] encoded = Encoding.UTF8.GetBytes(invalid);
            byte[] packet = new byte[28 + encoded.Length];
            Array.Copy(independent, packet, 28);
            packet[11] = (byte)'D';
            encoded.CopyTo(packet, 28);
            Check(ReadName(packet, packet.Length, independent) == null, "invalid Windows account authority");
        }
    }

    private static void Main()
    {
        byte[] query = LanDiscovery.NewQuery();
        byte[] next = LanDiscovery.NewQuery();
        Check(LanDiscovery.IsQuery(query, query.Length), "valid query");
        Check(!LanDiscovery.IsQuery(query, query.Length - 1), "truncated query");
        byte[] reply = LanDiscovery.Reply(query, "美术室-PC");
        Check(ReadName(reply, reply.Length, query) == "美术室-PC", "Unicode name");
        Check(ReadName(reply, reply.Length, next) == null, "stale or unsolicited nonce");
        Check(ReadName(query, query.Length, query) == null, "query passed as reply");
        Check(!LanDiscovery.IsQuery(reply, reply.Length), "reply passed as query");
        Check(ReadName(reply, 0, query) == null, "empty datagram");
        Check(ReadName(reply, reply.Length + 1, query) == null, "inconsistent length");
        reply[reply.Length - 1] = 0xff;
        Check(ReadName(reply, reply.Length, query) == null, "malformed UTF-8");
        reply[reply.Length - 1] = (byte)'\n';
        Check(ReadName(reply, reply.Length, query) == null, "control character in response");
        foreach (string invalid in new[] { null, "", " A", "DISPLAY\u202EPC", new string('A', 300) })
        {
            byte[] fallback = LanDiscovery.Reply(query, invalid);
            Check(fallback.Length <= query.Length && ReadName(fallback, fallback.Length, query) == "Windows 设备",
                "bounded, printable fallback");
        }
        query[query.Length - 1] = 1;
        Check(!LanDiscovery.IsQuery(query, query.Length), "unexpected data in query");
        query[0]++;
        Check(!LanDiscovery.IsQuery(query, query.Length), "unrelated application");

        IPAddress broadcast = IPAddress.Parse("192.168.1.127");
        LanSubnet subnet = LanSubnet.Create(Ipv4.Read(IPAddress.Parse("192.168.1.10")),
            Ipv4.Read(IPAddress.Parse("255.255.255.128")), 5);
        IPEndPoint peer = new IPEndPoint(IPAddress.Parse("192.168.1.126"), 50000);
        Check(LanDiscovery.IsLocalQuery(subnet, 5, broadcast, peer), "selected NIC and broadcast");
        Check(!LanDiscovery.IsLocalQuery(subnet, 6, broadcast, peer), "another NIC on overlapping subnets");
        Check(!LanDiscovery.IsLocalQuery(subnet, 5, IPAddress.Parse("192.168.1.10"), peer), "not a discovery broadcast");
        Check(!LanDiscovery.IsLocalQuery(subnet, 5, IPAddress.Broadcast, peer), "limited broadcast");
        peer.Port = 53;
        Check(!LanDiscovery.IsLocalQuery(subnet, 5, broadcast, peer), "unsolicited traffic to a privileged port");
        peer.Port = 50000;
        foreach (string invalid in new[] { "192.168.1.0", "192.168.1.127", "192.168.1.128", "8.8.8.8" })
        {
            peer.Address = IPAddress.Parse(invalid);
            Check(!LanDiscovery.IsLocalQuery(subnet, 5, broadcast, peer), "peer outside usable host range");
        }
        CheckIndependent();
        CheckSocketReply(DiscoveryMode.CurrentDesktop);
        CheckSocketReply(DiscoveryMode.IndependentDesktop);
        Console.WriteLine("Passed {0} LAN discovery checks.", count);
    }
}
