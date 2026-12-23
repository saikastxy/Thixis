using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using LanDesktop.Controller;

namespace LanDesktop.Direct
{
    internal enum DiscoveryMode { CurrentDesktop, IndependentDesktop }

    internal sealed class DiscoveredHost
    {
        public readonly string Name, Address;
        public readonly bool WindowsAccounts;

        public DiscoveredHost(string name, IPAddress address, bool windowsAccounts)
        {
            Name = name;
            Address = address.ToString();
            WindowsAccounts = windowsAccounts;
        }

        public override string ToString() { return Name + "  (" + Address + ")"; }
    }

    internal static class LanDiscovery
    {
        internal static int ServicePort(DiscoveryMode mode)
        {
            return mode == DiscoveryMode.IndependentDesktop ? 45833 : 45832;
        }
        // A response is at most the size of the padded request. The payload contains no address or port.
        internal const int PacketSize = 128;
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("LanDesktop\x01");
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private const int NonceLength = 16;
        private static readonly int NonceOffset = Magic.Length + 1;
        private static readonly int NameOffset = NonceOffset + NonceLength;
        private const int HintLength = 32;

        // R and A carry a nonce-specific filter for a single running share. The hash
        // of the TLS certificate is public. Only the authenticated TCP connection
        // can establish identity, regardless of which addresses UDP returns.
        private static byte[] Filter(byte[] packet, int length, byte[] hint)
        {
            using (var mac = new HMACSHA256(hint)) return mac.ComputeHash(packet, 0, length);
        }

        private static bool MatchesFilter(byte[] packet, int offset, byte[] hint)
        {
            if (hint == null || hint.Length != HintLength) return false;
            byte[] expected = Filter(packet, offset, hint);
            int diff = 0;
            for (int i = 0; i < expected.Length; i++) diff |= packet[offset + i] ^ expected[i];
            return diff == 0;
        }

        internal static byte[] NewQuery(DiscoveryMode mode = DiscoveryMode.CurrentDesktop, byte[] reconnectHint = null)
        {
            byte[] nonce = new byte[NonceLength];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(nonce);
            byte[] query = new byte[PacketSize];
            Magic.CopyTo(query, 0);
            query[Magic.Length] = mode == DiscoveryMode.IndependentDesktop ? (byte)'I' : (byte)'Q';
            nonce.CopyTo(query, NonceOffset);
            if (reconnectHint != null)
            {
                if (mode != DiscoveryMode.CurrentDesktop || reconnectHint.Length != HintLength)
                    throw new ArgumentException("重连探测需要当前桌面共享的证书摘要。", "reconnectHint");
                query[Magic.Length] = (byte)'R';
                Filter(query, NameOffset, reconnectHint).CopyTo(query, NameOffset);
            }
            return query;
        }

        private static bool HasHeader(byte[] packet, int length, char kind)
        {
            if (length < NameOffset || length > PacketSize || packet.Length < length || packet[Magic.Length] != (byte)kind)
                return false;
            for (int i = 0; i < Magic.Length; i++) if (packet[i] != Magic[i]) return false;
            return true;
        }

        internal static bool IsQuery(byte[] packet, int length, DiscoveryMode mode = DiscoveryMode.CurrentDesktop,
            byte[] reconnectHint = null)
        {
            if (length != PacketSize) return false;
            bool reconnect = mode == DiscoveryMode.CurrentDesktop && HasHeader(packet, length, 'R');
            if (!reconnect && !HasHeader(packet, length, mode == DiscoveryMode.IndependentDesktop ? 'I' : 'Q')) return false;
            for (int i = NameOffset + (reconnect ? HintLength : 0); i < length; i++) if (packet[i] != 0) return false;
            return !reconnect || MatchesFilter(packet, NameOffset, reconnectHint);
        }

        private static bool ValidName(string name)
        {
            if (String.IsNullOrWhiteSpace(name) || name != name.Trim()) return false;
            foreach (char c in name)
                if (!Char.IsLetterOrDigit(c) && c != '-' && c != '_' && c != '.' && c != ' ') return false;
            return true;
        }

