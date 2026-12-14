using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace LanDesktop.Controller
{
    internal sealed class LanSubnet
    {
        public readonly uint Address;
        public readonly uint Mask;
        public readonly int Prefix;
        public readonly int InterfaceIndex;
        public readonly string AdapterName;
        public readonly bool HasGateway;
        public uint Network { get { return Address & Mask; } }
        public uint Broadcast { get { return Network | ~Mask; } }

        private LanSubnet(uint address, uint mask, int prefix, int index, string adapterName, bool hasGateway)
        {
            Address = address;
            Mask = mask;
            Prefix = prefix;
            InterfaceIndex = index;
            AdapterName = adapterName;
            HasGateway = hasGateway;
        }

        public static LanSubnet Create(uint address, uint mask, int index, string adapterName = "", bool hasGateway = false)
        {
            int minimumPrefix = Ipv4.PrivatePrefix(address);
            int prefix = 0;
            for (uint bit = 0x80000000U; bit != 0 && (mask & bit) != 0; bit >>= 1)
                prefix++;
            // 只接受连续掩码，且整段地址均为 RFC 1918 私有地址。
            if (minimumPrefix == 0 || prefix < minimumPrefix || prefix > 30 ||
                (0xffffffffU << (32 - prefix)) != mask)
                return null;
            return new LanSubnet(address, mask, prefix, index, adapterName, hasGateway);
        }

        public bool ContainsHost(uint target)
        {
            return (target & Mask) == Network && target != Network && target != Broadcast;
        }
    }

    internal static class Ipv4
    {
        public static bool TryParse(string text, out uint value)
        {
            value = 0;
            string[] parts = (text ?? "").Trim().Split('.');
            if (parts.Length != 4) return false;
            uint result = 0;
            foreach (string part in parts)
            {
                if (part.Length == 0 || part.Length > 3 || (part.Length > 1 && part[0] == '0'))
                    return false;
                int number = 0;
                foreach (char digit in part)
                {
                    if (digit < '0' || digit > '9') return false;
                    number = number * 10 + digit - '0';
                }
                if (number > 255) return false;
                result = (result << 8) | (uint)number;
            }
            value = result;
            return true;
        }

        public static int PrivatePrefix(uint value)
        {
            if ((value >> 24) == 10) return 8;
            if ((value >> 20) == 0xac1) return 12;
            if ((value >> 16) == 0xc0a8) return 16;
            return 0;
        }

        public static uint Read(IPAddress address)
        {
            byte[] b = address.GetAddressBytes();
            return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        }

        public static byte[] Bytes(uint value)
        {
            return new byte[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value };
        }

        public static string Format(uint value)
        {
            return new IPAddress(Bytes(value)).ToString();
        }
    }

    internal sealed class NetworkSnapshot
    {
        public readonly List<LanSubnet> Subnets = new List<LanSubnet>();
        public readonly HashSet<uint> OwnAddresses = new HashSet<uint>();

        private static bool IsLan(NetworkInterfaceType type)
        {
            return type == NetworkInterfaceType.Ethernet || type == NetworkInterfaceType.Wireless80211 ||
                   type == NetworkInterfaceType.GigabitEthernet || type == NetworkInterfaceType.FastEthernetFx ||
                   type == NetworkInterfaceType.FastEthernetT || type == NetworkInterfaceType.Ethernet3Megabit;
        }

        public static NetworkSnapshot Read()
        {
            NetworkSnapshot snapshot = new NetworkSnapshot();
            foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!adapter.Supports(NetworkInterfaceComponent.IPv4)) continue;
                try
                {
                    IPInterfaceProperties properties = adapter.GetIPProperties();
                    bool available = adapter.OperationalStatus == OperationalStatus.Up && IsLan(adapter.NetworkInterfaceType);
                    bool hasGateway = false;
                    foreach (GatewayIPAddressInformation gateway in properties.GatewayAddresses)
                    {
                        if (gateway.Address.AddressFamily == AddressFamily.InterNetwork &&
                            !gateway.Address.Equals(IPAddress.Any)) { hasGateway = true; break; }
                    }
                    foreach (UnicastIPAddressInformation entry in properties.UnicastAddresses)
                    {
                        if (entry.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        uint localAddress = Ipv4.Read(entry.Address);
                        snapshot.OwnAddresses.Add(localAddress);
                        if (!available || entry.IPv4Mask == null) continue;
                        LanSubnet subnet = LanSubnet.Create(localAddress, Ipv4.Read(entry.IPv4Mask),
                            properties.GetIPv4Properties().Index, adapter.Name, hasGateway);
                        if (subnet != null) snapshot.Subnets.Add(subnet);
                    }
                }
                catch (NetworkInformationException)
                {
                    // 热插拔时网卡可能在枚举途中消失。
                }
            }
            return snapshot;
        }

        public bool IsDirectTarget(uint target, int routeIndex, uint nextHop)
        {
            if (OwnAddresses.Contains(target) || Ipv4.PrivatePrefix(target) == 0) return false;
            foreach (LanSubnet subnet in Subnets)
            {
                if (subnet.InterfaceIndex == routeIndex && subnet.ContainsHost(target) &&
                    (nextHop == 0 || nextHop == subnet.Address))
                    return true;
            }
            return false;
        }

        // MIB_IPFORWARDROW。GetBestRoute 返回系统实际选择的出口，避免更具体的路由经网关转发。
        [StructLayout(LayoutKind.Sequential)]
        private struct ForwardRow
        {
            public uint Destination, Mask, Policy, NextHop, InterfaceIndex, Type, Protocol, Age;
            public uint NextHopAS, Metric1, Metric2, Metric3, Metric4, Metric5;
        }

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern uint GetBestRoute(uint destination, uint source, out ForwardRow row);

        public bool CanConnect(uint target)
        {
            ForwardRow row;
            uint result = GetBestRoute(BitConverter.ToUInt32(Ipv4.Bytes(target), 0), 0, out row);
            return result == 0 && row.Type == 3 &&
                   IsDirectTarget(target, (int)row.InterfaceIndex, Ipv4.Read(new IPAddress(BitConverter.GetBytes(row.NextHop))));
        }

        public bool CanConnectVia(uint target, LanSubnet local)
        {
            if (local == null || !local.ContainsHost(target) || OwnAddresses.Contains(target))
                return false;
            // Recheck the selected address and mask after DHCP changes or adapter removal.
            if (!Subnets.Exists(s => s.Address == local.Address && s.Mask == local.Mask &&
                s.InterfaceIndex == local.InterfaceIndex)) return false;
            ForwardRow row;
            if (GetBestRoute(BitConverter.ToUInt32(Ipv4.Bytes(target), 0),
                BitConverter.ToUInt32(Ipv4.Bytes(local.Address), 0), out row) != 0)
                return false;
            return row.Type == 3 && row.InterfaceIndex == (uint)local.InterfaceIndex &&
                (row.NextHop == 0 || row.NextHop == BitConverter.ToUInt32(Ipv4.Bytes(local.Address), 0));
        }

        public string Describe()
        {
            List<string> names = new List<string>();
            foreach (LanSubnet subnet in Subnets)
            {
                string name = Ipv4.Format(subnet.Network) + "/" + subnet.Prefix.ToString(CultureInfo.InvariantCulture);
                if (!names.Contains(name)) names.Add(name);
            }
            return names.Count == 0 ? "未检测到可用的局域网网段" : String.Join("、", names);
        }
    }

    internal static class RdpProfile
    {
        public static string Account(string value)
        {
            string account = value ?? "";
            foreach (char ch in account)
            {
                UnicodeCategory category = Char.GetUnicodeCategory(ch);
                if (Char.IsControl(ch) || category == UnicodeCategory.LineSeparator ||
                    category == UnicodeCategory.ParagraphSeparator || category == UnicodeCategory.Format)
                    throw new ArgumentException("账户名含有无效字符。");
            }
            account = account.Trim();
            if (account.Length > 256) throw new ArgumentException("账户名最多为 256 个字符。");
            return account;
        }

        public static string LoginAccount(string value, string windowsComputer)
        {
            string account = Account(value);
            if (String.IsNullOrEmpty(windowsComputer) || account.Length == 0 ||
                account.IndexOf('\\') >= 0 || account.IndexOf('@') >= 0)
                return account;
            return Account(windowsComputer + "\\" + account);
        }

        public static string Build(uint target, string user, int width, int height)
        {
            if (Ipv4.PrivatePrefix(target) == 0) throw new ArgumentException("需要局域网私有地址。");
            string account = Account(user);
            List<string> lines = new List<string>(new string[] {
                "full address:s:" + Ipv4.Format(target) + ":3389",
                "screen mode id:i:1",
                "desktopwidth:i:" + Math.Max(320, Math.Min(8192, width)).ToString(CultureInfo.InvariantCulture),
                "desktopheight:i:" + Math.Max(240, Math.Min(8192, height)).ToString(CultureInfo.InvariantCulture),
                "session bpp:i:32", "smart sizing:i:1", "dynamic resolution:i:1",
                "gatewayusagemethod:i:0", "gatewayprofileusagemethod:i:1", "gatewayhostname:s:",
                "loadbalanceinfo:s:", "use redirection server name:i:0", "autoreconnection enabled:i:0",
                "enableworkspacereconnect:i:0", "disableconnectionsharing:i:1", "administrative session:i:0",
                "authentication level:i:2", "enablecredsspsupport:i:1", "negotiate security layer:i:1",
                "prompt for credentials:i:1", "promptcredentialonce:i:0", "remoteapplicationmode:i:0",
                "alternate shell:s:", "shell working directory:s:",
                "redirectclipboard:i:0", "redirectprinters:i:0", "redirectcomports:i:0",
                "redirectsmartcards:i:0", "redirectwebauthn:i:0", "redirectlocation:i:0",
                "redirectdrives:i:0", "drivestoredirect:s:", "devicestoredirect:s:",
                "usbdevicestoredirect:s:", "camerastoredirect:s:", "redirectposdevices:i:0",
                "audiocapturemode:i:0", "audiomode:i:0"
            });
            if (account.Length != 0) lines.Add("username:s:" + account);
            return String.Join("\r\n", lines) + "\r\n";
        }

        // 用户本地目录内的单次连接文件。MSTSC 可在控制端窗口关闭后继续读取此文件。
        private static readonly string ProfileDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanDesktop", "Connections");

        public static string Write(string content)
        {
            Directory.CreateDirectory(ProfileDirectory);
            CleanOldProfiles();
            string path = Path.Combine(ProfileDirectory, Guid.NewGuid().ToString("N") + ".rdp");
            FileStream stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (stream)
                using (StreamWriter writer = new StreamWriter(stream, Encoding.Unicode))
                    writer.Write(content);
                return path;
            }
            catch
            {
                Delete(path);
                throw;
            }
        }

        private static void CleanOldProfiles()
        {
            DateTime cutoff = DateTime.UtcNow.AddDays(-2);
            try
            {
                foreach (string file in Directory.GetFiles(ProfileDirectory, "*.rdp"))
                {
                    Guid id;
                    if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out id) &&
                        File.GetLastWriteTimeUtc(file) < cutoff)
                        Delete(file);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public static void Delete(string path)
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
