using System;
using System.Collections;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using LanDesktop.Controller;

namespace LanDesktop.Direct
{
    internal static class TrustedNetwork
    {
        // Typed Network List Manager interfaces preserve GUIDs which IDispatch cannot marshal.
        [ComImport, Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface NetworkList
        {
            object GetNetworks(int flags);
            object GetNetwork(Guid id);
            [return: MarshalAs(UnmanagedType.Interface)] object GetNetworkConnections();
        }
        [ComImport, Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface Connection
        {
            Profile GetNetwork();
            bool IsConnectedToInternet { [return: MarshalAs(UnmanagedType.VariantBool)] get; }
            bool IsConnected { [return: MarshalAs(UnmanagedType.VariantBool)] get; }
            int GetConnectivity();
            Guid GetConnectionId();
            Guid GetAdapterId();
        }
        [ComImport, Guid("DCB00002-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface Profile
        {
            string GetName();
            void SetName(string value);
            string GetDescription();
            void SetDescription(string value);
            Guid GetNetworkId();
        }

        // A running, authenticated share may follow a DHCP lease. Starting the
        // application still requires the exact address approved by the owner.
        public static string Read(LanSubnet local) { return Read(local, false); }
        public static string StartupIdentity(LanSubnet local) { return Read(local, true); }

        internal static string Identity(LanSubnet local, Guid profile, Guid adapter, bool startup)
        {
            if (profile == Guid.Empty || adapter == Guid.Empty || local == null ||
                !local.ContainsHost(local.Address)) return null;
            return profile + "/" + adapter + "/" + Ipv4.Format(startup ? local.Address : local.Network)
                + "/" + Ipv4.Format(local.Mask);
        }

        private static string Read(LanSubnet local, bool startup)
        {
            if (local == null) return null;
            try
            {
                // An interface index can be reused. Confirm its address, mask and
                // persistent adapter GUID before looking up its Windows profile.
                Guid adapterId = Guid.Empty;
                foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (!adapter.Supports(NetworkInterfaceComponent.IPv4) ||
                        adapter.OperationalStatus != OperationalStatus.Up) continue;
                    IPInterfaceProperties properties = adapter.GetIPProperties();
                    if (properties.GetIPv4Properties().Index != local.InterfaceIndex) continue;
                    foreach (UnicastIPAddressInformation ip in properties.UnicastAddresses)
                    {
                        if (ip.Address.AddressFamily != AddressFamily.InterNetwork ||
                            Ipv4.Read(ip.Address) != local.Address || ip.IPv4Mask == null ||
                            Ipv4.Read(ip.IPv4Mask) != local.Mask) continue;
                        if (ip.DuplicateAddressDetectionState != DuplicateAddressDetectionState.Preferred ||
                            !Guid.TryParse(adapter.Id, out adapterId)) return null;
                        break;
                    }
                    break;
                }
                if (adapterId == Guid.Empty) return null;
                NetworkList manager = (NetworkList)Activator.CreateInstance(Type.GetTypeFromCLSID(
                    new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B")));
                Guid profile = Guid.Empty;
                foreach (Connection connection in (IEnumerable)manager.GetNetworkConnections())
                {
                    if (!connection.IsConnected || connection.GetAdapterId() != adapterId) continue;
                    Guid id = connection.GetNetwork().GetNetworkId();
                    if (id == Guid.Empty || (profile != Guid.Empty && profile != id)) return null;
                    profile = id;
                }
                return Identity(local, profile, adapterId, startup);
            }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException || ex is AccessViolationException) throw;
                // A missing NLM service or a disappearing network is not a match.
                return null;
            }
        }

        public static LanSubnet Resolve(string identity, NetworkSnapshot snapshot)
        {
            return Resolve(identity, snapshot, Read);
        }

        internal static LanSubnet Resolve(string identity, NetworkSnapshot snapshot, Func<LanSubnet, string> read)
        {
            if (String.IsNullOrEmpty(identity) || snapshot == null) return null;
            LanSubnet selected = null;
            foreach (LanSubnet candidate in snapshot.Subnets)
            {
                if (!candidate.ContainsHost(candidate.Address) || read(candidate) != identity) continue;
                if (selected != null) return null;
                selected = candidate;
            }
            // Binding an address also present on another adapter is ambiguous.
            if (selected != null && snapshot.Subnets.Exists(s => s != selected && s.Address == selected.Address))
                return null;
            return selected;
        }
    }
}
