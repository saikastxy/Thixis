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
    // Alternative to HostShare on the same port. No desktop capture, input,
    // terminal, or legacy transfer handlers are created for a project connection.
    internal sealed class ProjectServer : IDisposable
    {
        private readonly LanSubnet local;
        private readonly ProjectFiles[] grants;
        private readonly TcpListener listener;
        private readonly X509Certificate2 certificate;
        private readonly Mutex instance;
        private readonly object gate = new object();
        private readonly Dictionary<TcpClient, string> peers = new Dictionary<TcpClient, string>();
        private readonly HashSet<uint> pending = new HashSet<uint>();
        private readonly FailedAttempts failures = new FailedAttempts();
        private readonly Stopwatch age = Stopwatch.StartNew();
        public readonly string Code = ProjectProtocol.NewCode();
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

        public ProjectServer(LanSubnet local, ProjectFiles[] projects)
        {
            this.local = local;
            var accepted = new List<ProjectFiles>();
            foreach (var project in projects)
            {
                ProjectFiles.CheckGrant(accepted, project);
                accepted.Add(project);
            }
            if (accepted.Count == 0) throw new ArgumentException("请至少添加一个项目。");
            grants = accepted.ToArray();
            bool first;
            instance = new Mutex(false, @"Local\LanDesktop.ConsoleShare", out first);
            try
            {
                if (!first) throw new InvalidOperationException("请先停止本机正在运行的共享。");
                certificate = DesktopProtocol.CreateCertificate();
                listener = new TcpListener(new IPAddress(Ipv4.Bytes(local.Address)), DesktopProtocol.Port);
                listener.ExclusiveAddressUse = true;
                listener.Start(8);
                new Thread(Listen) { IsBackground = true, Name = "Thixis project listener" }.Start();
            }
            catch
            {
                if (listener != null) listener.Stop();
                if (certificate != null) certificate.Dispose();
                instance.Dispose();
                throw;
            }
        }

        private bool Authorized(uint address)
        {
            return !stopped && HostDesktop.Available() && NetworkSnapshot.Read().CanConnectVia(address, local);
        }

        private void Serve(TcpClient peer, uint address)
        {
            bool authenticated = false;
            try
            {
                if (!Authorized(address)) return;
                peer.NoDelay = true;
                peer.ReceiveTimeout = peer.SendTimeout = 7000;
                using (var stream = ControlCode.OpenHost(peer.GetStream(), certificate, ProjectProtocol.Key(Code)))
                {
                    string ip = Ipv4.Format(address);
                    lock (gate)
                    {
                        if (stopped) return;
                        authenticated = true;
                        pending.Remove(address);
                        peers[peer] = ip + "　正在选择";
                    }
                    peer.ReceiveTimeout = 30000;
                    new ProjectSession(grants).Serve(stream, () => Authorized(address), delegate(ProjectFiles selected)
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
                        failures.Record(address, age.ElapsedMilliseconds);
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
                        if (!ThreadPool.QueueUserWorkItem(delegate { Serve(peer, address); }))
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
                instance.Dispose();
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (stopped) return;
                stopped = true;
                listener.Stop();
                foreach (var peer in peers.Keys) peer.Close();
            }
        }
    }
}
