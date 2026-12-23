using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using LanDesktop.Direct;

namespace LanDesktop.Controller
{
    internal sealed class DesktopIdentityChangedException : AuthenticationException
    {
        public DesktopIdentityChangedException(Exception cause) : base("设备身份或本次共享已变化。", cause) { }
    }

    // Remember only the identity authenticated in this window. A device can
    // have many successive shares, but a reconnect may not cross that boundary.
    internal sealed class DesktopReconnect
    {
        public const int WindowMs = DesktopProtocol.ReconnectWindowMs;
        public readonly string Network, Device;
        public readonly byte[] Hint;

        private DesktopReconnect(string network, X509Certificate certificate)
        {
            Network = network;
            Device = DesktopProtocol.DeviceId(certificate);
            Hint = DesktopProtocol.ReconnectHint(certificate);
        }

        public static DesktopReconnect Remember(string network, X509Certificate authenticated, bool invitation)
        {
            if (invitation || String.IsNullOrEmpty(network) || !DesktopProtocol.SupportsReconnect(authenticated))
                return null;
            return new DesktopReconnect(network, authenticated);
        }

        public bool Matches(X509Certificate candidate)
        {
            if (candidate == null || DesktopProtocol.DeviceId(candidate) != Device) return false;
            byte[] actual = DesktopProtocol.ReconnectHint(candidate);
            if (actual == null || actual.Length != Hint.Length) return false;
            for (int i = 0; i < actual.Length; i++) if (actual[i] != Hint[i]) return false;
            return true;
        }

        public static int DelayMs(int round) { return round <= 0 ? 0 : round == 1 ? 1000 : round == 2 ? 2000 : 5000; }
    }

    // Only this boundary depends on Windows routing and LAN broadcast. Tests
    // can drive the full TLS reader and reconnect loop with loopback sockets.
    internal class DesktopRoutes
    {
        public virtual List<DiscoveredHost> Find(DesktopReconnect identity)
        {
            LanSubnet local = TrustedNetwork.Resolve(identity.Network, NetworkSnapshot.Read());
            return local == null ? null : LanDiscovery.SearchReconnect(local, identity.Hint);
        }

        public virtual string Connect(TcpClient tcp, string address, DesktopReconnect identity)
        {
            uint target;
            NetworkSnapshot snapshot = NetworkSnapshot.Read();
            if (!Ipv4.TryParse(address, out target) || !snapshot.CanConnect(target))
                throw new IOException("被控端须位于本机直连私有网段内。");
            if (identity != null)
            {
                LanSubnet local = TrustedNetwork.Resolve(identity.Network, snapshot);
                if (local == null || !snapshot.CanConnectVia(target, local))
                    throw new IOException("原共享网络暂不可用。");
                tcp.Client.Bind(new IPEndPoint(new IPAddress(Ipv4.Bytes(local.Address)), 0));
            }
            IAsyncResult attempt = tcp.BeginConnect(new IPAddress(Ipv4.Bytes(target)), DesktopProtocol.Port, null, null);
            using (WaitHandle ready = attempt.AsyncWaitHandle)
            {
                if (!ready.WaitOne(identity == null ? 10000 : 2500))
                    throw new TimeoutException("连接超时，请检查被控端是否已开始共享，以及防火墙设置。");
            }
            tcp.EndConnect(attempt);
            uint source = Ipv4.Read(((IPEndPoint)tcp.Client.LocalEndPoint).Address);
            snapshot = NetworkSnapshot.Read();
            List<LanSubnet> matches = snapshot.Subnets.FindAll(s => s.Address == source && snapshot.CanConnectVia(target, s));
            string network = matches.Count == 1 ? TrustedNetwork.Read(matches[0]) : null;
            if (identity != null && (network != identity.Network ||
                TrustedNetwork.Resolve(network, snapshot) != matches[0]))
                throw new IOException("连接期间本机网络已变化。");
            return network;
        }
    }

    internal sealed partial class DesktopViewer
    {
        private DesktopReconnect recovery;
        private bool recovering, closing;
        private DateTime disconnectedAt;
        private readonly Stopwatch outage = new Stopwatch(), restored = new Stopwatch();

        private string RecoveryStatus(string state)
        {
            return state + "\r\n" + disconnectedAt.ToString("HH:mm:ss") + "  连接中断，原地址 " + address;
        }

        private void EndRecovery(string reason)
        {
            lock (gate)
            {
                if (!recovering) return;
                recovering = false;
                message = RecoveryStatus(reason);
            }
        }

