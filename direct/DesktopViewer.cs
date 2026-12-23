using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Windows.Forms;
using LanDesktop.Direct;

namespace LanDesktop.Controller
{
    // Only adjacent motion events are interchangeable. All writes share the TLS write lock.
    internal sealed class ViewerInputQueue
    {
        private readonly object gate = new object();
        private struct PendingInput
        {
            public DesktopInput Input;
            public bool Agent;
        }

        private readonly LinkedList<PendingInput> pending = new LinkedList<PendingInput>();
        private readonly Dictionary<DesktopInput, Action> sent = new Dictionary<DesktopInput, Action>();
        private DesktopInput viewport, performance;
        private bool approved, viewOnly, presenceEnabled, observation, heartbeat, heartbeatDue;
        private bool stopped;

        public void EnablePresence()
        {
            lock (gate) presenceEnabled = true;
        }

        public void EnableHeartbeat()
        {
            lock (gate) heartbeat = true;
        }

        // Observations have no keyboard or mouse payload. Coalesce them without
        // delaying a release or competing for space with a chord in the queue.
        public void AgentObservation()
        {
            lock (gate)
            {
                if (!presenceEnabled || !approved || stopped) return;
                observation = true;
                Monitor.Pulse(gate);
            }
        }

        public void Approve(bool canControl = true)
        {
            lock (gate)
            {
                if (stopped) return;
                approved = true;
                viewOnly = !canControl;
                if (viewOnly)
                {
                    // The Host releases held keys on handoff. Never replay a queued
                    // press or a click completion after this viewer regains control.
                    pending.Clear();
                    sent.Clear();
                }
            }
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
                if (viewOnly) return;
                if (input.Kind == InputKind.Move && pending.Last != null &&
                    pending.Last.Value.Input.Kind == InputKind.Move && !pending.Last.Value.Agent)
                {
                    pending.Last.Value = new PendingInput { Input = input };
                    return;
                }
                if (pending.Count >= 256)
                {
                    ResetLocked();
                    return;
                }
                pending.AddLast(new PendingInput { Input = input });
                Monitor.Pulse(gate);
            }
        }

        // A manual reset supersedes unsent clicks, keys and moves. Ordinary focus
        // changes still enqueue ReleaseAll in order after the preceding input.
        private void ResetLocked()
        {
            pending.Clear();
            sent.Clear();
            pending.AddLast(new PendingInput { Input = new DesktopInput(InputKind.ReleaseAll) });
            Monitor.Pulse(gate);
        }

        public bool Reset()
        {
            lock (gate)
            {
                if (!approved || stopped || viewOnly) return false;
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
                while (!stopped && pending.Count == 0 && viewport == null && performance == null &&
                    !observation && !heartbeatDue)
                    heartbeatDue = !Monitor.Wait(gate, heartbeat ? DesktopProtocol.HeartbeatMs : Timeout.Infinite);
                return !stopped;
            }
        }

        public DesktopInput TryTake()
        {
            lock (gate) return TakeLocked().Input;
        }

        private PendingInput TakeLocked()
        {
            if (stopped) return new PendingInput();
            if (pending.Count == 0)
            {
                DesktopInput update = viewport ?? performance;
                if (viewport != null) viewport = null;
                else performance = null;
                return new PendingInput { Input = update };
            }
            PendingInput next = pending.First.Value;
            pending.RemoveFirst();
            return next;
        }