        // Windows session hosts send their local account authority. It may be used in MACHINE\user.
        private static bool ValidAccountAuthority(string name)
        {
            if (String.IsNullOrEmpty(name) || name.Length > 15) return false;
            foreach (char c in name)
                if (!Char.IsLetterOrDigit(c) && c != '-' && c != '_') return false;
            return true;
        }

        internal static byte[] Reply(byte[] query, string name, byte[] reconnectHint = null)
        {
            bool independent = query[Magic.Length] == (byte)'I';
            bool reconnect = query[Magic.Length] == (byte)'R';
            int trailer = reconnect ? HintLength : 0;
            if (independent && !ValidAccountAuthority(name))
                throw new ArgumentException("此计算机名不能用作 Windows 本地账户的登录前缀。");
            if (!ValidName(name) || Utf8.GetByteCount(name) > PacketSize - NameOffset - trailer) name = "Windows 设备";
            byte[] encoded = Utf8.GetBytes(name);
            byte[] response = new byte[NameOffset + encoded.Length + trailer];
            Array.Copy(query, response, NameOffset);
            response[Magic.Length] = reconnect ? (byte)'A' : independent ? (byte)'D' : (byte)'H';
            encoded.CopyTo(response, NameOffset);
            if (reconnect)
                Filter(response, NameOffset + encoded.Length, reconnectHint).CopyTo(response, NameOffset + encoded.Length);
            return response;
        }

        internal static DiscoveredHost ReadReply(byte[] packet, int length, byte[] query, IPAddress source,
            byte[] reconnectHint = null)
        {
            bool independent = query[Magic.Length] == (byte)'I';
            bool reconnect = query[Magic.Length] == (byte)'R';
            bool windowsAccounts = independent && HasHeader(packet, length, 'D');
            if (!windowsAccounts && !HasHeader(packet, length, reconnect ? 'A' : independent ? 'L' : 'H')) return null;
            for (int i = NonceOffset; i < NameOffset; i++) if (packet[i] != query[i]) return null;
            if (reconnect)
            {
                length -= HintLength;
                if (length <= NameOffset || !MatchesFilter(packet, length, reconnectHint)) return null;
            }
            try
            {
                string name = Utf8.GetString(packet, NameOffset, length - NameOffset);
                if (!ValidName(name) || (windowsAccounts && !ValidAccountAuthority(name))) return null;
                return new DiscoveredHost(name, source, windowsAccounts);
            }
            catch (DecoderFallbackException) { return null; }
        }

        private static IPEndPoint Endpoint(uint address, int port)
        {
            return new IPEndPoint(new IPAddress(Ipv4.Bytes(address)), port);
        }

        internal static bool IsLocalQuery(LanSubnet local, int incomingIndex, IPAddress destination, IPEndPoint peer)
        {
            return destination != null && destination.AddressFamily == AddressFamily.InterNetwork &&
                incomingIndex == local.InterfaceIndex && Ipv4.Read(destination) == local.Broadcast &&
                peer.Port >= 1024 && local.ContainsHost(Ipv4.Read(peer.Address));
        }

        internal static bool HasRdpListener(IPAddress selected, IPEndPoint[] listeners)
        {
            foreach (IPEndPoint listener in listeners)
                if (listener.Port == 3389 && (listener.Address.Equals(selected) || listener.Address.Equals(IPAddress.Any)))
                    return true;
            return false;
        }

