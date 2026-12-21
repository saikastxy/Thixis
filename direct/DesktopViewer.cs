using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Windows.Forms;
using LanDesktop.Direct;

namespace LanDesktop.Controller
{
    // Only adjacent motion events are interchangeable. All writes share the TLS write lock.
    internal sealed class ViewerInputQueue
    {
        private readonly object gate = new object();
        private readonly LinkedList<DesktopInput> pending = new LinkedList<DesktopInput>();
        private readonly Dictionary<DesktopInput, Action> sent = new Dictionary<DesktopInput, Action>();
        private DesktopInput viewport, performance;
        private bool approved;
        private bool stopped;

        public void Approve()
        {
            lock (gate) { if (!stopped) approved = true; }
        }

        public void Enqueue(DesktopInput input)
        {
            lock (gate)
            {
                if (!approved || stopped) return;
                if (input.Kind == InputKind.Viewport || input.Kind == InputKind.RequestPerformance)
                {
                    // Keep only the latest resize and poll. Neither takes space
                    // from the input queue or gets ahead of a release.
                    if (input.Kind == InputKind.Viewport) viewport = input;
                    else performance = input;
                    Monitor.Pulse(gate);
                    return;
                }
                if (input.Kind == InputKind.Move && pending.Last != null && pending.Last.Value.Kind == InputKind.Move)
                {
                    pending.Last.Value = input;
                    return;
                }
                if (pending.Count >= 256)
                {
                    ResetLocked();
                    return;
                }
                pending.AddLast(input);
                Monitor.Pulse(gate);
            }
        }

        // A manual reset supersedes unsent clicks, keys and moves. Ordinary focus
        // changes still enqueue ReleaseAll in order after the preceding input.
        private void ResetLocked()
        {
            pending.Clear();
            sent.Clear();
            pending.AddLast(new DesktopInput(InputKind.ReleaseAll));
            Monitor.Pulse(gate);
        }

        public bool Reset()
        {
            lock (gate)
            {
                if (!approved || stopped) return false;
                ResetLocked();
                return true;
            }
        }

        public void CancelPerformance()
        {
            lock (gate) performance = null;
        }

        public bool WaitForInput()
        {
            lock (gate)
            {
                while (!stopped && pending.Count == 0 && viewport == null && performance == null) Monitor.Wait(gate);
                return !stopped;
            }
        }

        public DesktopInput TryTake()
        {
            lock (gate)
            {
                if (stopped) return null;
                if (pending.Count == 0)
                {
                    DesktopInput update = viewport ?? performance;
                    if (viewport != null) viewport = null;
                    else performance = null;
                    return update;
                }
                DesktopInput next = pending.First.Value;
                pending.RemoveFirst();
                return next;
            }
        }

        // Called with the write lock held. Dequeue only once the wire is available:
        // a reset can still cancel older input while a file chunk is in flight.
        public void WriteNext(Stream stream)
        {
            DesktopInput next = TryTake();
            if (next == null) return;
            DesktopProtocol.WriteInput(stream, next);
            if (next.Kind != InputKind.ButtonUp) return;
            Action notify;
            lock (gate)
            {
                if (!sent.TryGetValue(next, out notify)) return;
                sent.Remove(next);
            }
            notify();
        }

        // Commit a whole click or chord before the writer or local UI can interleave
        // events. Reject a full queue without leaving any keys or buttons held.
        public void EnqueueAgent(DesktopInput[] events, Action afterRelease = null)
        {
            lock (gate)
            {
                if (!approved || stopped) throw new InvalidOperationException("当前桌面会话已断开。");
                if (events.Length > 256 - pending.Count)
                    throw new InvalidOperationException("键鼠输入队列已满，请稍后重试。");
                foreach (DesktopInput next in events) pending.AddLast(next);
                if (afterRelease != null) sent.Add(events[events.Length - 1], afterRelease);
                Monitor.Pulse(gate);
            }
        }

        public void Stop()
        {
            lock (gate)
            {
                stopped = true;
                pending.Clear();
                sent.Clear();
                viewport = null;
                performance = null;
                Monitor.PulseAll(gate);
            }
        }
    }