        // Called with the write lock held. Dequeue only once the wire is available:
        // a reset can still cancel older input while a file chunk is in flight.
        public void WriteNext(Stream stream)
        {
            PendingInput item;
            bool idle = false;
            lock (gate)
            {
                item = TakeLocked();
                if (item.Input == null)
                {
                    if (stopped || (!observation && !heartbeatDue)) return;
                    idle = !observation;
                    observation = false;
                }
                heartbeatDue = false;
            }
            DesktopInput next = item.Input;
            if (next == null)
            {
                DesktopProtocol.WriteTag(stream, idle ? DesktopProtocol.Heartbeat : DesktopProtocol.AgentActivity);
                return;
            }
            DesktopProtocol.WriteInput(stream, next, item.Agent);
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
                if (viewOnly) throw new InvalidOperationException("当前仅可观看，取得控制权后才能操作。");
                if (events.Length > 256 - pending.Count)
                    throw new InvalidOperationException("键鼠输入队列已满，请稍后重试。");
                foreach (DesktopInput next in events)
                    pending.AddLast(new PendingInput { Input = next, Agent = presenceEnabled });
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

    internal sealed partial class DesktopViewer : ThixisWindow
    {
        protected override bool PreserveOuterSize { get { return true; } }
        private string address;
        private readonly bool invitation;
        private string pairing;
        private readonly ViewerSurface surface;
        private readonly System.Windows.Forms.Timer statusRefresh = new System.Windows.Forms.Timer();
        private readonly object gate = new object();
        private readonly object writeGate = new object();
        // Each approved connection owns a fresh queue. Workers capture this
        // reference so late completions can never affect a subsequent session.
        private ViewerInputQueue inputs;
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
        private Bitmap pendingDisplay, spareBitmap;
        private bool displayPosted;
        private string message = "正在连接被控端…";
        private bool desktopApproved;
        private DesktopPresence pendingPresence;
        public DesktopPresence Presence { get { return surface.Presence; } }
        private DesktopAccess access = DesktopAccess.Single;
        private string hostname;
        private SessionInfo sessionInfo;
        private Stream desktopStream;
        private AgentTerminalWindow agentTerminal;
        private DesktopAttachment terminalService, clipboardService;
        public bool SharedTerminal { get; private set; }
        private bool supportsClipboard;
        private bool supportsViewport;
        private Size requestedViewport;
        private readonly System.Diagnostics.Stopwatch resetNotice = new System.Diagnostics.Stopwatch();
        private readonly System.Diagnostics.Stopwatch terminalNotice = new System.Diagnostics.Stopwatch();
        private bool stopped;
        private int terminalDialogPending;

        private void NewChannel()
        {
            var channel = inputs = new ViewerInputQueue();
            terminalService = new DesktopAttachment(false, tag => SendServiceTag(channel, tag));
            clipboardService = new DesktopAttachment(true, tag => SendServiceTag(channel, tag));
        }

        public DesktopViewer(string target, string code, bool useInvitation, Action<string> openClipboard)
        {
            address = target;
            NewChannel();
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
            surface = new ViewerSurface(input => inputs.Enqueue(input), delegate(GlassAction action) {
                lock (gate)
                {
                    if (!access.CanManage && (action == GlassAction.Files || action == GlassAction.Clipboard)) return;
                    if (action == GlassAction.Terminal && !access.CanUseTerminal) return;
                }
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
                ThreadPool.QueueUserWorkItem(delegate { Receive(new DesktopRoutes()); });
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
            bool ended, retrying;
            bool approved;
            bool performance;
            DesktopAccess current;
            DesktopPresence presence;
            PerformanceSample sample;
            string state, agent;
            FileTransfer files;
            ViewerInputQueue channel;
            lock (gate)
            {
                channel = inputs;
                ended = stopped;
                retrying = recovering;
                approved = desktopApproved;
                current = access;
                presence = pendingPresence;
                performance = supportsPerformance;
                sample = pendingPerformance;
                pendingPerformance = null;
                state = terminalNotice.IsRunning && terminalNotice.ElapsedMilliseconds < 5000 && !ended
                    ? "终端已断开，可重新连接" : message;
                agent = agentPipe != null ? "　MCP 已就绪" : agentFailure == null ? "" : "　MCP 接口未启动：" + agentFailure;
                files = current.CanManage ? transfers : null;
            }
            if (performanceWindow != null)
            {
                if (ended) performanceWindow.Close();
                else performanceWindow.Tick(sample);
            }
            surface.Access = ended ? DesktopAccess.Single : current;
            surface.Presence = presence;
            RefreshFileButton(files);
            // The overwrite dialog pumps UI messages. A nested tick can close
            // the old channel, update the title or even adopt a new connection.
            if (IsDisposed || Disposing) return;
            lock (gate)
                if (channel != inputs || ended != stopped || retrying != recovering ||
                    approved != desktopApproved || current != access) return;
            if (approved && !ended && sessionInfo != null)
            {
                string title = "Thixis · " + (restored.IsRunning && restored.ElapsedMilliseconds < 10000 ?
                    "已恢复连接 · " : "") + sessionInfo.Describe(current)["summary"] + "  (" + address + ")";
                if (Text != title) Text = title;
            }
            if (ended)
            {
                string title = "Thixis · " + (retrying ? "正在重连" : "已断开") +
                    " · " + (hostname == null ? "" : hostname + " · ") + address;
                if (Text != title) Text = title;
                if (!surface.FrameBounds.IsEmpty) surface.ShowFrame(null);
                if (!retrying) statusRefresh.Stop();
            }
            else
            {
                int? fps = surface.ReadPaintRate();
                if (fps.HasValue) state = (fps.Value == 0 ? "静止" : fps.Value + " FPS") + "　" + state;
                if (presence != null && presence.Agents != 0)
                    state = DesktopEdgeStyle.Count(presence.Agents) + " 个 Agent 作业中　" + state;
                else state += agent;
                if (!current.ViewOnly && resetNotice.IsRunning && resetNotice.ElapsedMilliseconds < 1600)
                    state = "已请求释放远程键盘和鼠标";
                if (current.Label != null) state = current.Label + "　" + state;
            }
            if (!IsDisposed) surface.Tools.Update(state, approved && !ended, files != null,
                files != null && files.IncomingOffer != null, ended && !retrying, performance, retrying);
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
            if (frame != null)
            {
                Bitmap previous = surface.ExchangeFrame(frame);
                lock (gate) RecycleLocked(previous);
            }
            if (pointer != null) surface.ShowPointer(pointer);
        }

        // Keep at most one full-size spare. An image can be retired by the UI
        // thread after painting, or by the decoder if a newer frame supersedes it.
        private void RecycleLocked(Bitmap image)
        {
            if (image == null) return;
            if (stopped || spareBitmap != null) image.Dispose();
            else spareBitmap = image;
        }

        // Both the toolbar and the authenticated host shortcut open the same local
        // prompt. ShowDialog pumps messages, so coalesce requests until it returns.
        private void RequestTerminalDialog()
        {
            if (Interlocked.CompareExchange(ref terminalDialogPending, 1, 0) != 0) return;
            var channel = inputs;
            try { BeginInvoke(new MethodInvoker(delegate {
                if (channel == inputs) ShowTerminalDialog();
                else Interlocked.Exchange(ref terminalDialogPending, 0);
            })); }
            catch (InvalidOperationException) { Interlocked.Exchange(ref terminalDialogPending, 0); }
        }

        private void ShowTerminalDialog()
        {
            try
            {
                lock (gate) { if (stopped || !desktopApproved || !access.CanUseTerminal) return; }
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
            get { lock (gate) return desktopApproved && access.CanUseTerminal && !invitation && hostname != null; }
        }

        public static DesktopViewer FindTrusted(string target, bool terminal = false)
        {
            foreach (Form form in Application.OpenForms)
            {
                var viewer = form as DesktopViewer;
                if (viewer != null && viewer.address == target &&
                    (terminal ? viewer.SupportsAttachedTerminal : viewer.ClipboardService != null))
                    return viewer;
            }
            return null;
        }

        public DesktopAttachment ClipboardService
        {
            get { lock (gate) return supportsClipboard && !invitation && desktopApproved && access.CanManage ? clipboardService : null; }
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
        private void SendServiceTag(ViewerInputQueue channel, byte tag)
        {
            try
            {
                lock (writeGate)
                {
                    Stream stream;
                    lock (gate)
                    {
                        if (channel != inputs || !desktopApproved || invitation || hostname == null)
                            throw new IOException("请使用新版桌面控制码连接后重试。");
                        if ((tag == DesktopProtocol.StartAgentTerminal && !terminalService.ShouldStart()) ||
                            (tag == DesktopProtocol.StartClipboard && !clipboardService.ShouldStart())) return;
                        if (tag == DesktopProtocol.StartAgentTerminal && SharedTerminal)
                            tag = DesktopProtocol.StartSharedTerminal;
                        stream = desktopStream;
                    }
                    DesktopProtocol.WriteTag(stream, tag);
                }
            }
            catch (Exception ex)
            {
                StopSession("关联服务连接已中断。", true, channel);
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

        // Called under gate. Only legacy terminals follow clipboard ownership.
        private void SetControlLocked(DesktopAccess next)
        {
            inputs.Approve(!next.ViewOnly);
            if (access.CanUseTerminal != next.CanUseTerminal) terminalService.SetControl(next.CanUseTerminal);
            if (access.CanManage != next.CanManage) clipboardService.SetControl(next.CanManage);
            access = next;
            Monitor.PulseAll(gate);
        }

        private void ReadControlStatus(Stream stream, bool sharedInput)
        {
            bool primary;
            int count;
            DesktopProtocol.ReadControlStatus(stream, out primary, out count);
            var next = new DesktopAccess(primary, count, sharedInput, SharedTerminal);
            AgentTerminalWindow terminal = null;
            lock (gate)
            {
                if (stopped) return;
                SetControlLocked(next);
                if (!next.CanUseTerminal)
                {
                    terminal = agentTerminal;
                    agentTerminal = null;
                }
            }
            RevokeTerminal(terminal);
            BeginInvoke((Action)delegate {
                if (IsDisposed || Disposing) return;
                if (next.ViewOnly) surface.ClearInputState();
                RefreshStatus();
            });
        }

        internal void ReceiveDesktop(Stream transport, string code, Action<int> setReceiveTimeout,
            string network = null, string resumeAddress = null)
        {
            bool connected = false, identityChanged = false;
            try
            {
                Predicate<X509Certificate> pin = null;
                if (resumeAddress != null) pin = delegate(X509Certificate certificate) {
                    identityChanged = !recovery.Matches(certificate);
                    return !identityChanged;
                };
                using (SslStream stream = invitation ? DesktopProtocol.OpenViewer(transport, code) :
                    ControlCode.OpenViewer(transport, code, pin))
                {
                    setReceiveTimeout(invitation ? 120000 : 10000);
                    lock (gate) { if (!stopped) message = invitation ? "已核对被控端身份，等待对方允许控制…" :
                        "控制码验证通过，正在连接桌面…"; }
                    if (!DesktopProtocol.ReadDecision(stream))
                    {
                        if (resumeAddress != null) EndRecovery("被控端已拒绝恢复本次控制。");
                        else StopSession("被控端已拒绝或取消本次控制。");
                        return;
                    }
                    if (resumeAddress != null && !(bool)Invoke(new Func<string, bool>(ResumeWindow), resumeAddress))
                        return;
                    connected = true;
                    bool heartbeat = !invitation && DesktopProtocol.SupportsReconnect(stream.RemoteCertificate);
                    setReceiveTimeout(heartbeat ? DesktopProtocol.HeartbeatTimeoutMs : 30000);
                    if (resumeAddress == null)
                        recovery = DesktopReconnect.Remember(network, stream.RemoteCertificate, invitation);
                    var channel = inputs;
                    hostname = DesktopProtocol.SessionHost(stream.RemoteCertificate);
                    bool supportsFiles = DesktopProtocol.SupportsFileTransfer(stream.RemoteCertificate);
                    bool agentFiles = supportsFiles && DesktopProtocol.SupportsAgentFiles(stream.RemoteCertificate);
                    bool terminalShortcut = DesktopProtocol.SupportsTerminalShortcut(stream.RemoteCertificate);
                    bool separatePointer = DesktopProtocol.SupportsPointer(stream.RemoteCertificate);
                    bool frameDelta = DesktopProtocol.SupportsFrameDelta(stream.RemoteCertificate);
                    bool performance = DesktopProtocol.SupportsPerformance(stream.RemoteCertificate);
                    bool controlStatus = !invitation && DesktopProtocol.SupportsControlStatus(stream.RemoteCertificate);
                    bool presenceEnabled = DesktopProtocol.SupportsPresence(stream.RemoteCertificate);
                    bool sharedInput = controlStatus && DesktopProtocol.SupportsSharedInput(stream.RemoteCertificate);
                    SharedTerminal = sharedInput && DesktopProtocol.SupportsSharedTerminal(stream.RemoteCertificate);
                    if (heartbeat)
                    {
                        DesktopProtocol.WriteTag(stream, DesktopProtocol.EnableHeartbeat);
                        channel.EnableHeartbeat();
                    }
                    if (controlStatus) DesktopProtocol.WriteTag(stream, DesktopProtocol.EnableControlStatus);
                    if (presenceEnabled)
                    {
                        DesktopProtocol.WriteTag(stream, DesktopProtocol.EnablePresence);
                        inputs.EnablePresence();
                    }
                    if (separatePointer) DesktopProtocol.WriteTag(stream, DesktopProtocol.EnablePointer);
                    if (frameDelta) DesktopProtocol.WriteTag(stream, DesktopProtocol.EnableFrameDelta);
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
                            delegate(Exception ex) { StopSession("文件传输连接已中断。" + ex.Message, true, channel); },
                            agentClient: agentFiles, beforePacket: inputs.WriteNext,
                            agentV2: agentFiles && hostname != null, trustedController: !invitation) : null;
                        sessionInfo = new SessionInfo(address, hostname, "desktop", agentFiles, !invitation);
                        // Older hosts and temporary invitations have one controller.
                        // On a shared host, wait for the first authenticated role.
                        SetControlLocked(controlStatus ? new DesktopAccess(false, 0, false) : DesktopAccess.Single);
                        supportsViewport = viewport;
                        if (supportsViewport && !requestedViewport.IsEmpty)
                            inputs.Enqueue(new DesktopInput(InputKind.Viewport, requestedViewport.Width, requestedViewport.Height));
                        message = "正在接收桌面画面…";
                    }
                    ThreadPool.QueueUserWorkItem(delegate { WriteInputs(stream, channel); });
                    new Thread(delegate() { DecodeFrames(channel); }) { IsBackground = true, Name = "LanDesktop frame decoder" }.Start();
                    StartAgent();
                    DesktopPointer pointer = null;
                    DesktopFrame wireBase = null;
                    while (true)
                    {
                        byte tag = DesktopProtocol.ReadTag(stream);
                        if (heartbeat && tag == DesktopProtocol.Heartbeat) continue;
                        if (tag == DesktopProtocol.ControlStatus)
                        {
                            if (!controlStatus) throw new InvalidDataException("收到未经协商的桌面控制状态。");
                            ReadControlStatus(stream, sharedInput);
                            continue;
                        }
                        if (tag == DesktopProtocol.PresenceUpdate)
                        {
                            if (!presenceEnabled) throw new InvalidDataException("收到未经协商的桌面活动状态。");
                            DesktopPresence update = DesktopProtocol.ReadPresence(stream);
                            lock (gate)
                            {
                                if (stopped) return;
                                pendingPresence = update;
                            }
                            continue;
                        }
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
                        if (tag == DesktopProtocol.TerminalEnded)
                        {
                            if (!SharedTerminal) throw new InvalidDataException("收到未经协商的终端状态。");
                            AgentTerminalWindow terminal;
                            lock (gate)
                            {
                                if (!terminalService.ServiceEnded()) continue;
                                terminalNotice.Restart();
                                terminal = agentTerminal;
                                agentTerminal = null;
                            }
                            RevokeTerminal(terminal);
                            continue;
                        }
                        if (tag == DesktopProtocol.TerminalReady || tag == DesktopProtocol.ClipboardReady)
                        {
                            string key = DesktopProtocol.ReadTerminalKey(stream);
                            if (tag == DesktopProtocol.TerminalReady && key != null)
                                lock (gate) terminalNotice.Reset();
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
                        // Reconstruct before queuing. A slower decoder or UI can
                        // skip frames without losing the next update's base.
                        DesktopFrame frame = DesktopProtocol.ReadFrame(stream, tag, wireBase);
                        if (frameDelta) wireBase = frame;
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
            catch (Exception ex)
            {
                if (!connected && resumeAddress != null)
                {
                    if (identityChanged) throw new DesktopIdentityChangedException(ex);
                    throw;
                }
                if (ex is AuthenticationException)
                    StopSession(invitation ? "未能核对被控端身份，请确认使用的是本次共享的配对码。" :
                        "控制码验证失败。请核对设备和控制码后重试。");
                else if (ex is EndOfStreamException)
                    StopSession(connected ? "被控端已结束连接。" : EarlyDisconnect(), connected);
                else if (ex is IOException || ex is SocketException)
                    StopSession(connected ? "桌面连接已中断。" + ex.Message : EarlyDisconnect(), connected);
                else StopSession("桌面连接已结束。" + ex.Message);
            }
        }

        private string EarlyDisconnect()
        {
            return invitation ? "连接提前结束，请确认被控端仍在共享且本次配对码有效。" :
                "未能接入桌面。请确认共享已开启且连接未满（最多 " + DesktopProtocol.MaxViewers +
                " 人）。连续输错控制码后，请稍等一分钟再试。";
        }

        [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int memcmp(byte[] a, byte[] b, UIntPtr length);

        internal static bool SameImage(DesktopFrame previous, DesktopFrame next)
        {
            return previous != null && previous.Width == next.Width && previous.Height == next.Height &&
                previous.Jpeg.Length == next.Jpeg.Length &&
                memcmp(previous.Jpeg, next.Jpeg, new UIntPtr((uint)next.Jpeg.Length)) == 0;
        }

        // Every JPEG is a full frame. The reader and decoder can each replace an
        // unconsumed frame without building latency when decoding or painting falls behind.
        private void DecodeFrames(ViewerInputQueue channel)
        {
            Size previousSize = Size.Empty;
            try
            {
                using (DesktopJpegDecoder decoder = new DesktopJpegDecoder())
                {
                    while (true)
                    {
                        DesktopFrame frame, previous;
                        Bitmap spare;
                        long sequence;
                        lock (gate)
                        {
                            while (!stopped && channel == inputs && pendingDecode == null) Monitor.Wait(gate);
                            if (stopped || channel != inputs) return;
                            frame = pendingDecode;
                            previous = latestAgentFrame;
                            sequence = receivedFrames;
                            pendingDecode = null;
                            spare = spareBitmap;
                            spareBitmap = null;
                        }
                        // Skip identical keepalives, but advance the sequence so that
                        // a newly negotiated pointer can appear over an unchanged base.
                        Bitmap image = SameImage(previous, frame) ? null : decoder.Decode(frame, spare);
                        lock (gate)
                        {
                            if (stopped || channel != inputs)
                            {
                                if (image != null) image.Dispose();
                                else if (spare != null) spare.Dispose();
                                return;
                            }
                            if (image == null) RecycleLocked(spare);
                            decodedFrame = sequence;
                            if (image != null)
                            {
                                RecycleLocked(pendingDisplay);
                                pendingDisplay = image;
                                latestAgentFrame = frame;
                                Monitor.PulseAll(gate);
                                if (image.Size != previousSize)
                                {
                                    previousSize = image.Size;
                                    message = image.Width + " × " + image.Height;
                                }
                            }
                            else if (pendingPointer == null) continue;
                            if (displayPosted) continue;
                            displayPosted = true;
                        }
                        BeginInvoke(new MethodInvoker(DisplayLatest));
                    }
                }
            }
            catch (Exception ex) { StopSession("无法显示桌面画面。" + ex.Message, false, channel); }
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
                var channel = inputs;
                pipe = new DesktopPipeServer((name, args) => RunAgentTool(channel, name, args));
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

        private object RunAgentTool(ViewerInputQueue channel, string name, Dictionary<string, object> arguments)
        {
            DesktopFrame frame;
            FileTransfer files;
            string target;
            lock (gate)
            {
                if (channel != inputs || stopped || !desktopApproved)
                    throw new InvalidOperationException("当前桌面会话尚未获准或已断开。");
                target = address;
                frame = latestAgentFrame;
                files = transfers;
                if (name == "desktop_info" && arguments != null && arguments.Count == 0)
                {
                    var info = sessionInfo.Describe(access);
                    if (recovery != null) info["device_id"] = recovery.Device;
                    return info;
                }
                if (access.ViewOnly && name != "desktop_screenshot" && name != "desktop_transfer_status")
                    throw new InvalidOperationException("当前仅可观看，后加入的用户全部退出后将自动获得控制权。");
                if (!access.CanManage && (name == "desktop_upload_file" || name == "desktop_download_file"))
                    throw new InvalidOperationException("仅最后加入的控制端可发起文件传输。");
            }
            // The decoded frame's JPEG is immutable. Encoding a large screenshot
            // must leave the reader and decoder free to publish the next frame.
            return DesktopAgentActions.Run(name, arguments, target, frame, channel, files,
                (click, timeout) => ObserveClick(channel, click, timeout));
        }

        private object ObserveClick(ViewerInputQueue channel, DesktopInput[] click, int timeout)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            DesktopFrame before = null, observed = null;
            // Start comparing only after the release has left the input queue.
            channel.EnqueueAgent(click, delegate {
                lock (gate) { if (channel == inputs) before = latestAgentFrame; Monitor.PulseAll(gate); }
            });
            while (true)
            {
                lock (gate)
                {
                    if (stopped || channel != inputs) throw new InvalidOperationException("观察画面时桌面已断开，请核对操作结果。");
                    if (access.ViewOnly) throw new InvalidOperationException("桌面控制权已转交，请核对点击结果。");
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
                if (SameImage(before, observed)) continue;
                // Let the UI paint following the cursor move. Return the freshest frame.
                int settle = Math.Min(150, timeout - (int)clock.ElapsedMilliseconds);
                if (settle > 0) Thread.Sleep(settle);
                lock (gate)
                {
                    if (stopped || channel != inputs) throw new InvalidOperationException("观察画面时桌面已断开，请核对操作结果。");
                    observed = latestAgentFrame ?? observed;
                }
                return DesktopAgentActions.Picture(observed, "changed", "已观察到新画面，请核对点击结果。");
            }
        }

        private void WriteInputs(Stream stream, ViewerInputQueue channel)
        {
            try
            {
                while (channel.WaitForInput())
                    lock (writeGate) channel.WriteNext(stream);
            }
            catch (Exception ex) { StopSession("无法向被控端发送键鼠操作。" + ex.Message, true, channel); }
        }

        private void StopSession(string reason, bool interrupted = false, ViewerInputQueue channel = null)
        {
            TcpClient connection;
            AgentTerminalWindow terminal;
            FileTransfer files;
            DesktopPipeServer pipe;
            lock (gate)
            {
                if (stopped || (channel != null && channel != inputs)) return;
                stopped = true;
                recovering = interrupted && recovery != null && !closing;
                if (recovering)
                {
                    disconnectedAt = DateTime.Now;
                    outage.Restart();
                }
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
                message = recovering ? RecoveryStatus("正在重新查找被控端…") : reason;
                connection = client;
                client = null;
                files = transfers;
                transfers = null;
                inputs.Stop();
                pendingDecode = null;
                pendingPointer = null;
                pendingPerformance = null;
                pendingPresence = null;
                Monitor.PulseAll(gate);
                if (pendingDisplay != null)
                {
                    pendingDisplay.Dispose();
                    pendingDisplay = null;
                }
                if (spareBitmap != null) { spareBitmap.Dispose(); spareBitmap = null; }
            }
            // Closing the socket also cancels a pending connect, TLS handshake, read, or write.
            if (connection != null) connection.Close();
            RevokeTerminal(terminal);
            if (pipe != null) pipe.Dispose();
            if (files != null) files.Dispose();
            try { BeginInvoke((Action)delegate { if (!IsDisposed && !Disposing) RefreshStatus(); }); }
            catch (InvalidOperationException) { }
        }

        private static void RevokeTerminal(AgentTerminalWindow terminal)
        {
            if (terminal == null) return;
            terminal.Revoke();
            try { terminal.BeginInvoke((Action)terminal.Close); }
            catch (InvalidOperationException) { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                TcpClient attempt;
                lock (gate)
                {
                    closing = true;
                    recovering = false;
                    attempt = stopped ? client : null;
                    Monitor.PulseAll(gate);
                }
                if (attempt != null) attempt.Close();
                StopSession("已断开连接。");
                statusRefresh.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
