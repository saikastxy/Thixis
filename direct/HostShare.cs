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

        public bool CanTry(uint address, long now)
        {
            while (recent.Count > 0 && now - recent.Peek().Value >= 60000) recent.Dequeue();
            if (recent.Count >= 30) return false;
            int matches = 0;
            foreach (KeyValuePair<uint, long> entry in recent)
                if (entry.Key == address && ++matches >= 5) return false;
            return true;
        }

        public void Record(uint address, long now)
        {
            if (CanTry(address, now)) recent.Enqueue(new KeyValuePair<uint, long>(address, now));
        }
    }

    // One buffer is being encoded, one is available to send, and one can be in a TLS write.
    // Only complete, independently decodable JPEGs are published.
    internal sealed class CapturedFrame
    {
        public readonly MemoryStream Jpeg = new MemoryStream();
        public int Width, Height;
        public bool SeparatePointer;
    }

    internal enum DesktopOutput { Stopped, Frame, OpenTerminal, Performance }

    internal sealed class DesktopOutputQueue
    {
        private readonly object gate = new object();
        private CapturedFrame pending = new CapturedFrame();
        private PerformanceSample performance;
        private bool ready, terminalRequested, stopped;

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
                while (!ready && !terminalRequested && performance == null && !stopped) Monitor.Wait(gate);
                if (stopped) return DesktopOutput.Stopped;
                if (terminalRequested)
                {
                    terminalRequested = false;
                    return DesktopOutput.OpenTerminal;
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

    internal sealed class HostShare
    {

        private sealed class Peer
        {
            public readonly TcpClient Client;
            public readonly HostInput Input = new HostInput();
            public readonly DesktopOutputQueue Output = new DesktopOutputQueue();
            public volatile bool TerminalShortcutEnabled;
            public readonly Stopwatch Age = Stopwatch.StartNew();
            public volatile bool Authenticated;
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
        private readonly LanSubnet local;
        private readonly Mutex instance;
        private readonly TcpListener listener;
        private readonly IDisposable discovery;
        private readonly X509Certificate2 certificate;
        private readonly string controlCode;
        public readonly string Invitation;
        public bool Discoverable { get { return discovery != null; } }

        private readonly object gate = new object();
        private readonly Stopwatch lifetime = Stopwatch.StartNew();
        private readonly FailedAttempts failures = new FailedAttempts();
        private Peer current;
        private TimeSpan consentDeadline;
        private bool waiting, approved, stopped, localDialogOpen;
        private string stopReason;

        public HostShare(HostWindow owner, LanSubnet address, string reusableCode)
        {
            window = owner;
            local = address;
            controlCode = reusableCode == null ? null : ControlCode.Validate(reusableCode);
            bool first;
            instance = new Mutex(false, HostDesktop.SharePrefix + "ConsoleShare", out first);
            if (!first)
            {
                instance.Dispose();
                throw new InvalidOperationException("本机会话已有桌面共享窗口。请先在该窗口停止桌面共享。");
            }
            try
            {
                certificate = DesktopProtocol.CreateCertificate();
                if (controlCode == null) Invitation = DesktopProtocol.PairingCode(certificate);
                listener = new TcpListener(new IPAddress(Ipv4.Bytes(local.Address)), DesktopProtocol.Port);
                listener.ExclusiveAddressUse = true;
                listener.Start(4);
                if (controlCode != null)
                {
                    // If UDP is unavailable, the same code still works with a manually entered address.
                    try { discovery = LanDiscovery.Listen(local); }
                    catch (SocketException) { }
                }
            }
            catch
            {
                if (listener != null) listener.Stop();
                if (certificate != null) certificate.Dispose();
                instance.Dispose();
                throw;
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
            Peer stale;
            bool expired;
            lock (gate)
            {
                if (stopped) return;
                expired = controlCode == null && !approved && lifetime.Elapsed >= TimeSpan.FromMinutes(5);
                stale = current != null && !current.Authenticated && current.Age.ElapsedMilliseconds >= 15000
                    ? current : null;
            }
            if (stale != null) stale.Close();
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
                if (current != null) current.Input.SetPaused(localDialogOpen);
            }
        }

        // Caller holds gate. A queued click or a modal dialog can outlive its viewer.
        private bool IsCurrentInputLocked(IntPtr inputTag)
        {
            return !stopped && !localDialogOpen && current != null && !current.Closed && current.Authenticated &&
                (controlCode != null || approved) && current.Input.MessageTag == inputTag;
        }

        public bool IsCurrentInput(IntPtr inputTag)
        {
            lock (gate) return IsCurrentInputLocked(inputTag);
        }

        public bool IsTrustedInput(IntPtr inputTag)
        {
            lock (gate) return controlCode != null && IsCurrentInputLocked(inputTag);
        }

        public bool RequestViewerTerminal(IntPtr inputTag)
        {
            lock (gate)
            {
                return IsCurrentInputLocked(inputTag) && current.TerminalShortcutEnabled && current.Output.RequestTerminal();
            }
        }

        public void Stop(string reason)
        {
            Peer peer;
            lock (gate)
            {
                if (stopped) return;
                stopped = true;
                stopReason = reason;
                peer = current;
                Monitor.PulseAll(gate);
            }
            if (peer != null) peer.Close();
            listener.Stop();
            if (discovery != null) discovery.Dispose();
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
                Stop("直连网段或路由已更改，共享已停止。");
                throw new InvalidOperationException("直连网段或路由已更改。");
            }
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
            catch (InvalidOperationException ex) { if (!peer.Closed) Stop(ex.Message); }
            catch (Exception) { }
            finally { peer.Close(); }
        }

        private void StreamDesktop(SslStream tls, Peer peer, uint address)
        {
            object writeGate = new object();
            FileTransfer files = null;
            IDisposable terminal = null, clipboard = null;
            // Until a viewer requests a limit, capture the primary display at native size.
            int viewport = 0;
            long slowUntil = 0;
            bool separatePointer = false;
            Thread pointerSender = null;
            Thread writer = new Thread(delegate()
            {
                CapturedFrame frame = new CapturedFrame();
                try
                {
                    DesktopOutput next;
                    PerformanceSample sample;
                    while ((next = peer.Output.Take(ref frame, out sample)) != DesktopOutput.Stopped)
                        lock (writeGate)
                        {
                            if (peer.Closed) break;
                            HostDesktop.RequireAvailable();
                            if (next == DesktopOutput.OpenTerminal)
                                DesktopProtocol.WriteTag(tls, DesktopProtocol.OpenViewerTerminal);
                            else if (next == DesktopOutput.Performance)
                                DesktopProtocol.WritePerformance(tls, sample);
                            else
                            {
                                long start = Stopwatch.GetTimestamp();
                                DesktopProtocol.WriteFrame(tls, frame.Width, frame.Height,
                                    frame.Jpeg.GetBuffer(), checked((int)frame.Jpeg.Length));
                                long end = Stopwatch.GetTimestamp();
                                if (end - start > Stopwatch.Frequency / 50)
                                    Volatile.Write(ref slowUntil, end + 2 * Stopwatch.Frequency);
                                // Wait for an actually delivered clean frame. The queue
                                // can replace any number of captures during negotiation.
                                if (frame.SeparatePointer && pointerSender == null)
                                {
                                    var sender = new Thread(delegate() { StreamPointer(tls, peer, writeGate); })
                                        { IsBackground = true, Name = "LanDesktop pointer sender" };
                                    sender.Start();
                                    pointerSender = sender;
                                }
                            }
                        }
                }
                catch (InvalidOperationException ex) { if (!peer.Closed) Stop(ex.Message); }
                catch (Exception) { }
                finally { peer.Close(); }
            }) { IsBackground = true, Name = "LanDesktop frame sender" };
            Thread reader = new Thread(delegate()
            {
                try
                {
                    while (!peer.Closed)
                    {
                        int tag = DesktopProtocol.ReadTag(tls);
                        if (tag == DesktopProtocol.EnablePointer)
                            Volatile.Write(ref separatePointer, true);
                        else if (tag == DesktopProtocol.EnableTerminalShortcut)
                            peer.TerminalShortcutEnabled = true;
                        else if (tag == DesktopProtocol.StartAgentTerminal || tag == DesktopProtocol.StopAgentTerminal ||
                            tag == DesktopProtocol.StartClipboard || tag == DesktopProtocol.StopClipboard)
                        {
                            if (controlCode == null) throw new InvalidDataException("临时邀请不能启动关联服务。");
                            bool clip = tag == DesktopProtocol.StartClipboard || tag == DesktopProtocol.StopClipboard;
                            IDisposable service = clip ? clipboard : terminal;
                            if (tag == DesktopProtocol.StopAgentTerminal || tag == DesktopProtocol.StopClipboard)
                            {
                                if (service != null) service.Dispose();
                                if (clip) clipboard = null;
                                else terminal = null;
                                continue;
                            }
                            if (service != null) throw new InvalidDataException("关联服务已经开启。");
                            VerifyPeer(address);
                            byte[] key = new byte[DesktopProtocol.TerminalKeyBytes];
                            try
                            {
                                using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create()) rng.GetBytes(key);
                                service = window.StartAttachedService(this, local.Address, address, Convert.ToBase64String(key), clip);
                                if (clip) clipboard = service;
                                else terminal = service;
                                lock (writeGate)
                                {
                                    if (peer.Closed) break;
                                    tls.WriteByte(clip ? DesktopProtocol.ClipboardReady : DesktopProtocol.TerminalReady);
                                    tls.WriteByte(service == null ? (byte)0 : (byte)key.Length);
                                    if (service != null) tls.Write(key, 0, key.Length);
                                    tls.Flush();
                                }
                            }
                            finally { Array.Clear(key, 0, key.Length); }
                        }
                        else if (tag == DesktopProtocol.EnableFileTransfer && files == null)
                        {
                            files = new FileTransfer(tls, writeGate, delegate { peer.Close(); },
                                agentRoot: FileTransfer.HostAgentRoot, trustedController: controlCode != null);
                            window.ShowFiles(this, files);
                        }
                        else if (files != null && FileTransfer.IsPacket(tag)) files.ReadPacket(tag);
                        else
                        {
                            DesktopInput input = DesktopProtocol.ReadInput(tls, tag);
                            if (input.Kind == InputKind.Viewport)
                                Interlocked.Exchange(ref viewport, (input.X << 16) | input.Y);
                            else if (input.Kind == InputKind.RequestPerformance)
                                peer.RequestPerformance(input.X, local.Address);
                            else peer.Input.Apply(input);
                        }
                    }
                }
                catch (InvalidOperationException ex) { if (!peer.Closed) Stop(ex.Message); }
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
                        int bounds = Volatile.Read(ref viewport);
                        bool slowLink = Stopwatch.GetTimestamp() < Volatile.Read(ref slowUntil);
                        frame.SeparatePointer = Volatile.Read(ref separatePointer);
                        bool changed = capture.Capture(frame.Jpeg, new Size(bounds >> 16, bounds & 65535),
                            out frame.Width, out frame.Height, window.TransferWindowHandle, slowLink, frame.SeparatePointer);
                        if (changed) peer.Output.Publish(ref frame);
                        clock.WaitNext(changed);
                    }
                }
            }
            finally
            {
                peer.Close();
                if (writerStarted) writer.Join();
                if (pointerSender != null) pointerSender.Join();
                reader.Join();
                peer.StopPerformance();
                if (terminal != null) terminal.Dispose();
                if (clipboard != null) clipboard.Dispose();
                if (files != null) files.Dispose();
            }
        }

        private void Serve(Peer peer)
        {
            IPEndPoint endpoint = (IPEndPoint)peer.Client.Client.RemoteEndPoint;
            uint address = Ipv4.Read(endpoint.Address);
            if (!NetworkSnapshot.Read().CanConnectVia(address, local)) return;
            if (!failures.CanTry(address, lifetime.ElapsedMilliseconds)) return;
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
            catch (AuthenticationException) { failures.Record(address, lifetime.ElapsedMilliseconds); return; }
            catch (IOException) { failures.Record(address, lifetime.ElapsedMilliseconds); return; }
            using (tls)
            {
                peer.Authenticated = true;
                VerifyPeer(address);
                bool allow = controlCode != null || RequestConsent(endpoint.Address.ToString());
                if (peer.Closed) return;
                if (allow) VerifyPeer(address);
                DesktopProtocol.WriteDecision(tls, allow);
                if (!allow) { Stop("请求已拒绝或确认超时。可重新开始共享。"); return; }
                window.ShowConnected(this, endpoint.Address.ToString());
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
                lock (gate)
                {
                    // Closing a rejected socket and releasing its slot are one transition
                    // to the accept loop, including when the client immediately retries.
                    peer.Close();
                    if (!stopped && peer.Authenticated) window.ShowWaiting(this);
                    current = null;
                    Monitor.PulseAll(gate);
                }
            }
        }

        private void Run()
        {
            try
            {
                while (true)
                {
                    TcpClient client = listener.AcceptTcpClient();
                    lock (gate)
                    {
                        if (stopped) { client.Close(); break; }
                        if (current != null) { client.Close(); continue; }
                        Peer peer = new Peer(client);
                        peer.Input.SetPaused(localDialogOpen);
                        current = peer;
                        try
                        {
                            if (!ThreadPool.QueueUserWorkItem(delegate { Handle(peer); }))
                                throw new InvalidOperationException("未能启动连接线程。");
                        }
                        catch { peer.Close(); current = null; throw; }
                    }
                }
            }
            catch (Exception ex) { Stop("共享已结束。" + ex.Message); }
            finally
            {
                Stop("桌面共享已停止。");
                lock (gate) { while (current != null) Monitor.Wait(gate); }
                certificate.Dispose();
                instance.Dispose();
                window.Finished(this, stopReason);
            }
        }
    }
}