    internal sealed class DesktopViewer : ThixisWindow
    {
        protected override bool PreserveOuterSize { get { return true; } }
        private readonly string address;
        private readonly bool invitation;
        private string pairing;
        private readonly ViewerSurface surface;
        private readonly System.Windows.Forms.Timer statusRefresh = new System.Windows.Forms.Timer();
        private readonly object gate = new object();
        private readonly object writeGate = new object();
        private readonly ViewerInputQueue inputs = new ViewerInputQueue();
        private TcpClient client;
        private FileTransfer transfers, displayedTransfers;
        private FileTransferWindow fileWindow;
        private PerformanceWindow performanceWindow;
        private int performanceId;
        private bool supportsPerformance;
        private PerformanceSample pendingPerformance;
        private bool terminalPromptOpen, overwriteDialogOpen;
        private DesktopFrame pendingDecode;
        private DesktopPointer pendingPointer;
        private long receivedFrames, decodedFrame, firstPointerFrame;
        private DesktopFrame latestAgentFrame;
        private DesktopPipeServer agentPipe;
        private string agentFailure;
        private Bitmap pendingDisplay;
        private bool displayPosted;
        private string message = "正在连接被控端…";
        private bool desktopApproved;
        private string hostname;
        private SessionInfo sessionInfo;
        private Stream desktopStream;
        private AgentTerminalWindow agentTerminal;
        private readonly DesktopAttachment terminalService, clipboardService;
        private bool supportsClipboard;
        private bool supportsViewport;
        private Size requestedViewport;
        private readonly System.Diagnostics.Stopwatch resetNotice = new System.Diagnostics.Stopwatch();
        private bool stopped;
        private int terminalDialogPending;

        public DesktopViewer(string target, string code, bool useInvitation, Action<string> openClipboard)
        {
            address = target;
            terminalService = new DesktopAttachment(false, SendServiceTag);
            clipboardService = new DesktopAttachment(true, SendServiceTag);
            invitation = useInvitation;
            pairing = useInvitation ? DesktopProtocol.NormalizeCode(code) : ControlCode.Validate(code);
            Text = "Thixis · 当前桌面 · " + target;
            Icon = Thixis.AppIcon;
            Font = new Font("Microsoft YaHei UI", 10F);
            StartPosition = FormStartPosition.CenterParent;
            MinimumSize = new Size(440, 300);
            Rectangle work = Screen.FromPoint(Cursor.Position).WorkingArea;
            Size = new Size(Math.Min(work.Width, 1100), Math.Min(work.Height, 760));
            AutoScaleMode = AutoScaleMode.Dpi;
            BackColor = Thixis.Canvas;
            ForeColor = Thixis.Ink;
            surface = new ViewerSurface(inputs.Enqueue, delegate(GlassAction action) {
                switch (action)
                {
                    case GlassAction.Disconnect: Close(); return;
                    case GlassAction.Pixels: surface.OriginalPixels = !surface.OriginalPixels; UpdateViewport(); break;
                    case GlassAction.ResetInput:
                        surface.ClearInputState();
                        if (inputs.Reset()) resetNotice.Restart();
                        break;
                    case GlassAction.Files: surface.ReleaseInput(); OpenFiles(); break;
                    case GlassAction.Performance: surface.ReleaseInput(); OpenPerformance(); break;
                    case GlassAction.Terminal: RequestTerminalDialog(); break;
                    case GlassAction.Clipboard: surface.ReleaseInput(); openClipboard(address); break;
                }
            });
            surface.Dock = DockStyle.Fill;
            Controls.Add(surface);
            statusRefresh.Interval = 100;
            statusRefresh.Tick += delegate { RefreshStatus(); };
            Shown += delegate {
                surface.Focus();
                UpdateViewport();
                statusRefresh.Start();
                ThreadPool.QueueUserWorkItem(delegate { Receive(); });
            };
            Deactivate += delegate { surface.SetLocalDialogOpen(true); };
            Activated += delegate {
                bool blocked = terminalPromptOpen || overwriteDialogOpen;
                surface.SetLocalDialogOpen(blocked);
                if (!blocked) surface.Focus();
            };
        }