        public static IDisposable Listen(LanSubnet local, DiscoveryMode mode = DiscoveryMode.CurrentDesktop,
            byte[] reconnectHint = null)
        {
            return new Responder(local, mode, reconnectHint);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WsaBuffer
        {
            public int Length;
            public IntPtr Data;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WsaMessage
        {
            public IntPtr Destination;
            public int AddressLength;
            public IntPtr Buffers;
            public int BufferCount;
            public WsaBuffer Control;
            public int Flags;
        }

        // A WSACMSGHDR followed by IN_PKTINFO (Windows SDK ws2def.h and ws2ipdef.h).
        [StructLayout(LayoutKind.Sequential)]
        private struct PacketControl
        {
            public UIntPtr Length;
            public int Level, Type;
            public uint Address;
            public int InterfaceIndex;
        }

        [DllImport("ws2_32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern int WSASendMsg(IntPtr socket, ref WsaMessage message, int flags,
            out int sent, IntPtr overlapped, IntPtr completion);

        // Winsock can select a secondary source address per datagram while using the original listening port.
        internal static void SendFrom(Socket socket, uint source, int index, byte[] data, IPEndPoint peer)
        {
            SocketAddress address = peer.Serialize();
            int controlSize = Marshal.SizeOf(typeof(PacketControl));
            int bufferSize = Marshal.SizeOf(typeof(WsaBuffer));
            IntPtr destination = Marshal.AllocHGlobal(address.Size + controlSize + bufferSize + data.Length);
            try
            {
                IntPtr control = destination + address.Size;
                IntPtr buffer = control + controlSize;
                IntPtr payload = buffer + bufferSize;
                for (int i = 0; i < address.Size; i++) Marshal.WriteByte(destination, i, address[i]);
                Marshal.Copy(data, 0, payload, data.Length);
                Marshal.StructureToPtr(new PacketControl {
                    Length = (UIntPtr)controlSize, Level = (int)SocketOptionLevel.IP,
                    Type = (int)SocketOptionName.PacketInformation,
                    Address = BitConverter.ToUInt32(Ipv4.Bytes(source), 0), InterfaceIndex = index
                }, control, false);
                Marshal.StructureToPtr(new WsaBuffer { Length = data.Length, Data = payload }, buffer, false);
                WsaMessage message = new WsaMessage {
                    Destination = destination, AddressLength = address.Size, Buffers = buffer, BufferCount = 1,
                    Control = new WsaBuffer { Length = controlSize, Data = control }
                };
                int sent;
                if (WSASendMsg(socket.Handle, ref message, 0, out sent, IntPtr.Zero, IntPtr.Zero) != 0)
                    throw new SocketException(Marshal.GetLastWin32Error());
            }
            finally { Marshal.FreeHGlobal(destination); }
        }

        private sealed class Responder : IDisposable
        {
            private readonly LanSubnet local;
            private readonly DiscoveryMode mode;
            private readonly byte[] reconnectHint;
            private readonly Socket receiver = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            private readonly object sendGate = new object();
            private readonly string name;
            private volatile bool stopped;

            public Responder(LanSubnet local, DiscoveryMode mode, byte[] reconnectHint)
            {
                this.local = local;
                this.mode = mode;
                this.reconnectHint = reconnectHint == null ? null : (byte[])reconnectHint.Clone();
                try
                {
                    if (local == null) throw new ArgumentNullException("local");
                    name = Environment.MachineName;
                    if (mode == DiscoveryMode.IndependentDesktop && !ValidAccountAuthority(name))
                        throw new InvalidOperationException("计算机名称不能作为本地账户的登录前缀，请在控制端手动输入地址和完整账户名。");
                    // Directed broadcasts are received on the wildcard socket. IP_PKTINFO identifies
                    // the receiving interface, including on machines with overlapping private networks.
                    receiver.ExclusiveAddressUse = true;
                    receiver.SendTimeout = 500;
                    receiver.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
                    receiver.Bind(new IPEndPoint(IPAddress.Any, ServicePort(mode)));
                    Thread worker = new Thread(Run);
                    worker.IsBackground = true;
                    worker.Start();
                }
                catch { Dispose(); throw; }
            }

            private void Run()
            {
                byte[] buffer = new byte[PacketSize + 1];
                Stopwatch window = Stopwatch.StartNew();
                IPAddress selected = new IPAddress(Ipv4.Bytes(local.Address));
                bool? rdpReady = null;
                int replies = 0;
                while (!stopped)
                {
                    try
                    {
                        EndPoint source = new IPEndPoint(IPAddress.Any, 0);
                        SocketFlags flags = SocketFlags.None;
                        IPPacketInformation info;
                        int size = receiver.ReceiveMessageFrom(buffer, 0, buffer.Length, ref flags, ref source, out info);
                        IPEndPoint peer = (IPEndPoint)source;
                        if ((flags & SocketFlags.Truncated) != 0 || !IsLocalQuery(local, info.Interface, info.Address, peer) ||
                            !IsQuery(buffer, size, mode, reconnectHint)) continue;
                        if (window.ElapsedMilliseconds >= 1000)
                        {
                            window.Restart();
                            replies = 0;
                            rdpReady = null;
                        }
                        if (replies >= 32) continue;
                        replies++;
                        if (!NetworkSnapshot.Read().CanConnectVia(Ipv4.Read(peer.Address), local)) continue;
                        if (mode == DiscoveryMode.IndependentDesktop)
                        {
                            // A stopped service or one bound to another NIC must disappear from the list.
                            // Read the local listener table at most once per response window.
                            if (!rdpReady.HasValue)
                            {
                                rdpReady = false;
                                rdpReady = HasRdpListener(selected, IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners());
                            }
                            if (!rdpReady.Value) continue;
                        }
                        lock (sendGate)
                        {
                            if (stopped) return;
                            SendFrom(receiver, local.Address, local.InterfaceIndex, Reply(buffer, name, reconnectHint), peer);
                        }
                    }
                    catch (ObjectDisposedException) { return; }
                    catch (SocketException ex)
                    {
                        if (stopped) return;
                        if (ex.SocketErrorCode != SocketError.MessageSize) Thread.Sleep(50);
                    }
                    catch (NetworkInformationException) { if (!stopped) Thread.Sleep(50); }
                    catch (InvalidOperationException) { if (!stopped) Thread.Sleep(50); }
                    catch (NotSupportedException) { if (!stopped) Thread.Sleep(50); }
                    catch (System.Security.SecurityException) { if (!stopped) Thread.Sleep(50); }
                }
            }

            public void Dispose()
            {
                // Keep the synchronous native send from racing a close/reuse of this socket handle.
                lock (sendGate) { stopped = true; receiver.Close(); }
            }
        }

        private sealed class Probe : IDisposable
        {
            public readonly LanSubnet Local;
            public readonly byte[] Query;
            public readonly int Port;
            public readonly Socket Socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            private readonly bool reconnect;

            public Probe(LanSubnet local, DiscoveryMode mode, byte[] reconnectHint)
            {
                Local = local;
                Port = ServicePort(mode);
                reconnect = reconnectHint != null;
                try
                {
                    Query = NewQuery(mode, reconnectHint);
                    Socket.EnableBroadcast = true;
                    Socket.Ttl = 1;
                    if (reconnect) Socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
                    Socket.Bind(Endpoint(local.Address, 0));
                    Send();
                }
                catch { Dispose(); throw; }
            }

            public void Send()
            {
                IPEndPoint broadcast = Endpoint(Local.Broadcast, Port);
                if (reconnect) SendFrom(Socket, Local.Address, Local.InterfaceIndex, Query, broadcast);
                else Socket.SendTo(Query, broadcast);
            }

            public int Receive(byte[] buffer, ref EndPoint source)
            {
                if (!reconnect) return Socket.ReceiveFrom(buffer, ref source);
                SocketFlags flags = SocketFlags.None;
                IPPacketInformation info;
                int size = Socket.ReceiveMessageFrom(buffer, 0, buffer.Length, ref flags, ref source, out info);
                if ((flags & SocketFlags.Truncated) != 0 || info.Interface != Local.InterfaceIndex ||
                    info.Address == null || Ipv4.Read(info.Address) != Local.Address) return 0;
                return size;
            }
            public void Dispose() { Socket.Close(); }
        }

        public static List<DiscoveredHost> Search(DiscoveryMode mode = DiscoveryMode.CurrentDesktop)
        {
            return Search(mode, null, null);
        }

        internal static List<DiscoveredHost> SearchReconnect(LanSubnet local, byte[] reconnectHint)
        {
            if (local == null) throw new ArgumentNullException("local");
            if (reconnectHint == null || reconnectHint.Length != HintLength)
                throw new ArgumentException("重连探测需要当前桌面共享的证书摘要。", "reconnectHint");
            return Search(DiscoveryMode.CurrentDesktop, local, reconnectHint);
        }

        internal static bool SameBinding(LanSubnet selected, LanSubnet available)
        {
            return selected.InterfaceIndex == available.InterfaceIndex && selected.Address == available.Address &&
                selected.Mask == available.Mask;
        }

        private static List<DiscoveredHost> Search(DiscoveryMode mode, LanSubnet selected, byte[] reconnectHint)
        {
            NetworkSnapshot network = NetworkSnapshot.Read();
            List<Probe> probes = new List<Probe>();
            Dictionary<uint, DiscoveredHost> hosts = new Dictionary<uint, DiscoveredHost>();
            try
            {
                foreach (LanSubnet subnet in network.Subnets)
                {
                    if (selected != null && !SameBinding(selected, subnet)) continue;
                    try { probes.Add(new Probe(subnet, mode, reconnectHint)); }
                    catch (SocketException) { } // A disconnected adapter must not hide hosts on other adapters.
                    if (selected != null) break;
                }
                // Do not silently broaden a reconnect search when the selected interface disappears.
                if (selected != null && probes.Count == 0) return new List<DiscoveredHost>();
                if (probes.Count == 0) throw new InvalidOperationException("没有可用于查找设备的直连私有 IPv4 网卡。");
                byte[] buffer = new byte[PacketSize + 1];
                Stopwatch elapsed = Stopwatch.StartNew();
                int duration = selected == null ? 1500 : 1000;
                int retryAfter = selected == null ? 600 : 450;
                bool retried = false;
                while (elapsed.ElapsedMilliseconds < duration && hosts.Count < 128)
                {
                    bool retry = !retried && elapsed.ElapsedMilliseconds >= retryAfter;
                    if (retry) retried = true;
                    foreach (Probe probe in probes)
                    {
                        try
                        {
                            if (retry) probe.Send();
                            // Drain bursts from many responders while giving each adapter a turn.
                            for (int i = 0; i < 32 && hosts.Count < 128 && probe.Socket.Poll(0, SelectMode.SelectRead); i++)
                            {
                                EndPoint source = new IPEndPoint(IPAddress.Any, 0);
                                int size = probe.Receive(buffer, ref source);
                                IPEndPoint peer = (IPEndPoint)source;
                                if (peer.Port != probe.Port) continue;
                                uint address = Ipv4.Read(peer.Address);
                                DiscoveredHost host = ReadReply(buffer, size, probe.Query, peer.Address, reconnectHint);
                                if (host != null && !hosts.ContainsKey(address) && network.CanConnectVia(address, probe.Local))
                                    hosts.Add(address, host);
                            }
                        }
                        catch (SocketException) { } // Includes oversized or truncated datagrams.
                        if (hosts.Count >= 128) break;
                    }
                    if (selected != null && hosts.Count != 0) break;
                    Thread.Sleep(10);
                }
            }
            finally { foreach (Probe probe in probes) probe.Dispose(); }
            List<DiscoveredHost> result = new List<DiscoveredHost>(hosts.Values);
            result.Sort(delegate(DiscoveredHost a, DiscoveredHost b) {
                int order = String.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                return order != 0 ? order : String.CompareOrdinal(a.Address, b.Address);
            });
            return result;
        }
    }

    // The elevated Windows Server management window loads Host.exe and owns this listener.
    public static class IndependentDesktopDiscovery
    {
        public static IDisposable Listen(string ipv4)
        {
            uint address;
            if (!Ipv4.TryParse(ipv4, out address)) throw new ArgumentException("请输入有效的局域网 IPv4 地址。");
            List<LanSubnet> matches = NetworkSnapshot.Read().Subnets.FindAll(s => s.Address == address);
            if (matches.Count != 1)
                throw new InvalidOperationException("所选地址未唯一绑定到可用的局域网网卡，请刷新接口。");
            return LanDiscovery.Listen(matches[0], DiscoveryMode.IndependentDesktop);
        }
    }
}
