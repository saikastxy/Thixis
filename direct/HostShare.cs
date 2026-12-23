using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using LanDesktop.Controller;
using Microsoft.Win32.SafeHandles;

namespace LanDesktop.Direct
{
    // At most five failures per address and thirty across the selected LAN in a rolling minute.
    internal sealed class FailedAttempts
    {
        private readonly Queue<KeyValuePair<uint, long>> recent = new Queue<KeyValuePair<uint, long>>();

        public bool CanTry(uint address, long now, int pending = 0, int fromAddress = 0)
        {
            while (recent.Count > 0 && now - recent.Peek().Value >= 60000) recent.Dequeue();
            if (recent.Count + pending >= 30 || fromAddress >= 5) return false;
            int matches = fromAddress;
            foreach (KeyValuePair<uint, long> entry in recent)
                if (entry.Key == address && ++matches >= 5) return false;
            return true;
        }

        public void Record(uint address, long now)
        {
            if (CanTry(address, now)) recent.Enqueue(new KeyValuePair<uint, long>(address, now));
        }
    }

    // Only complete, independently decodable JPEGs are published. The writer
    // may also retain the last successfully written buffer for this viewer.
    internal sealed class CapturedFrame
    {
        public readonly MemoryStream Jpeg = new MemoryStream();
        public int Width, Height;
        public bool SeparatePointer;
    }

    internal enum DesktopOutput { Stopped, Frame, OpenTerminal, Performance, ControlStatus, Presence, Heartbeat }

    internal sealed class FrameDelivery
    {
        public int Pressure { get; private set; }
        private int slow, fast;
        private long lastSample;

        // Sample individual writes rather than averaging across viewers. Ignore
        // small patches and tolerate a single hitch. Upgrades require sustained
        // headroom so the capture size does not oscillate near a threshold.
        public void Observe(int bytes, long start, long end)
        {
            if (bytes < 32768) return;
            if (start - lastSample > Stopwatch.Frequency / 2) fast = slow = 0;
            lastSample = end;
            long duration = end - start;
            slow = duration > Stopwatch.Frequency / 60 ? slow + 1 : 0;
            fast = duration < Stopwatch.Frequency / 160 ? fast + 1 : 0;
            if (slow >= 2)
            {
                Pressure = Math.Min(3, Pressure + (duration > Stopwatch.Frequency / 20 ? 2 : 1));
                slow = 0;
            }
            else if (fast >= 36)
            {
                Pressure = Math.Max(0, Pressure - 1);
                fast = 0;
            }
        }
    }

    internal sealed class DesktopOutputQueue
    {
        private readonly object gate = new object();
        private CapturedFrame pending = new CapturedFrame();
        private PerformanceSample performance;
        private DesktopPresence presence;
        public DesktopPresence SendingPresence { get; private set; }
        private int status, revoked;
        public int SendingStatus { get; private set; }
        private bool ready, terminalRequested, heartbeat, stopped;

        public bool EnableHeartbeat()
        {
            lock (gate)
            {
                if (stopped || heartbeat) return false;
                heartbeat = true;
                Monitor.Pulse(gate);
                return true;
            }
        }

        // A slow client owns its own pending/sending buffers. Never wait for
        // its socket, or re-encode the same screen for every viewer.
        public void PublishCopy(CapturedFrame completed)
        {
            lock (gate)
            {
                if (stopped) return;
                pending.Width = completed.Width;
                pending.Height = completed.Height;
                pending.SeparatePointer = completed.SeparatePointer;
                pending.Jpeg.SetLength(0);
                completed.Jpeg.WriteTo(pending.Jpeg);
                ready = true;
                Monitor.Pulse(gate);
            }
        }

        // A brief handover must still revoke any borrowed services even if
        // control returns before the next socket write. Keep at most two events.
        public void UpdateControl(bool canControl, int count)
        {
            lock (gate)
            {
                if (stopped) return;
                if (!canControl) { revoked = count; status = 0; }
                else status = count;
                Monitor.Pulse(gate);
            }
        }

        public void UpdatePresence(DesktopPresence snapshot, int self)
        {
            lock (gate)
            {
                if (stopped) return;
                presence = new DesktopPresence(snapshot.Connected, snapshot.Manual, snapshot.Agents, self);
                Monitor.Pulse(gate);
            }
        }

        public void Publish(ref CapturedFrame completed)
        {
            lock (gate)
            {
                if (stopped) return;
                CapturedFrame reusable = pending;
                pending = completed;
                completed = reusable;
                ready = true;
                Monitor.Pulse(gate);
            }
        }

        public bool RequestTerminal()
        {
            lock (gate)
            {
                if (stopped) return false;
                terminalRequested = true;
                Monitor.Pulse(gate);
                return true;
            }
        }

        public void PublishPerformance(PerformanceSample sample)
        {
            lock (gate)
            {
                if (stopped) return;
                performance = sample;
                Monitor.Pulse(gate);
            }
        }

        public DesktopOutput Take(ref CapturedFrame sending, out PerformanceSample sample)
        {
            lock (gate)
            {
                sample = null;
                bool idle = false;
                while (!ready && !terminalRequested && performance == null && presence == null &&
                    status == 0 && revoked == 0 && !stopped)
                {
                    // Give a concurrent stop or real output priority over the timeout.
                    if (idle) return DesktopOutput.Heartbeat;
                    idle = !Monitor.Wait(gate, heartbeat ? DesktopProtocol.HeartbeatMs : Timeout.Infinite);
                }
                if (stopped) return DesktopOutput.Stopped;
                if (revoked != 0 || status != 0)
                {
                    SendingStatus = revoked != 0 ? -revoked : status;
                    if (revoked != 0) revoked = 0;
                    else status = 0;
                    return DesktopOutput.ControlStatus;
                }
                if (terminalRequested)
                {
                    terminalRequested = false;
                    return DesktopOutput.OpenTerminal;
                }
                if (presence != null)
                {
                    SendingPresence = presence;
                    presence = null;
                    return DesktopOutput.Presence;
                }
                if (performance != null)
                {
                    sample = performance;
                    performance = null;
                    return DesktopOutput.Performance;
                }
                CapturedFrame reusable = sending;
                sending = pending;
                pending = reusable;
                ready = false;
                return DesktopOutput.Frame;
            }
        }