        private void UpdateViewport()
        {
            if (WindowState == FormWindowState.Minimized) return;
            Size size = surface.RequestedViewport;
            if (size.IsEmpty) return;
            lock (gate)
            {
                if (stopped || size == requestedViewport) return;
                requestedViewport = size;
                if (desktopApproved && supportsViewport)
                    inputs.Enqueue(new DesktopInput(InputKind.Viewport, size.Width, size.Height));
            }
        }

        private void RefreshStatus()
        {
            // Sample resizes at most once per tick instead of reallocating on each mouse move.
            UpdateViewport();
            bool ended;
            bool approved;
            bool performance;
            PerformanceSample sample;
            string state;
            FileTransfer files;
            lock (gate)
            {
                ended = stopped;
                approved = desktopApproved;
                performance = supportsPerformance;
                sample = pendingPerformance;
                pendingPerformance = null;
                state = message;
                if (!ended && agentPipe != null) state += "　MCP 已就绪";
                else if (!ended && agentFailure != null) state += "　MCP 接口未启动：" + agentFailure;
                files = transfers;
            }
            if (performanceWindow != null)
            {
                if (ended) performanceWindow.Close();
                else performanceWindow.Tick(sample);
            }
            RefreshFileButton(files);
            if (approved && !ended && sessionInfo != null)
            {
                string title = "Thixis · " + sessionInfo.Summary + "  (" + address + ")";
                if (Text != title) Text = title;
            }
            if (ended)
            {
                surface.ShowFrame(null);
                statusRefresh.Stop();
            }
            else
            {
                int? fps = surface.ReadPaintRate();
                if (fps.HasValue) state += fps.Value == 0 ? "　暂无新画面" : "　" + fps.Value + " FPS";
                if (resetNotice.IsRunning && resetNotice.ElapsedMilliseconds < 1600) state = "已请求释放远程键盘和鼠标";
            }
            if (!IsDisposed) surface.Tools.Update(state, approved && !ended, files != null,
                files != null && files.IncomingOffer != null, ended, performance);
        }

        private void DisplayLatest()
        {
            Bitmap frame;
            DesktopPointer pointer;
            lock (gate)
            {
                displayPosted = false;
                frame = pendingDisplay;
                pendingDisplay = null;
                pointer = decodedFrame >= firstPointerFrame ? pendingPointer : null;
                if (pointer != null) pendingPointer = null;
            }
            if (frame != null) surface.ShowFrame(frame);
            if (pointer != null) surface.ShowPointer(pointer);
        }

        // Both the toolbar and the authenticated host shortcut open the same local
        // prompt. ShowDialog pumps messages, so coalesce requests until it returns.
        private void RequestTerminalDialog()
        {
            if (Interlocked.CompareExchange(ref terminalDialogPending, 1, 0) != 0) return;
            try { BeginInvoke(new MethodInvoker(ShowTerminalDialog)); }
            catch (InvalidOperationException) { Interlocked.Exchange(ref terminalDialogPending, 0); }
        }

        private void ShowTerminalDialog()
        {
            try
            {
                lock (gate) { if (stopped || !desktopApproved) return; }
                if (IsDisposed || Disposing || !Enabled || (Form.ActiveForm != this && !ContainsFocus)) return;
                terminalPromptOpen = true;
                surface.SetLocalDialogOpen(true);
                bool launched = false;
                try { launched = TerminalLauncher.Open(this, address, true); }
                finally
                {
                    terminalPromptOpen = false;
                    if (!IsDisposed && !Disposing)
                    {
                        if (!launched && (ContainsFocus || Form.ActiveForm == this)) surface.Focus();
                        surface.SetLocalDialogOpen(!ContainsFocus && ActiveForm != this);
                    }
                }
            }
            finally { Interlocked.Exchange(ref terminalDialogPending, 0); }
        }

        public bool SupportsAttachedTerminal
        {
            get { lock (gate) return desktopApproved && !invitation && hostname != null; }
        }

        public static DesktopViewer FindTrusted(string target)
        {
            foreach (Form form in Application.OpenForms)
            {
                var viewer = form as DesktopViewer;
                if (viewer != null && viewer.address == target && viewer.SupportsAttachedTerminal)
                    return viewer;
            }
            return null;
        }

