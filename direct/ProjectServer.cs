using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using LanDesktop.Controller;

namespace LanDesktop.Direct
{
    // Independent of desktop capture, input and file transfer. An empty grant set
    // is valid when the desktop starts before the user has chosen any folders.
    internal sealed class ProjectServer : IDisposable
    {
        private sealed class GrantSet : IDisposable
        {
            public readonly string Code = ProjectProtocol.NewCode();
            public readonly ProjectFiles[] Projects;
            public readonly TagentSettings Settings;
            public readonly TagentHarness Harness;

            public GrantSet(IEnumerable<ProjectFiles> projects, TagentSettings settings)
            {
                var accepted = new List<ProjectFiles>();
                foreach (var project in projects)
                {
                    ProjectFiles.CheckGrant(accepted, project);
                    accepted.Add(project);
                }
                Projects = accepted.ToArray();
                Settings = settings == null ? new TagentSettings() : settings.Copy();
                if (Settings.Mode != TagentMode.Off)
                    Harness = new TagentHarness(new TagentModel(Settings), Settings.HighReasoning);
            }

            public void Dispose()
            {
                if (Harness != null) Harness.Dispose();
            }
        }

        private readonly LanSubnet local;
        private readonly string network;
        private volatile GrantSet grants;
        private readonly TcpListener listener;
        private readonly X509Certificate2 certificate;
        private readonly Mutex instance;
        private readonly object gate = new object();
        private readonly Dictionary<TcpClient, string> peers = new Dictionary<TcpClient, string>();
        private readonly HashSet<uint> pending = new HashSet<uint>();
        private readonly FailedAttempts failures = new FailedAttempts();
        private readonly Stopwatch age = Stopwatch.StartNew();
        public string Code { get { return grants.Code; } }
        public string TagentFailure
        {
            get
            {
                var current = grants.Harness;
                return current == null ? "" : current.Failure;
            }
        }
        public string TagentStatus
        {
            get
            {
                var current = grants.Harness;
                return current == null ? "已关闭" : current.Status;
            }
        }
        private volatile bool stopped;
        public bool Stopped { get { return stopped; } }

        public string[] Connections
        {
            get
            {
                lock (gate)
                {
                    var result = new List<string>();
                    foreach (string peer in peers.Values) if (peer != null) result.Add(peer);
                    return result.ToArray();
                }
            }
        }

        public ProjectServer(LanSubnet local, IEnumerable<ProjectFiles> projects, string requiredNetwork = null,
            TagentSettings settings = null)
        {
            this.local = local;
            network = TrustedNetwork.Read(local);
            if (requiredNetwork != null && network != requiredNetwork)
                throw new InvalidOperationException("无法核对项目共享网络。");
            bool first;
            instance = new Mutex(false, HostDesktop.SharePrefix + "ProjectShare", out first);
            try
            {
                if (!first) throw new InvalidOperationException("本机已有其他窗口在共享 Agent 项目。");
                grants = new GrantSet(projects, settings);
                certificate = DesktopProtocol.CreateCertificate();
                listener = new TcpListener(new IPAddress(Ipv4.Bytes(local.Address)), ProjectProtocol.Port);
                listener.ExclusiveAddressUse = true;
                listener.Start(8);
                new Thread(Listen) { IsBackground = true, Name = "Thixis project listener" }.Start();
            }
            catch
            {
                if (listener != null) listener.Stop();
                if (grants != null) grants.Dispose();
                if (certificate != null) certificate.Dispose();
                instance.Dispose();
                throw;
            }
        }

        // Replace the code and grants together. Even a peer still authenticating
        // against the previous code must never see the next list of folders.
        public void ReplaceProjects(IEnumerable<ProjectFiles> projects, TagentSettings settings = null)
        {
            GrantSet previous;
            lock (gate)
            {
                if (stopped) throw new InvalidOperationException("项目共享已停止。");
                previous = grants;
                var next = new GrantSet(projects, settings ?? previous.Settings);
                if (previous.Harness != null) previous.Harness.Revoke();
                grants = next;
                foreach (var peer in peers.Keys) peer.Close();
            }
            previous.Dispose();
        }

        private bool Authorized(uint address, GrantSet snapshot)
        {
            return HostDesktop.Available() && NetworkSnapshot.Read().CanConnectVia(address, local) &&
                (network == null || network == TrustedNetwork.Read(local)) &&
                !stopped && grants == snapshot;
        }

        private void Serve(TcpClient peer, uint address, GrantSet snapshot)
        {
            bool authenticated = false;
            try
            {
                if (!Authorized(address, snapshot)) return;
                peer.NoDelay = true;
                peer.ReceiveTimeout = peer.SendTimeout = 7000;
                using (var stream = ControlCode.OpenHost(peer.GetStream(), certificate, ProjectProtocol.Key(snapshot.Code)))
                {
                    string ip = Ipv4.Format(address);
                    lock (gate)
                    {
                        if (stopped || grants != snapshot) return;
                        authenticated = true;
                        pending.Remove(address);
                        peers[peer] = ip + "　正在选择";
                    }
                    peer.ReceiveTimeout = 30000;
                    using (var session = new ProjectSession(snapshot.Projects, snapshot.Harness))
                        session.Serve(stream, () => Authorized(address, snapshot), delegate(ProjectFiles selected)
                        {
                            lock (gate) peers[peer] = ip + "　" + selected.Name;
                        });
                }
            }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException || ex is AccessViolationException) throw;
                Debug.WriteLine("Project peer closed: " + ex.GetType().Name);
            }
            finally
            {
                peer.Close();
                lock (gate)
                {
                    if (!authenticated)
                    {
                        pending.Remove(address);
                        if (grants == snapshot) failures.Record(address, age.ElapsedMilliseconds);
                    }
                    peers.Remove(peer);
                    Monitor.PulseAll(gate);
                }
            }
        }

        private void Listen()
        {
            try
            {
                while (!stopped)
                {
                    TcpClient peer = listener.AcceptTcpClient();
                    uint address = Ipv4.Read(((IPEndPoint)peer.Client.RemoteEndPoint).Address);
                    lock (gate)
                    {
                        if (stopped || peers.Count >= 8 || !failures.CanTry(address, age.ElapsedMilliseconds) ||
                            !pending.Add(address)) { peer.Close(); continue; }
                        peers.Add(peer, null);
                        GrantSet snapshot = grants;
                        if (!ThreadPool.QueueUserWorkItem(delegate { Serve(peer, address, snapshot); }))
                        {
                            peers.Remove(peer);
                            pending.Remove(address);
                            peer.Close();
                        }
                    }
                }
            }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                Dispose();
                lock (gate) { while (peers.Count != 0) Monitor.Wait(gate); }
                certificate.Dispose();
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (stopped) return;
                stopped = true;
                if (grants.Harness != null) grants.Harness.Revoke();
                listener.Stop();
                foreach (var peer in peers.Keys) peer.Close();
                instance.Dispose();
            }
            grants.Dispose();
        }
    }
}