        public void Stop()
        {
            lock (gate) { stopped = true; Monitor.PulseAll(gate); }
        }
    }

    internal sealed class FrameClock : IDisposable
    {
        public const int TargetFramesPerSecond = 90;
        private static readonly long Interval = (Stopwatch.Frequency + TargetFramesPerSecond / 2) / TargetFramesPerSecond;
        private readonly SafeWaitHandle timer;
        private long deadline, activeUntil;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern SafeWaitHandle CreateWaitableTimerEx(IntPtr attributes, string name, uint flags, uint access);
        [DllImport("kernel32.dll")]
        private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period,
            IntPtr callback, IntPtr argument, bool resume);
        [DllImport("kernel32.dll")]
        private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);

        public FrameClock()
        {
            // CREATE_WAITABLE_TIMER_HIGH_RESOLUTION on Windows 10 1803+. Older Windows
            // versions return an invalid handle and use the ordinary scheduler below.
            timer = CreateWaitableTimerEx(IntPtr.Zero, null, 2, 0x00100002); // SYNCHRONIZE | TIMER_MODIFY_STATE
            deadline = Stopwatch.GetTimestamp();
        }

        public void WaitNext(bool changed)
        {
            long now = Stopwatch.GetTimestamp();
            // Preserve the original cadence across small timing variations. Rebase after a stall.
            if (changed) activeUntil = now + Stopwatch.Frequency / 4;
            deadline = Math.Max(deadline + (now < activeUntil ? Interval : Stopwatch.Frequency / 60), now);
            long remaining = deadline - now;
            if (remaining <= 0) return;
            long due = -Math.Max(1, remaining * TimeSpan.TicksPerSecond / Stopwatch.Frequency);
            if (!timer.IsInvalid && SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false) &&
                WaitForSingleObject(timer, 100) == 0) return;
            remaining = deadline - Stopwatch.GetTimestamp();
            if (remaining > 0) Thread.Sleep((int)Math.Ceiling(remaining * 1000.0 / Stopwatch.Frequency));
        }

        public void Dispose() { timer.Dispose(); }
    }

    // Visual activity has a longer lifetime than the 200 ms input priority
    // interval. It must never grant, prolong or transfer input ownership.
    internal sealed class DesktopActivity
    {
        private long manualUntil, agentUntil;
        // Unlike Peer.Held, this only tracks accepted downs and is cleared
        // when the Host releases keys on interruption or a private dialog.
        private readonly Dictionary<int, bool> downs = new Dictionary<int, bool>();

        public void Observe(long now, bool agent, int down = 0)
        {
            if (down != 0) downs[down] = agent;
            if (agent) agentUntil = now + 8000;
            else manualUntil = now + 3000;
        }

        public bool Release(int code) { return downs.Remove(code); }
        public void ReleaseAll() { downs.Clear(); }
        public bool Agent(long now) { return now < agentUntil || downs.ContainsValue(true); }
        public bool Manual(long now) { return now < manualUntil || downs.ContainsValue(false); }
    }

    internal sealed class HostShare
    {
        // The priority grant covers files, clipboard and legacy terminals.
        // New terminals have a separate grant for the lifetime of each desktop.
        private sealed class ControlGrant : IDisposable
        {
            public IDisposable Terminal, Clipboard;

            public void Dispose()
            {
                if (Terminal != null) Terminal.Dispose();
                if (Clipboard != null) Clipboard.Dispose();
            }
        }

        private sealed class Peer
        {
            public readonly TcpClient Client;
            public readonly HostInput Input = new HostInput();
            public readonly DesktopOutputQueue Output = new DesktopOutputQueue();
            public volatile bool TerminalShortcutEnabled;
            public readonly Stopwatch Age = Stopwatch.StartNew();
            public volatile bool Authenticated;
            public string Address;
            public int Slot;
            public bool PresenceEnabled;
            public readonly DesktopActivity Activity = new DesktopActivity();
            public uint? Authenticating;
            public bool ControlStatusEnabled, SeparatePointer;
            public FileTransfer Files;
            public volatile ControlGrant Grant, TerminalGrant;
            // Physical downs reported by this viewer, including interrupted or
            // suppressed gestures. HostInput separately tracks injected downs.
            public readonly HashSet<int> Held = new HashSet<int>();
            public long ActiveUntil;
            public int Viewport;
            public readonly FrameDelivery Delivery = new FrameDelivery();
            public volatile bool FrameDelta;
            public Peer LastSource;
            private int closed;
            private HostPerformance sampler;
            private Task sampling;
            private long lastPoll = -1000;

            public Peer(TcpClient client) { Client = client; }
            public bool Closed { get { return Interlocked.CompareExchange(ref closed, 0, 0) != 0; } }

            // Only the authenticated reader calls this. Never block input on an
            // adapter lookup, queue multiple samplers, or write TLS from the worker.
            public void RequestPerformance(int requestId, uint localAddress)
            {
                long now = Age.ElapsedMilliseconds;
                if (now - lastPoll < 1000 || (sampling != null && !sampling.IsCompleted)) return;
                bool reset = now - lastPoll > 6000;
                lastPoll = now;
                sampling = Task.Run(delegate {
                    if (Closed) return;
                    if (sampler == null || reset)
                    {
                        if (sampler != null) sampler.Dispose();
                        sampler = new HostPerformance(new IPAddress(Ipv4.Bytes(localAddress)));
                    }
                    PerformanceSample sample = sampler.Sample();
                    sample.RequestId = requestId;
                    Output.PublishPerformance(sample);
                });
            }

            public void StopPerformance()
            {
                // The reader has exited. Release PDH after any in-flight query,
                // without delaying input release or the next desktop connection.
                if (sampling != null) sampling.ContinueWith(delegate(Task finished) {
                    if (sampler != null) sampler.Dispose();
                });
            }

            public void Close()
            {
                if (Interlocked.Exchange(ref closed, 1) != 0) return;
                Output.Stop();
                Input.Close();
                try { Client.Client.Shutdown(SocketShutdown.Both); }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
                finally { Client.Close(); }
            }
        }

        private readonly HostWindow window;
        // Only the accept thread changes local, and only after every peer of
        // the previous binding has finished releasing its input and services.
        private LanSubnet local;
        private readonly string trustedNetwork;
        private readonly Mutex instance;
        private TcpListener listener;
        private IDisposable discovery;
        private long suspendedAt, discoveryRetryAt;
        private readonly X509Certificate2 certificate;
        private readonly string controlCode;
        public readonly string Invitation;
        public bool Discoverable { get { lock (gate) return discovery != null; } }
        private bool Active { get { return !stopped && listener != null; } } // caller holds gate

        public bool TryGetBinding(out LanSubnet current)
        {
            lock (gate)
            {
                current = listener == null ? null : local;
                return !stopped && trustedNetwork != null;
            }
        }

        public string ProjectNetwork(LanSubnet address)
        {
            lock (gate) return Active && local == address ? trustedNetwork : null;
        }

        private readonly object gate = new object();
        private readonly Stopwatch lifetime = Stopwatch.StartNew();
        private readonly FailedAttempts failures = new FailedAttempts();
        // Pending handshakes count towards the socket limit but never affect
        // who controls the desktop. Only approved sessions enter join order.
        private readonly List<Peer> peers = new List<Peer>();
        private readonly List<Peer> viewers = new List<Peer>();
        private DesktopPresence presence = new DesktopPresence(0, 0, 0, 0, new string[DesktopProtocol.MaxViewers]);
        internal const int InputQuietMilliseconds = 200;
        private Peer priorityPeer, inputPeer;
        private TimeSpan consentDeadline;
        private bool waiting, approved, stopped, localDialogOpen;
        private string stopReason;

        public HostShare(HostWindow owner, LanSubnet address, string reusableCode)
        {
            window = owner;
            controlCode = reusableCode == null ? null : ControlCode.Validate(reusableCode);
            trustedNetwork = controlCode == null ? null : TrustedNetwork.Read(address);
            bool first;
            instance = new Mutex(false, HostDesktop.SharePrefix + "ConsoleShare", out first);
            if (!first)
            {
                instance.Dispose();
                throw new InvalidOperationException("本机会话已有桌面共享窗口。请先在该窗口停止桌面共享。");
            }
            try
            {
                certificate = controlCode == null ? DesktopProtocol.CreateCertificate() :
                    DesktopDeviceIdentity.CreateCertificate(trustedNetwork != null);
                if (controlCode == null) Invitation = DesktopProtocol.PairingCode(certificate);
                Bind(address);
            }
            catch
            {
                Unbind();
                if (certificate != null) certificate.Dispose();
                instance.Dispose();
                throw;
            }
        }

        private void Bind(LanSubnet address)
        {
            var socket = new TcpListener(new IPAddress(Ipv4.Bytes(address.Address)), DesktopProtocol.Port);
            try
            {
                socket.ExclusiveAddressUse = true;
                socket.Start(DesktopProtocol.MaxViewers);
            }
            catch { socket.Stop(); throw; }
            local = address;
            listener = socket;
            if (controlCode != null) StartDiscovery();
        }

        private void StartDiscovery()
        {
            // An unavailable UDP port must not prevent a manual TCP connection.
            try { discovery = LanDiscovery.Listen(local, DiscoveryMode.CurrentDesktop, DesktopProtocol.ReconnectHint(certificate)); }
            catch (SocketException) { discoveryRetryAt = lifetime.ElapsedMilliseconds + 10000; }
        }

        private void Unbind()
        {
            if (listener != null) listener.Stop();
            if (discovery != null) discovery.Dispose();
            listener = null;
            discovery = null;
        }

        private void SuspendNetwork()
        {
            Peer[] closing;
            lock (gate)
            {
                if (!Active) return;
                suspendedAt = lifetime.ElapsedMilliseconds;
                Unbind();
                closing = peers.ToArray();
            }
            foreach (Peer peer in closing) peer.Close();
        }

        private void CheckNetwork()
        {
            bool active;
            lock (gate)
            {
                if (stopped) return;
                active = Active;
            }
            if (active)
            {
                if (TrustedNetwork.Read(local) != trustedNetwork) { SuspendNetwork(); return; }
                lock (gate)
                    if (Active && discovery == null && lifetime.ElapsedMilliseconds >= discoveryRetryAt)
                        StartDiscovery();
                return;
            }
            if (lifetime.ElapsedMilliseconds - suspendedAt >= DesktopProtocol.ReconnectWindowMs)
            {
                Stop("两分钟内未能恢复原网络，共享已停止。请核对网络后手动开始共享。");
                return;
            }
            LanSubnet next;
            try { next = TrustedNetwork.Resolve(trustedNetwork, NetworkSnapshot.Read()); }
            catch (System.Net.NetworkInformation.NetworkInformationException) { return; }
            if (next == null) return;
            if (!HostDesktop.Available()) { Stop("本地桌面已切换，共享已停止。"); return; }
            lock (gate)
            {
                if (stopped || peers.Count != 0 ||
                    lifetime.ElapsedMilliseconds - suspendedAt >= DesktopProtocol.ReconnectWindowMs) return;
                // Keep the same certificate, attempt budget and exclusive
                // instance reservation. Manual Stop permanently ends this loop.
                try { Bind(next); }
                catch (SocketException) { Unbind(); }
            }
        }

        public void Start()
        {
            Thread worker = new Thread(Run) { IsBackground = true };
            try { worker.Start(); }
            catch
            {
                Stop("未能启动共享线程。");
                certificate.Dispose();
                instance.Dispose();
                throw;
            }
        }

        public void CheckLocalState()
        {
            if (!HostDesktop.Available()) { Stop("本地桌面已切换，共享已停止。"); return; }
            bool expired;
            lock (gate)
            {
                if (stopped) return;
                expired = controlCode == null && !approved && lifetime.Elapsed >= TimeSpan.FromMinutes(5);
                foreach (Peer peer in peers)
                    if (!peer.Authenticated && peer.Age.ElapsedMilliseconds >= 15000) peer.Close();
            }
            if (expired) Stop("配对码已过期，可重新开始共享。");
        }

        public bool Answer(bool allow)
        {
            lock (gate)
            {
                if (!waiting || stopped) return false;
                approved = allow && lifetime.Elapsed < consentDeadline;
                waiting = false;
                Monitor.PulseAll(gate);
                return approved;
            }
        }

        // A one-time invitation never gets control of private dialogs. A control
        // code authenticates the whole desktop, including Thixis's own windows.
        public void SetLocalDialogOpen(bool value)
        {
            lock (gate)
            {
                localDialogOpen = value && controlCode == null;
                if (inputPeer != null)
                {
                    inputPeer.Input.SetPaused(localDialogOpen);
                    if (localDialogOpen) inputPeer.Activity.ReleaseAll();
                }
            }
        }

        // The Host samples this from the UI timer. A static room does not
        // allocate snapshots or produce background traffic between changes.
        public DesktopPresence PollPresence()
        {
            lock (gate) return PollPresenceLocked();
        }

        private DesktopPresence PollPresenceLocked()
        {
            long now = lifetime.ElapsedMilliseconds;
            int connected = 0, manual = 0, agents = 0;
            if (Active)
                foreach (Peer peer in viewers)
                {
                    if (peer.Closed) continue;
                    int bit = 1 << peer.Slot;
                    connected |= bit;
                    if (peer.Activity.Manual(now)) manual |= bit;
                    if (peer.Activity.Agent(now)) agents |= bit;
                }
            if (connected == presence.Connected && manual == presence.Manual && agents == presence.Agents)
                return presence;
            var addresses = new string[DesktopProtocol.MaxViewers];
            foreach (Peer peer in viewers)
                if ((connected & (1 << peer.Slot)) != 0) addresses[peer.Slot] = peer.Address;
            presence = new DesktopPresence(connected, manual, agents, 0, addresses);
            foreach (Peer peer in viewers)
                if (peer.PresenceEnabled && (connected & (1 << peer.Slot)) != 0)
                    peer.Output.UpdatePresence(presence, 1 << peer.Slot);
            return presence;
        }

        // Caller holds gate. A queued click or a modal dialog can outlive its viewer.
        private bool IsCurrentInputLocked(IntPtr inputTag)
        {
            return Active && !localDialogOpen && inputPeer != null && !inputPeer.Closed && inputPeer.Authenticated &&
                (controlCode != null || approved) && inputPeer.Input.MessageTag == inputTag;
        }

        public bool IsCurrentInput(IntPtr inputTag)
        {
            lock (gate) return IsCurrentInputLocked(inputTag);
        }

        public bool IsTrustedInput(IntPtr inputTag)
        {
            lock (gate) return controlCode != null && IsCurrentInputLocked(inputTag);
        }

        public bool IsServiceOwner(IntPtr tag)
        {
            lock (gate) return Active && controlCode != null && priorityPeer != null &&
                !priorityPeer.Closed && priorityPeer.Input.MessageTag == tag;
        }

        public bool RequestViewerTerminal(IntPtr inputTag)
        {
            lock (gate)
            {
                return IsCurrentInputLocked(inputTag) &&
                    inputPeer.TerminalShortcutEnabled && inputPeer.Output.RequestTerminal();
            }
        }

        // All readers serialize the decision and injection under gate. A new
        // connection alone never interrupts a drag or a keyboard shortcut.
        private void RouteInput(Peer peer, DesktopInput input, bool agent)
        {
            lock (gate)
            {
                if (!Active || peer.Closed || !viewers.Contains(peer)) return;
                if (input.Kind == InputKind.ReleaseAll)
                {
                    peer.Held.Clear();
                    peer.Activity.ReleaseAll();
                    peer.ActiveUntil = 0;
                    if (peer == inputPeer) peer.Input.Apply(input);
                    return;
                }

                long now = lifetime.ElapsedMilliseconds;
                // Button numbers overlap virtual key codes on the wire.
                int code = input.Kind == InputKind.ButtonDown || input.Kind == InputKind.ButtonUp
                    ? -input.Value : input.Value;
                if (input.Kind == InputKind.KeyUp || input.Kind == InputKind.ButtonUp)
                {
                    // A late release must not reclaim the pointer or release
                    // a key held by the person who interrupted this gesture.
                    bool held = peer.Held.Remove(code);
                    bool accepted = peer.Activity.Release(code);
                    if (peer != inputPeer) return;
                    if (held) peer.ActiveUntil = now + InputQuietMilliseconds;
                    peer.Input.Apply(input);
                    if (accepted && !localDialogOpen) peer.Activity.Observe(now, agent);
                    return;
                }

                bool down = input.Kind == InputKind.KeyDown || input.Kind == InputKind.ButtonDown;
                if (inputPeer != peer)
                {
                    bool higherActive = inputPeer != null && !inputPeer.Closed &&
                        (inputPeer.Held.Count != 0 || now < inputPeer.ActiveUntil) &&
                        viewers.IndexOf(inputPeer) > viewers.IndexOf(peer);
                    // Discard the entire interrupted chord or drag, including
                    // auto-repeat, until its keys/buttons have been released.
                    if (higherActive || peer.Held.Count != 0)
                    {
                        if (down) peer.Held.Add(code);
                        return;
                    }
                    if (inputPeer != null)
                    {
                        inputPeer.Input.SetPaused(true);
                        inputPeer.Activity.ReleaseAll();
                    }
                    inputPeer = peer;
                    peer.Input.SetPaused(localDialogOpen);
                }
                if (down && !localDialogOpen) peer.Held.Add(code);
                peer.ActiveUntil = now + InputQuietMilliseconds;
                peer.Input.Apply(input);
                if (!localDialogOpen) peer.Activity.Observe(now, agent, down ? code : 0);
            }
        }

        // Service priority follows successful admission order, not input turns.
        private ControlGrant UpdatePriority()
        {
            Peer next = !Active || viewers.Count == 0 ? null : viewers[viewers.Count - 1];
            ControlGrant withdrawn = null;
            bool changed = priorityPeer != next;
            if (changed)
            {
                if (priorityPeer != null)
                {
                    withdrawn = priorityPeer.Grant;
                    priorityPeer.Grant = null;
                }
                priorityPeer = next;
                if (next != null) next.Grant = new ControlGrant();
            }
            if (!Active) return withdrawn;
            if (next != null)
            {
                window.ShowConnected(this, next.Address, viewers.Count, changed, next.Files);
                foreach (Peer viewer in viewers)
                    if (viewer.ControlStatusEnabled)
                        viewer.Output.UpdateControl(viewer == next, viewers.Count);
            }
            PollPresenceLocked();
            return withdrawn;
        }

        private void Leave(Peer peer)
        {
            ControlGrant withdrawn, terminal;
            lock (gate)
            {
                if (!viewers.Remove(peer)) return;
                terminal = peer.TerminalGrant;
                peer.TerminalGrant = null;
                if (inputPeer == peer)
                {
                    peer.Input.SetPaused(true);
                    inputPeer = null;
                }
                withdrawn = UpdatePriority();
            }
            if (terminal != null) terminal.Dispose();
            if (withdrawn != null) withdrawn.Dispose();
            lock (gate)
                if (Active && priorityPeer == null && controlCode != null) window.ShowWaiting(this);
        }

        public void Stop(string reason)
        {
            Peer[] closing;
            lock (gate)
            {
                if (stopped) return;
                stopped = true;
                stopReason = reason;
                Unbind();
                closing = peers.ToArray();
                Monitor.PulseAll(gate);
            }
            foreach (Peer peer in closing) peer.Close();
        }

        private bool RequestConsent(string address)
        {
            lock (gate)
            {
                if (stopped || lifetime.Elapsed >= TimeSpan.FromMinutes(5)) return false;
                waiting = true;
                consentDeadline = lifetime.Elapsed + TimeSpan.FromSeconds(30);
                if (consentDeadline > TimeSpan.FromMinutes(5)) consentDeadline = TimeSpan.FromMinutes(5);
                window.ShowRequest(this, address);
                while (waiting && !stopped)
                {
                    TimeSpan left = consentDeadline - lifetime.Elapsed;
                    if (left <= TimeSpan.Zero) break;
                    Monitor.Wait(gate, left);
                }
                waiting = false;
                return approved && !stopped;
            }
        }

        private void VerifyPeer(uint address)
        {
            HostDesktop.RequireAvailable();
            if (!NetworkSnapshot.Read().CanConnectVia(address, local))
            {
                if (trustedNetwork == null) Stop("直连网段或路由已更改，共享已停止。");
                throw new InvalidOperationException("直连网段或路由已更改。");
            }
        }

        public int TerminalCount
        {
            get
            {
                lock (gate)
                {
                    int count = 0;
                    foreach (Peer peer in viewers)
                        if (HasTerminal(peer)) count++;
                    return count;
                }
            }
        }

        // Caller holds gate. Legacy and per-desktop credentials are mutually
        // exclusive even when the same peer sends both kinds of request.
        private static bool HasTerminal(Peer peer)
        {
            return (peer.TerminalGrant != null && peer.TerminalGrant.Terminal != null) ||
                (peer.Grant != null && peer.Grant.Terminal != null);
        }

        private void TerminalExited(Peer peer, ControlGrant grant, IDisposable service, SslStream tls, object writeGate)
        {
            try
            {
                // Order invalidation after Ready and before any replacement
                // credential. A delayed exit from an old listener is harmless.
                lock (writeGate)
                {
                    bool notify;
                    lock (gate)
                    {
                        notify = grant == peer.TerminalGrant;
                        if (stopped || peer.Closed || (!notify && grant != peer.Grant) || grant.Terminal != service) return;
                        grant.Terminal = null;
                    }
                    service.Dispose();
                    window.RefreshTerminals(this);
                    if (notify) DesktopProtocol.WriteTag(tls, DesktopProtocol.TerminalEnded);
                }
            }
            catch (Exception) { peer.Close(); }
        }

        private void AttachedService(Peer peer, uint address, SslStream tls, object writeGate, int tag)
        {
            if (controlCode == null) throw new InvalidDataException("临时邀请不能启动关联服务。");
            bool clip = tag == DesktopProtocol.StartClipboard || tag == DesktopProtocol.StopClipboard;
            bool stop = tag == DesktopProtocol.StopAgentTerminal || tag == DesktopProtocol.StopClipboard;
            ControlGrant grant;
            IDisposable service = null;
            lock (gate)
            {
                bool personal = tag == DesktopProtocol.StartSharedTerminal ||
                    (tag == DesktopProtocol.StopAgentTerminal && peer.TerminalGrant != null && peer.TerminalGrant.Terminal != null);
                grant = !Active || peer.Closed ? null : (personal ? peer.TerminalGrant : peer.Grant);
                if (grant != null)
                {
                    if (stop)
                    {
                        service = clip ? grant.Clipboard : grant.Terminal;
                        if (clip) grant.Clipboard = null;
                        else grant.Terminal = null;
                    }
                    else if (clip ? grant.Clipboard != null : HasTerminal(peer)) grant = null;
                }
            }
            if (stop)
            {
                if (service != null)
                {
                    service.Dispose();
                    if (!clip) window.RefreshTerminals(this);
                }
                return;
            }
            byte[] key = new byte[DesktopProtocol.TerminalKeyBytes];
            try
            {
                bool ready = false;
                Task exited = null;
                if (grant != null)
                {
                    VerifyPeer(address);
                    using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create()) rng.GetBytes(key);
                    service = window.StartAttachedService(this, local.Address, address, Convert.ToBase64String(key), clip,
                        peer.Input.MessageTag, out exited);
                    lock (gate)
                    {
                        ready = Active && !peer.Closed && service != null &&
                            (grant == peer.Grant || grant == peer.TerminalGrant);
                        if (ready)
                        {
                            if (clip) grant.Clipboard = service;
                            else grant.Terminal = service;
                        }
                    }
                    if (!ready && service != null) service.Dispose();
                    if (ready && !clip) window.RefreshTerminals(this);
                }
                lock (writeGate)
                {
                    ready = ready && (grant == peer.Grant || grant == peer.TerminalGrant);
                    tls.WriteByte(clip ? DesktopProtocol.ClipboardReady : DesktopProtocol.TerminalReady);
                    tls.WriteByte(ready ? (byte)key.Length : (byte)0);
                    if (ready) tls.Write(key, 0, key.Length);
                    tls.Flush();
                }
                if (ready && exited != null)
                    exited.ContinueWith(_ => TerminalExited(peer, grant, service, tls, writeGate), TaskScheduler.Default);
            }
            finally { Array.Clear(key, 0, key.Length); }
        }

        // Viewers with the same viewport, link tier and cursor mode share one producer.
        // A new subscriber needs a full image even when the desktop is idle.
        private static bool SameView(Peer a, Peer b)
        {
            return !a.Closed && a.Viewport == b.Viewport && a.SeparatePointer == b.SeparatePointer &&
                a.Delivery.Pressure == b.Delivery.Pressure;
        }

        private bool IsProducer(Peer viewer)
        {
            foreach (Peer peer in viewers)
                if (SameView(peer, viewer)) return peer == viewer;
            return false;
        }

        private bool CaptureGroup(Peer producer, DesktopCapture capture, ref CapturedFrame frame)
        {
            int viewport, pressure;
            lock (gate)
            {
                if (stopped || !IsProducer(producer)) return false;
                viewport = producer.Viewport;
                pressure = producer.Delivery.Pressure;
                frame.SeparatePointer = producer.SeparatePointer;
                foreach (Peer viewer in viewers)
                {
                    if (!SameView(viewer, producer)) continue;
                    if (viewer.LastSource != producer) capture.RequestFrame();
                }
            }
            if (!capture.Capture(frame.Jpeg, new Size(viewport >> 16, viewport & 65535),
                out frame.Width, out frame.Height, window.TransferWindowHandle, pressure, frame.SeparatePointer)) return false;
            lock (gate)
            {
                if (stopped || viewport != producer.Viewport || frame.SeparatePointer != producer.SeparatePointer ||
                    !IsProducer(producer)) return false;
                foreach (Peer viewer in viewers)
                {
                    if (!SameView(viewer, producer)) continue;
                    viewer.LastSource = producer;
                    if (viewer != producer) viewer.Output.PublishCopy(frame);
                }
                producer.Output.Publish(ref frame);
            }
            return true;
        }

        // A slow screen blit or JPEG encode must not stall cursor sampling. There is
        // no backlog: after a blocked TLS write we sample the current position again.
        private void StreamPointer(SslStream tls, Peer peer, object writeGate)
        {
            try
            {
                using (DesktopCapture capture = new DesktopCapture())
                using (FrameClock clock = new FrameClock())
                {
                    DesktopPointer sent = null;
                    while (!peer.Closed)
                    {
                        DesktopPointer pointer = capture.SamplePointer(window.TransferWindowHandle);
                        bool changed = !pointer.Matches(sent);
                        if (changed)
                        {
                            lock (writeGate)
                            {
                                if (peer.Closed) break;
                                HostDesktop.RequireAvailable();
                                DesktopProtocol.WritePointer(tls, pointer, sent);
                                sent = pointer;
                            }
                        }
                        clock.WaitNext(changed);
                    }
                }
            }
            catch (InvalidOperationException ex) { if (!peer.Closed && !HostDesktop.Available()) Stop(ex.Message); }
            catch (Exception) { }
            finally { peer.Close(); }
        }

        private void StreamDesktop(SslStream tls, Peer peer, uint address)
        {
            object writeGate = new object();
            FileTransfer files = null;
            Thread pointerSender = null;
            Thread writer = new Thread(delegate()
            {
                CapturedFrame frame = new CapturedFrame(), previous = null;
                try
                {
                    DesktopOutput next;
                    PerformanceSample sample;
                    while ((next = peer.Output.Take(ref frame, out sample)) != DesktopOutput.Stopped)
                        lock (writeGate)
                        {
                            if (peer.Closed) break;
                            HostDesktop.RequireAvailable();
                            if (next == DesktopOutput.ControlStatus)
                            {
                                int status = peer.Output.SendingStatus;
                                DesktopProtocol.WriteControlStatus(tls, status > 0, Math.Abs(status));
                            }
                            else if (next == DesktopOutput.OpenTerminal)
                                DesktopProtocol.WriteTag(tls, DesktopProtocol.OpenViewerTerminal);
                            else if (next == DesktopOutput.Presence)
                                DesktopProtocol.WritePresence(tls, peer.Output.SendingPresence);
                            else if (next == DesktopOutput.Heartbeat)
                                DesktopProtocol.WriteTag(tls, DesktopProtocol.Heartbeat);
                            else if (next == DesktopOutput.Performance)
                                DesktopProtocol.WritePerformance(tls, sample);
                            else
                            {
                                long start = Stopwatch.GetTimestamp();
                                bool reuse = previous != null && previous.Width == frame.Width && previous.Height == frame.Height;
                                int bytes = DesktopProtocol.WriteFrame(tls, frame.Width, frame.Height,
                                    frame.Jpeg.GetBuffer(), checked((int)frame.Jpeg.Length),
                                    reuse ? previous.Jpeg.GetBuffer() : null, reuse ? (int)previous.Jpeg.Length : 0);
                                long end = Stopwatch.GetTimestamp();
                                lock (gate) peer.Delivery.Observe(bytes, start, end);
                                // Wait for an actually delivered clean frame. The queue
                                // can replace any number of captures during negotiation.
                                if (frame.SeparatePointer && pointerSender == null)
                                {
                                    var sender = new Thread(delegate() { StreamPointer(tls, peer, writeGate); })
                                        { IsBackground = true, Name = "LanDesktop pointer sender" };
                                    sender.Start();
                                    pointerSender = sender;
                                }
                                if (peer.FrameDelta)
                                {
                                    CapturedFrame spare = previous ?? new CapturedFrame();
                                    previous = frame;
                                    frame = spare;
                                }
                            }
                        }
                }
                catch (InvalidOperationException ex) { if (!peer.Closed && !HostDesktop.Available()) Stop(ex.Message); }
                catch (Exception) { }
                finally { peer.Close(); }
            }) { IsBackground = true, Name = "LanDesktop frame sender" };
            Thread reader = new Thread(delegate()
            {
                try
                {
                    bool heartbeat = false;
                    while (!peer.Closed)
                    {
                        int tag = DesktopProtocol.ReadTag(tls);
                        if (heartbeat && tag == DesktopProtocol.Heartbeat) continue;
                        if (tag == DesktopProtocol.EnableControlStatus && controlCode != null && !peer.ControlStatusEnabled)
                        {
                            lock (gate)
                            {
                                if (peer.Closed) break;
                                peer.ControlStatusEnabled = true;
                                peer.Output.UpdateControl(priorityPeer == peer, viewers.Count);
                            }
                        }
                        else if (tag == DesktopProtocol.EnableHeartbeat)
                        {
                            if (controlCode == null || !DesktopProtocol.SupportsReconnect(certificate) ||
                                !peer.Output.EnableHeartbeat()) break;
                            heartbeat = true;
                            peer.Client.ReceiveTimeout = DesktopProtocol.HeartbeatTimeoutMs;
                        }
                        else if (tag == DesktopProtocol.EnablePresence)
                        {
                            lock (gate)
                            {
                                if (stopped || peer.Closed || peer.PresenceEnabled) break;
                                DesktopPresence snapshot = PollPresenceLocked();
                                peer.PresenceEnabled = true;
                                peer.Output.UpdatePresence(snapshot, 1 << peer.Slot);
                            }
                        }
                        else if (tag == DesktopProtocol.AgentActivity || tag == DesktopProtocol.AgentInput)
                        {
                            if (!peer.PresenceEnabled) break;
                            if (tag == DesktopProtocol.AgentInput)
                            {
                                DesktopInput action = DesktopProtocol.ReadInput(tls);
                                if (action.Kind >= InputKind.ReleaseAll) break;
                                RouteInput(peer, action, true);
                            }
                            else
                            {
                                // A screenshot is activity, never a bid for input.
                                lock (gate) peer.Activity.Observe(lifetime.ElapsedMilliseconds, true);
                            }
                        }
                        else if (tag == DesktopProtocol.EnablePointer)
                        {
                            lock (gate) peer.SeparatePointer = true;
                        }
                        else if (tag == DesktopProtocol.EnableFrameDelta)
                            peer.FrameDelta = true;
                        else if (tag == DesktopProtocol.EnableTerminalShortcut)
                            peer.TerminalShortcutEnabled = true;
                        else if (tag == DesktopProtocol.StartAgentTerminal || tag == DesktopProtocol.StartSharedTerminal ||
                            tag == DesktopProtocol.StopAgentTerminal ||
                            tag == DesktopProtocol.StartClipboard || tag == DesktopProtocol.StopClipboard)
                        {
                            AttachedService(peer, address, tls, writeGate, tag);
                        }
                        else if (tag == DesktopProtocol.EnableFileTransfer && files == null)
                        {
                            files = new FileTransfer(tls, writeGate, delegate { peer.Close(); },
                                agentRoot: FileTransfer.HostAgentRoot, trustedController: controlCode != null,
                                canStartTransfer: () => peer.Grant != null && !peer.Closed);
                            lock (gate)
                            {
                                peer.Files = files;
                                if (priorityPeer == peer && !peer.Closed) window.ShowFiles(this, files);
                            }
                        }
                        else if (files != null && FileTransfer.IsPacket(tag)) files.ReadPacket(tag);
                        else
                        {
                            DesktopInput input = DesktopProtocol.ReadInput(tls, tag);
                            if (input.Kind == InputKind.Viewport)
                            {
                                lock (gate)
                                {
                                    int bounds = (input.X << 16) | input.Y;
                                    if (bounds != peer.Viewport) peer.LastSource = null;
                                    peer.Viewport = bounds;
                                }
                            }
                            else if (input.Kind == InputKind.RequestPerformance)
                                peer.RequestPerformance(input.X, local.Address);
                            else RouteInput(peer, input, false);
                        }
                    }
                }
                catch (InvalidOperationException ex) { if (!peer.Closed && !HostDesktop.Available()) Stop(ex.Message); }
                catch (Exception) { }
                finally { peer.Close(); }
            }) { IsBackground = true };
            reader.Start();
            bool writerStarted = false;
            try
            {
                writer.Start();
                writerStarted = true;
                using (DesktopCapture capture = new DesktopCapture())
                using (FrameClock clock = new FrameClock())
                {
                    Stopwatch routeAge = Stopwatch.StartNew();
                    CapturedFrame frame = new CapturedFrame();
                    while (!peer.Closed)
                    {
                        if (routeAge.ElapsedMilliseconds >= 1000)
                        {
                            VerifyPeer(address);
                            routeAge.Restart();
                        }
                        clock.WaitNext(CaptureGroup(peer, capture, ref frame));
                    }
                }
            }
            finally
            {
                peer.Close();
                Leave(peer);
                if (writerStarted) writer.Join();
                if (pointerSender != null) pointerSender.Join();
                reader.Join();
                peer.StopPerformance();
                if (files != null) files.Dispose();
            }
        }

        private void Serve(Peer peer)
        {
            IPEndPoint endpoint = (IPEndPoint)peer.Client.Client.RemoteEndPoint;
            uint address = Ipv4.Read(endpoint.Address);
            if (!NetworkSnapshot.Read().CanConnectVia(address, local) ||
                (trustedNetwork != null && TrustedNetwork.Read(local) != trustedNetwork)) return;
            lock (gate)
            {
                // Reserve a slot while the handshake runs. Parallel attempts
                // cannot all use the last try in the rolling failure budget.
                int pending = 0, fromAddress = 0;
                foreach (Peer other in peers)
                    if (other.Authenticating.HasValue)
                    {
                        pending++;
                        if (other.Authenticating == address) fromAddress++;
                    }
                if (!Active || peer.Closed || !failures.CanTry(address, lifetime.ElapsedMilliseconds, pending, fromAddress)) return;
                peer.Authenticating = address;
            }
            peer.Client.NoDelay = true;
            peer.Client.SendBufferSize = 64 * 1024;
            peer.Client.ReceiveTimeout = 7000;
            peer.Client.SendTimeout = 7000;
            SslStream tls;
            try
            {
                NetworkStream stream = peer.Client.GetStream();
                tls = controlCode == null ? DesktopProtocol.OpenHost(stream, certificate, Invitation)
                    : ControlCode.OpenHost(stream, certificate, controlCode);
            }
            catch (AuthenticationException) { lock (gate) failures.Record(address, lifetime.ElapsedMilliseconds); return; }
            catch (IOException) { lock (gate) failures.Record(address, lifetime.ElapsedMilliseconds); return; }
            using (tls)
            {
                lock (gate)
                {
                    peer.Authenticating = null;
                    peer.Authenticated = true;
                }
                VerifyPeer(address);
                if (trustedNetwork != null && TrustedNetwork.Read(local) != trustedNetwork) return;
                bool allow = controlCode != null || RequestConsent(endpoint.Address.ToString());
                if (peer.Closed) return;
                if (allow) VerifyPeer(address);
                DesktopProtocol.WriteDecision(tls, allow);
                if (!allow) { Stop("请求已拒绝或确认超时。可重新开始共享。"); return; }
                ControlGrant withdrawn;
                lock (gate)
                {
                    if (!Active || peer.Closed) return;
                    peer.Address = endpoint.Address.ToString();
                    // Admission order determines priority, but never renumbers
                    // an existing color when a viewer in the middle leaves.
                    int used = 0;
                    foreach (Peer other in viewers) used |= 1 << other.Slot;
                    while ((used & (1 << peer.Slot)) != 0) peer.Slot++;
                    if (controlCode != null) peer.TerminalGrant = new ControlGrant();
                    viewers.Add(peer);
                    withdrawn = UpdatePriority();
                }
                if (withdrawn != null) withdrawn.Dispose();
                peer.Client.ReceiveTimeout = 0;
                StreamDesktop(tls, peer, address);
            }
        }

        private void Handle(Peer peer)
        {
            try { Serve(peer); }
            catch (InvalidOperationException ex)
            {
                if (peer.Authenticated && !HostDesktop.Available()) Stop(ex.Message);
            }
            catch (Exception) { /* A failed peer must not end a reusable invitation. */ }
            finally
            {
                if (peer.Authenticated && controlCode == null) Stop("本次邀请已结束。可重新开始共享。");
                Leave(peer);
                lock (gate)
                {
                    // Closing a rejected socket and releasing its slot are one transition
                    // to the accept loop, including when the client immediately retries.
                    peer.Close();
                    peers.Remove(peer);
                    Monitor.PulseAll(gate);
                }
            }
        }

        private void Run()
        {
            try
            {
                long nextCheck = 0;
                while (true)
                {
                    if (trustedNetwork != null && lifetime.ElapsedMilliseconds >= nextCheck)
                    {
                        CheckNetwork();
                        nextCheck = lifetime.ElapsedMilliseconds + 1500;
                    }
                    TcpListener active;
                    lock (gate)
                    {
                        if (stopped) break;
                        active = listener;
                        if (active == null)
                        {
                            Monitor.Wait(gate, 1500);
                            continue;
                        }
                    }
                    TcpClient client;
                    try
                    {
                        // Polling also handles idle shares with no active peer
                        // that could otherwise notice a changed adapter.
                        if (trustedNetwork != null && !active.Server.Poll(500000, SelectMode.SelectRead)) continue;
                        client = active.AcceptTcpClient();
                    }
                    catch (SocketException ex)
                    {
                        // A peer can disappear between Poll and Accept. Other
                        // viewers are still healthy when only that peer resets.
                        if (ex.SocketErrorCode == SocketError.ConnectionReset ||
                            ex.SocketErrorCode == SocketError.ConnectionAborted) continue;
                        if (trustedNetwork == null) throw;
                        SuspendNetwork();
                        continue;
                    }
                    lock (gate)
                    {
                        if (stopped) { client.Close(); break; }
                        if (peers.Count >= (controlCode == null ? 1 : DesktopProtocol.MaxViewers))
                        { client.Close(); continue; }
                        Peer peer = new Peer(client);
                        peer.Input.SetPaused(true);
                        peers.Add(peer);
                        try
                        {
                            if (!ThreadPool.QueueUserWorkItem(delegate { Handle(peer); }))
                                throw new InvalidOperationException("未能启动连接线程。");
                        }
                        catch { peer.Close(); peers.Remove(peer); throw; }
                    }
                }
            }
            catch (Exception ex) { Stop("共享已结束。" + ex.Message); }
            finally
            {
                Stop("桌面共享已停止。");
                lock (gate) { while (peers.Count != 0) Monitor.Wait(gate); }
                certificate.Dispose();
                instance.Dispose();
                window.Finished(this, stopReason);
            }
        }
    }
}