        public DesktopAttachment ClipboardService
        {
            get { lock (gate) return supportsClipboard && !invitation && desktopApproved ? clipboardService : null; }
        }

        public DesktopAttachment TerminalService { get { return terminalService; } }

        public void OpenAgentTerminal()
        {
            AgentTerminalWindow window;
            lock (gate)
            {
                if (!SupportsAttachedTerminal) return;
                if (agentTerminal == null) agentTerminal = new AgentTerminalWindow(address, "", this);
                window = agentTerminal;
            }
            AgentWorkspace.Open(Owner ?? this, window);
        }

        // Only the controller UI can request an ephemeral key. It stays out of
        // MCP responses, process arguments and persistent settings.
        private void SendServiceTag(byte tag)
        {
            try
            {
                lock (writeGate)
                {
                    Stream stream;
                    lock (gate)
                    {
                        if (!SupportsAttachedTerminal) throw new IOException("请使用新版桌面控制码连接后重试。");
                        stream = desktopStream;
                    }
                    DesktopProtocol.WriteTag(stream, tag);
                }
            }
            catch (Exception ex)
            {
                StopSession("关联服务连接已中断。");
                throw new IOException("无法连接桌面关联服务。", ex);
            }
        }

        internal void ReleaseTerminal(AgentTerminalWindow owner)
        {
            lock (gate) { if (agentTerminal == owner) agentTerminal = null; }
        }

        private void OpenPerformance()
        {
            lock (gate) { if (stopped || !desktopApproved || !supportsPerformance) return; }
            if (performanceWindow != null) { performanceWindow.Activate(); return; }
            string target = hostname == null ? address : hostname + "  (" + address + ")";
            performanceWindow = new PerformanceWindow(target, delegate {
                performanceId = performanceId % 65535 + 1;
                inputs.Enqueue(new DesktopInput(InputKind.RequestPerformance, performanceId));
                return performanceId;
            });
            performanceWindow.FormClosed += delegate {
                inputs.CancelPerformance();
                performanceWindow = null;
            };
            performanceWindow.Show(this);
            performanceWindow.Tick(null);
        }

        private void OpenFiles()
        {
            if (displayedTransfers == null) return;
            if (fileWindow == null)
            {
                fileWindow = new FileTransferWindow(displayedTransfers, address);
                fileWindow.FormClosed += delegate { fileWindow = null; };
            }
            fileWindow.Present(this, false);
        }

        private void RefreshFileButton(FileTransfer files)
        {
            if (files != displayedTransfers)
            {
                if (fileWindow != null) fileWindow.Close();
                displayedTransfers = files;
            }
            OverwriteRequest request = files == null ? null : files.PendingOverwrite;
            if (request != null && !overwriteDialogOpen && !terminalPromptOpen && Enabled)
            {
                overwriteDialogOpen = true;
                surface.SetLocalDialogOpen(true);
                try { AgentOverwriteDialog.Ask(this, files, request, address); }
                finally
                {
                    overwriteDialogOpen = false;
                    if (!IsDisposed) surface.SetLocalDialogOpen(!ContainsFocus && ActiveForm != this);
                }
            }
        }

        private void Receive()
        {
            try
            {
                string code = Interlocked.Exchange(ref pairing, null);
                uint target;
                if (!Ipv4.TryParse(address, out target) || !NetworkSnapshot.Read().CanConnect(target))
                    throw new InvalidOperationException("被控端须位于本机直连私有网段内。");
                using (TcpClient tcp = new TcpClient(AddressFamily.InterNetwork))
                {
                    lock (gate)
                    {
                        if (stopped) return;
                        client = tcp;
                    }
                    tcp.NoDelay = true;
                    tcp.SendTimeout = 10000;
                    tcp.ReceiveTimeout = 15000;
                    IAsyncResult attempt = tcp.BeginConnect(new IPAddress(Ipv4.Bytes(target)), DesktopProtocol.Port, null, null);
                    using (WaitHandle ready = attempt.AsyncWaitHandle)
                    {
                        if (!ready.WaitOne(10000))
                            throw new TimeoutException("连接超时，请检查被控端是否已开始共享，以及防火墙设置。");
                    }
                    tcp.EndConnect(attempt);
                    ReceiveDesktop(tcp.GetStream(), code, delegate(int timeout) { tcp.ReceiveTimeout = timeout; });
                }
            }
            catch (SocketException ex) { StopSession("无法连接被控端，请检查地址、共享状态和防火墙。" + ex.Message); }
            catch (Exception ex) { StopSession("桌面连接已结束。" + ex.Message); }
        }