        // Always switch on the UI thread, after the old reader has returned and
        // the replacement connection has passed both TLS pinning and SRP.
        private bool ResumeWindow(string target)
        {
            if (IsDisposed || Disposing) return false;
            RefreshStatus();
            surface.ClearInputState();
            surface.ShowFrame(null);
            lock (gate)
            {
                if (closing || !recovering || outage.ElapsedMilliseconds >= DesktopReconnect.WindowMs) return false;
                address = target;
                NewChannel();
                stopped = recovering = false;
                agentFailure = null;
                access = DesktopAccess.Single;
                sessionInfo = null;
                displayPosted = false;
                receivedFrames = decodedFrame = firstPointerFrame = 0;
                resetNotice.Reset();
                terminalNotice.Reset();
                restored.Restart();
                message = "已核对被控端，正在恢复桌面…";
            }
            Text = "Thixis · 正在恢复桌面 · " + address;
            statusRefresh.Start();
            return true;
        }

        // Keep one reader for the lifetime of this window. The code is never
        // saved by the controller. A failed first pairing is never retried.
        internal void Receive(DesktopRoutes routes)
        {
            string code = Interlocked.Exchange(ref pairing, null);
            try
            {
                Connect(routes, address, code, null);
                while (RetryPending())
                    Recover(routes, code);
            }
            catch (Exception ex)
            {
                EndRecovery("无法继续重连，请手动连接。" + ex.Message);
                StopSession("无法连接被控端。" + ex.Message);
            }
        }

        private void Connect(DesktopRoutes routes, string target, string code, DesktopReconnect expected)
        {
            using (TcpClient tcp = new TcpClient(AddressFamily.InterNetwork))
            {
                lock (gate)
                {
                    if (closing || (expected == null ? stopped : !recovering)) return;
                    client = tcp;
                }
                try
                {
                    tcp.NoDelay = true;
                    tcp.SendTimeout = 10000;
                    tcp.ReceiveTimeout = expected == null ? 15000 : 7000;
                    string network = routes.Connect(tcp, target, expected);
                    if (expected != null && (network != expected.Network || !RetryPending())) return;
                    ReceiveDesktop(tcp.GetStream(), code, timeout => tcp.ReceiveTimeout = timeout,
                        network, expected == null ? null : target);
                }
                finally { lock (gate) { if (client == tcp) client = null; } }
            }
        }

        private bool RetryPending()
        {
            lock (gate) return recovering && !closing;
        }

        private void Recover(DesktopRoutes routes, string code)
        {
            var previous = inputs;
            bool rejected = false;
            for (int round = 0; ; round++)
            {
                lock (gate)
                {
                    if (!recovering || closing) return;
                    int remaining = DesktopReconnect.WindowMs - (int)outage.ElapsedMilliseconds;
                    if (remaining <= 0) break;
                    int delay = Math.Min(remaining, DesktopReconnect.DelayMs(round));
                    if (delay > 0) Monitor.Wait(gate, delay);
                    if (!recovering || closing) return;
                    if (outage.ElapsedMilliseconds >= DesktopReconnect.WindowMs) break;
                    message = RecoveryStatus("正在原网络查找被控端，第 " + (round + 1) + " 次…");
                }
                List<DiscoveredHost> candidates;
                try { candidates = routes.Find(recovery); }
                catch (System.Net.NetworkInformation.NetworkInformationException) { continue; }
                catch (SocketException) { continue; }
                if (candidates == null)
                {
                    lock (gate) message = RecoveryStatus("等待原网络恢复，已暂停重连。");
                    continue;
                }
                // Try a matching discovery response first. If broadcast is
                // blocked, the old address may still work after a short outage.
                var targets = new List<string>();
                foreach (var host in candidates)
                {
                    if (targets.Count == 4) break;
                    if (!targets.Contains(host.Address)) targets.Add(host.Address);
                }
                if (!rejected && !targets.Contains(address)) targets.Add(address);
                foreach (string target in targets)
                {
                    if (!RetryPending() || outage.ElapsedMilliseconds >= DesktopReconnect.WindowMs) break;
                    try
                    {
                        Connect(routes, target, code, recovery);
                        // A successful connection runs here until the next loss.
                        // That loss gets its own deadline and backoff.
                        if (inputs != previous) return;
                    }
                    catch (DesktopIdentityChangedException)
                    {
                        if (target == address) rejected = true;
                        lock (gate) message = RecoveryStatus("设备身份或本次共享已变化，未恢复控制。");
                    }
                    // A transient TLS failure before seeing a certificate does
                    // not establish an identity change. Keep the address usable.
                    catch (AuthenticationException) { }
                    catch (IOException) { }
                    catch (SocketException) { }
                    catch (TimeoutException) { }
                    catch (System.Net.NetworkInformation.NetworkInformationException) { }
                    catch (ObjectDisposedException) { if (!RetryPending()) return; throw; }
                }
            }
            EndRecovery(rejected ? "设备身份或本次共享已变化，请手动重新连接。" :
                "两分钟内未能恢复。请检查网络和共享状态后手动连接。");
        }
    }
}