        internal void ReceiveDesktop(Stream transport, string code, Action<int> setReceiveTimeout)
        {
            bool connected = false;
            try
            {
                using (SslStream stream = invitation ? DesktopProtocol.OpenViewer(transport, code) :
                    ControlCode.OpenViewer(transport, code))
                {
                    setReceiveTimeout(120000);
                    lock (gate) { if (!stopped) message = invitation ? "已核对被控端身份，等待对方允许控制…" :
                        "控制码验证通过，正在连接桌面…"; }
                    if (!DesktopProtocol.ReadDecision(stream))
                    {
                        StopSession("被控端已拒绝或取消本次控制。");
                        return;
                    }
                    setReceiveTimeout(30000);
                    connected = true;
                    hostname = DesktopProtocol.SessionHost(stream.RemoteCertificate);
                    bool supportsFiles = DesktopProtocol.SupportsFileTransfer(stream.RemoteCertificate);
                    bool agentFiles = supportsFiles && DesktopProtocol.SupportsAgentFiles(stream.RemoteCertificate);
                    bool terminalShortcut = DesktopProtocol.SupportsTerminalShortcut(stream.RemoteCertificate);
                    bool separatePointer = DesktopProtocol.SupportsPointer(stream.RemoteCertificate);
                    bool performance = DesktopProtocol.SupportsPerformance(stream.RemoteCertificate);
                    if (separatePointer) DesktopProtocol.WriteTag(stream, DesktopProtocol.EnablePointer);
                    if (supportsFiles) DesktopProtocol.WriteFileTransferHello(stream);
                    if (terminalShortcut) DesktopProtocol.WriteTag(stream, DesktopProtocol.EnableTerminalShortcut);
                    bool viewport = DesktopProtocol.SupportsViewport(stream.RemoteCertificate);
                    FileTransfer files;
                    lock (gate)
                    {
                        if (stopped) return;
                        desktopApproved = true;
                        supportsClipboard = DesktopProtocol.SupportsClipboard(stream.RemoteCertificate);
                        supportsPerformance = performance;
                        desktopStream = stream;
                        files = transfers = supportsFiles ? new FileTransfer(stream, writeGate,
                            delegate(Exception ex) { StopSession("文件传输连接已中断。" + ex.Message); },
                            agentClient: agentFiles, beforePacket: inputs.WriteNext,
                            agentV2: agentFiles && hostname != null, trustedController: !invitation) : null;
                        sessionInfo = new SessionInfo(address, hostname, "desktop", agentFiles, !invitation);
                        inputs.Approve();
                        supportsViewport = viewport;
                        if (supportsViewport && !requestedViewport.IsEmpty)
                            inputs.Enqueue(new DesktopInput(InputKind.Viewport, requestedViewport.Width, requestedViewport.Height));
                        message = "正在接收桌面画面…";
                    }
                    ThreadPool.QueueUserWorkItem(delegate { WriteInputs(stream); });
                    new Thread(DecodeFrames) { IsBackground = true, Name = "LanDesktop frame decoder" }.Start();
                    StartAgent();
                    DesktopPointer pointer = null;
                    while (true)
                    {
                        byte tag = DesktopProtocol.ReadTag(stream);
                        if (tag == DesktopProtocol.PerformanceUpdate)
                        {
                            if (!performance) throw new InvalidDataException("收到未经协商的性能数据。");
                            PerformanceSample sample = DesktopProtocol.ReadPerformance(stream);
                            lock (gate)
                            {
                                if (stopped) return;
                                pendingPerformance = sample;
                            }
                            continue;
                        }
                        if (tag == DesktopProtocol.PointerUpdate)
                        {
                            if (!separatePointer) throw new InvalidDataException("收到未经协商的远程指针。");
                            pointer = DesktopProtocol.ReadPointer(stream, pointer);
                            lock (gate)
                            {
                                if (stopped) return;
                                if (receivedFrames == 0) throw new InvalidDataException("尚未收到远程桌面。");
                                // During opt-in an older JPEG with a baked-in pointer may
                                // still be decoding. Wait for the clean base (or a newer one).
                                if (firstPointerFrame == 0) firstPointerFrame = receivedFrames;
                                pendingPointer = pointer;
                                if (displayPosted || decodedFrame < firstPointerFrame) continue;
                                displayPosted = true;
                            }
                            BeginInvoke(new MethodInvoker(DisplayLatest));
                            continue;
                        }
                        if (tag == DesktopProtocol.TerminalReady || tag == DesktopProtocol.ClipboardReady)
                        {
                            string key = DesktopProtocol.ReadTerminalKey(stream);
                            (tag == DesktopProtocol.TerminalReady ? terminalService : clipboardService).Ready(key);
                            continue;
                        }
                        if (tag == DesktopProtocol.OpenViewerTerminal)
                        {
                            if (!terminalShortcut) throw new InvalidDataException("收到未经协商的终端请求。");
                            RequestTerminalDialog();
                            continue;
                        }
                        if (files != null && FileTransfer.IsPacket(tag))
                        {
                            files.ReadPacket(tag);
                            continue;
                        }
                        DesktopFrame frame = DesktopProtocol.ReadFrame(stream, tag);
                        lock (gate)
                        {
                            if (stopped) return;
                            pendingDecode = frame;
                            receivedFrames++;
                            Monitor.PulseAll(gate);
                        }
                    }
                }
            }
            catch (AuthenticationException) { StopSession(invitation ? "未能核对被控端身份，请确认使用的是本次共享的配对码。" :
                "控制码验证失败。请核对设备和控制码后重试。"); }
            catch (EndOfStreamException) { StopSession(connected ? "被控端已结束连接。" : EarlyDisconnect()); }
            catch (SocketException ex) { StopSession("无法连接被控端，请检查地址、共享状态和防火墙。" + ex.Message); }
            catch (IOException ex) { StopSession(connected ? "桌面连接已中断。" + ex.Message : EarlyDisconnect()); }
            catch (Exception ex) { StopSession("桌面连接已结束。" + ex.Message); }
        }

        private string EarlyDisconnect()
        {
            return invitation ? "连接提前结束，请确认被控端仍在共享且本次配对码有效。" :
                "被控端未接入。请确认共享已开启且没有其他控制端占用；连续输错控制码后，请稍等一分钟再试。";
        }

        // Every JPEG is a full frame. The reader and decoder can each replace an
        // unconsumed frame without building latency when decoding or painting falls behind.
        private void DecodeFrames()
        {
            Size previousSize = Size.Empty;
            try
            {
                using (DesktopJpegDecoder decoder = new DesktopJpegDecoder())
                {
                    while (true)
                    {
                        DesktopFrame frame;
                        long sequence;
                        lock (gate)
                        {
                            while (!stopped && pendingDecode == null) Monitor.Wait(gate);
                            if (stopped) return;
                            frame = pendingDecode;
                            sequence = receivedFrames;
                            pendingDecode = null;
                        }
                        Bitmap image = decoder.Decode(frame);
                        lock (gate)
                        {
                            if (stopped) { image.Dispose(); return; }
                            if (pendingDisplay != null) pendingDisplay.Dispose();
                            pendingDisplay = image;
                            decodedFrame = sequence;
                            latestAgentFrame = frame;
                            Monitor.PulseAll(gate);
                            if (image.Size != previousSize)
                            {
                                previousSize = image.Size;
                                message = image.Width + " × " + image.Height;
                            }
                            if (displayPosted) continue;
                            displayPosted = true;
                        }
                        BeginInvoke(new MethodInvoker(DisplayLatest));
                    }
                }
            }
            catch (Exception ex) { StopSession("无法显示桌面画面。" + ex.Message); }
        }

        internal static Bitmap Decode(DesktopFrame frame)
        {
            using (DesktopJpegDecoder decoder = new DesktopJpegDecoder()) return decoder.Decode(frame);
        }

        private void StartAgent()
        {
            DesktopPipeServer pipe = null;
            try
            {
                pipe = new DesktopPipeServer(RunAgentTool);
                pipe.Start();
                lock (gate)
                {
                    if (stopped) return;
                    agentPipe = pipe;
                    pipe = null;
                }
            }
            catch (Exception ex)
            {
                lock (gate) { agentFailure = ex.Message; }
            }
            finally { if (pipe != null) pipe.Dispose(); }
        }

        internal object RunAgentTool(string name, Dictionary<string, object> arguments)
        {
            DesktopFrame frame;
            FileTransfer files;
            lock (gate)
            {
                if (stopped || !desktopApproved)
                    throw new InvalidOperationException("当前桌面会话尚未获准或已断开。");
                frame = latestAgentFrame;
                files = transfers;
                if (name == "desktop_info" && arguments != null && arguments.Count == 0) return sessionInfo.Describe();
            }
            // The decoded frame's JPEG is immutable. Encoding a large screenshot
            // must leave the reader and decoder free to publish the next frame.
            return DesktopAgentActions.Run(name, arguments, address, frame, inputs, files, ObserveClick);
        }

        private object ObserveClick(DesktopInput[] click, int timeout)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            DesktopFrame before = null, observed = null;
            // Start comparing only after the release has left the input queue.
            inputs.EnqueueAgent(click, delegate {
                lock (gate) { before = latestAgentFrame; Monitor.PulseAll(gate); }
            });
            while (true)
            {
                lock (gate)
                {
                    if (stopped) throw new InvalidOperationException("观察画面时桌面已断开，请核对操作结果。");
                    int remaining = timeout - (int)clock.ElapsedMilliseconds;
                    if (remaining <= 0)
                        return DesktopAgentActions.ClickTimeout(before != null);
                    if (before == null || latestAgentFrame == before || latestAgentFrame == observed)
                    {
                        Monitor.Wait(gate, remaining);
                        continue;
                    }
                    observed = latestAgentFrame;
                }
                if (observed.Width == before.Width && observed.Height == before.Height &&
                    System.Linq.Enumerable.SequenceEqual(observed.Jpeg, before.Jpeg)) continue;
                // Let the UI paint following the cursor move. Return the freshest frame.
                int settle = Math.Min(150, timeout - (int)clock.ElapsedMilliseconds);
                if (settle > 0) Thread.Sleep(settle);
                lock (gate) observed = latestAgentFrame ?? observed;
                return DesktopAgentActions.Picture(observed, "changed", "已观察到新画面，请核对点击结果。");
            }
        }

        private void WriteInputs(Stream stream)
        {
            try
            {
                while (inputs.WaitForInput())
                    lock (writeGate) inputs.WriteNext(stream);
            }
            catch (Exception ex) { StopSession("无法向被控端发送键鼠操作。" + ex.Message); }
        }

        private void StopSession(string reason)
        {
            TcpClient connection;
            AgentTerminalWindow terminal;
            FileTransfer files;
            DesktopPipeServer pipe;
            lock (gate)
            {
                if (stopped) return;
                stopped = true;
                desktopApproved = false;
                desktopStream = null;
                terminal = agentTerminal;
                agentTerminal = null;
                terminalService.Close();
                clipboardService.Close();
                if (sessionInfo != null) sessionInfo.Dispose();
                pipe = agentPipe;
                agentPipe = null;
                latestAgentFrame = null;
                message = reason;
                connection = client;
                client = null;
                files = transfers;
                transfers = null;
                inputs.Stop();
                pendingDecode = null;
                pendingPointer = null;
                pendingPerformance = null;
                Monitor.PulseAll(gate);
                if (pendingDisplay != null)
                {
                    pendingDisplay.Dispose();
                    pendingDisplay = null;
                }
            }
            // Closing the socket also cancels a pending connect, TLS handshake, read, or write.
            if (connection != null) connection.Close();
            if (terminal != null)
            {
                terminal.Revoke();
                try { terminal.BeginInvoke((Action)terminal.Close); }
                catch (InvalidOperationException) { }
            }
            if (pipe != null) pipe.Dispose();
            if (files != null) files.Dispose();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                StopSession("已断开连接。");
                statusRefresh.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
