using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using LanDesktop.Controller;
using Microsoft.Win32;

namespace LanDesktop.Direct
{
    internal static class DesktopHost
    {
        public static bool Run()
        {
            using (HostWindow window = new HostWindow())
            {
                Application.Run(window);
                return window.ConfigureIndependent;
            }
        }
    }

    internal static class HostCodeSettings
    {
        private const string Key = @"Software\LanDesktop\Host";

        public static string Load(out string autoStartNetwork)
        {
            autoStartNetwork = null;
            using (RegistryKey settings = Registry.CurrentUser.OpenSubKey(Key))
            {
                byte[] saved = settings == null ? null : settings.GetValue("ControlCode") as byte[];
                if (saved == null) return "";
                byte[] plain = ProtectedData.Unprotect(saved, null, DataProtectionScope.CurrentUser);
                try
                {
                    string code = ControlCode.Validate(Encoding.UTF8.GetString(plain));
                    autoStartNetwork = settings.GetValue("AutoStartNetwork") as string;
                    return code;
                }
                finally { Array.Clear(plain, 0, plain.Length); }
            }
        }

        public static void DisableAutoStart()
        {
            using (RegistryKey settings = Registry.CurrentUser.OpenSubKey(Key, true))
                if (settings != null) settings.DeleteValue("AutoStartNetwork", false);
        }

        public static void Save(string code, string autoStartNetwork)
        {
            byte[] plain = Encoding.UTF8.GetBytes(code);
            try
            {
                byte[] saved = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
                using (RegistryKey settings = Registry.CurrentUser.CreateSubKey(Key))
                {
                    settings.DeleteValue("AutoStartNetwork", false);
                    settings.SetValue("ControlCode", saved, RegistryValueKind.Binary);
                    if (autoStartNetwork != null)
                        settings.SetValue("AutoStartNetwork", autoStartNetwork, RegistryValueKind.String);
                }
            }
            finally { Array.Clear(plain, 0, plain.Length); }
        }
    }

    internal sealed class HostWindow : AcrylicWindow
    {
        private const string Title = "Thixis · 被控端";
        private const string OfferPrefix = "有文件待接收 · ";
        private static readonly Color Ink = Thixis.Ink, Accent = Thixis.Accent;
        private readonly ComboBox networks = new NetworkPicker();
        private readonly SegmentBar mode = new SegmentBar("控制码直连", Glyph.Key, "一次性配对码", Glyph.Shield);
        private readonly TextBox pairing = new TextBox();
        private readonly Field codeField;
        private readonly Label codeLabel = new Label(), status = new Label();
        private readonly Button refresh = new AcrylicButton("刷新", Glyph.Refresh);
        private readonly AcrylicButton codeAction = new AcrylicButton("显示", Glyph.Eye);
        private readonly Button start = new AcrylicButton("共享桌面和 Agent", Glyph.Share, true);
        private readonly Button stop = new AcrylicButton("停止桌面和 Agent", Glyph.Stop) { Danger = true };
        private readonly Button allow = new AcrylicButton("允许控制", Glyph.Check, true);
        private readonly Button decline = new AcrylicButton("拒绝", Glyph.None) { Danger = true };
        private readonly Button files = new AcrylicButton("文件传输", Glyph.Folder);
        private readonly LinkLabel independent = new LinkLabel();
        private readonly LinkLabel projects = new LinkLabel { Text = "Agent 项目", AutoSize = true, Margin = new Padding(0, 7, 18, 0) };
        private readonly ProjectSharing projectSharing = new ProjectSharing();
        private HostProjectWindow projectWindow;
        private readonly CheckBox autoStart = new AcrylicCheckBox {
            Text = "下次打开被控端时自动开始共享" };
        private readonly Timer timer = new Timer { Interval = 400 };
        private readonly Timer presenceTimer = new Timer { Interval = 100 };
        private readonly DesktopEdgeOverlay desktopEdge = new DesktopEdgeOverlay();
        private HostShare share;
        private bool waitingForNetwork;
        private readonly System.Diagnostics.Stopwatch projectRetry = new System.Diagnostics.Stopwatch();
        private FileTransfer activeFiles;
        private FileTransferWindow fileWindow;
        // Read by the capture thread. Only the UI thread creates or destroys window handles.
        private volatile IntPtr transferWindowHandle;
        public IntPtr TransferWindowHandle { get { return transferWindowHandle; } }
        private Guid notifiedOffer;
        private string editableCode = "";
        private string pendingPeer;
        private string connectedPeer;
        private bool registered;
        private bool updatingAutoStart;
        private bool localDialogOpen;
        private bool overwriteDialogOpen;
        private HostTerminalWindow terminalWindow;
        private ClipboardWindow clipboardWindow;
        public bool ConfigureIndependent { get; private set; }
        private bool Legacy { get { return mode.Second.Checked; } }

        [DllImport("wtsapi32.dll")]
        private static extern bool WTSRegisterSessionNotification(IntPtr window, uint flags);
        [DllImport("wtsapi32.dll")]
        private static extern bool WTSUnRegisterSessionNotification(IntPtr window);
        [StructLayout(LayoutKind.Sequential)]
        private struct FlashInfo
        {
            public uint Size;
            public IntPtr Window;
            public uint Flags, Count, Timeout;
        }
        [DllImport("user32.dll")]
        private static extern bool FlashWindowEx(ref FlashInfo info);

        private sealed class NetworkPicker : ComboBox
        {
            public NetworkPicker()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                    ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint, true);
                SelectedIndexChanged += delegate { Invalidate(); };
                DropDownClosed += delegate { Invalidate(); };
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                float s = g.DpiX / 96;
                g.Clear(BackColor);
                var area = new Rectangle(0, 0, Math.Max(1, Width - (int)(26 * s)), Height);
                TextRenderer.DrawText(g, SelectedIndex < 0 ? "未选择局域网网卡" : Text, Font, area,
                    Enabled && SelectedIndex >= 0 ? Ink : Thixis.Muted, TextFormatFlags.VerticalCenter |
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis |
                    TextFormatFlags.NoPrefix);
                g.TranslateTransform(Width - 12 * s, Height / 2f);
                g.RotateTransform(90);
                Art.Icon(g, Glyph.Collapse, -8 * s, -8 * s, 16 * s, Accent);
            }
        }

        private sealed class InterfaceItem
        {
            public readonly LanSubnet Local;
            public InterfaceItem(LanSubnet local) { Local = local; }
            public override string ToString()
            {
                return Ipv4.Format(Local.Address) + "    " + Local.AdapterName + "  （" +
                    Ipv4.Format(Local.Network) + "/" + Local.Prefix + "）";
            }
        }

        public HostWindow()
        {
            var panel = MainLayout("被控端", status);
            panel.RowCount = 9;
            foreach (int height in new[] { 48, 43, 46, 38, 46, 36, 0, 64, 34 })
                panel.RowStyles.Add(height == 0 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.Absolute, height));
            mode.AccessibleName = "连接方式";
            panel.Controls.Add(mode, 0, 0);
            var networkLabel = LabelText("共享网络　·　" + Environment.MachineName);
            networkLabel.Font = new Font(Font, FontStyle.Bold);
            networkLabel.UseMnemonic = false;
            panel.Controls.Add(networkLabel, 0, 1);
            networks.DropDownStyle = ComboBoxStyle.DropDownList;
            networks.AccessibleName = "共享网络";
            refresh.Click += delegate { RefreshInterfaces(); };
            panel.Controls.Add(InputRow(new Field(networks, Glyph.Network, ""), refresh), 0, 2);

            mode.Second.CheckedChanged += delegate
            {
                if (Legacy)
                {
                    editableCode = pairing.Text;
                    autoStart.Checked = false;
                }
                Idle(Legacy ? "开始共享后会生成一次性配对码。" : "开始共享后，控制端可以在设备列表中找到本机。");
            };
            codeLabel.Dock = DockStyle.Fill;
            codeLabel.Margin = Padding.Empty;
            codeLabel.Font = new Font(Font, FontStyle.Bold);
            codeLabel.TextAlign = ContentAlignment.MiddleLeft;
            panel.Controls.Add(codeLabel, 0, 3);
            pairing.Font = new Font(Font.FontFamily, 10.5f);
            codeField = new Field(pairing, Glyph.Key, "");
            codeAction.Click += delegate { ShowOrCopyCode(); };
            panel.Controls.Add(InputRow(codeField, codeAction), 0, 4);

            var options = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
            autoStart.Location = new Point(3, 7);
            autoStart.CheckedChanged += delegate { AutoStartChanged(); };
            var oneTimeHint = LabelText("邀请 5 分钟内有效，每次控制请求都需要你在本机确认。");
            oneTimeHint.ForeColor = Thixis.Muted;
            options.Controls.AddRange(new Control[] { autoStart, oneTimeHint });
            oneTimeHint.Visible = Legacy;
            mode.Second.CheckedChanged += delegate { oneTimeHint.Visible = Legacy; };
            panel.Controls.Add(options, 0, 5);

            var permissions = LabelText("");
            Action explain = delegate {
                permissions.Text = (Legacy ? "临时控制者可操作桌面、添加只读项目并收发文件。" :
                    "持控制码者可完全操作桌面，管理项目读写、终端、剪贴板和文件覆盖。") +
                    "\r\nAgent 文件夹　" + FileTransfer.HostAgentRoot;
            };
            explain();
            mode.Second.CheckedChanged += delegate { explain(); };
            permissions.UseMnemonic = false;
            permissions.AutoEllipsis = true;
            permissions.ForeColor = Thixis.Muted;
            permissions.Font = new Font(Font.FontFamily, 9.5f);
            permissions.Padding = new Padding(32, 0, 0, 0);
            permissions.Paint += delegate(object sender, PaintEventArgs e) {
                float s = e.Graphics.DpiX / 96f;
                Art.Icon(e.Graphics, Glyph.Shield, 3 * s, permissions.Height / 2f - 11 * s, 21 * s, Accent);
            };
            panel.Controls.Add(permissions, 0, 6);

            start.Click += delegate { StartSharing(); };
            stop.Click += delegate { StopSharing(projectSharing.Server != null && projectSharing.KeepAfterDesktop ?
                "桌面共享已停止，Agent 项目仍在共享。" : "桌面和 Agent 共享已停止。"); };
            allow.Click += delegate { Answer(true); };
            decline.Click += delegate { Answer(false); };
            files.Click += delegate { OpenFiles(); };
            var terminal = new AcrylicButton("远程终端", Glyph.Terminal);
            terminal.Click += delegate { OpenTerminal(); };
            var clipboard = new AcrylicButton("远程剪贴板", Glyph.Clipboard);
            clipboard.Click += delegate { OpenClipboard(); };

            var actions = Thixis.Row(44, 27, 29);
            var sharing = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, 15, 0, 1) };
            start.Dock = stop.Dock = DockStyle.Fill;
            sharing.Controls.AddRange(new Control[] { start, stop });
            actions.Controls.Add(sharing, 0, 0);
            foreach (Button action in new Button[] { terminal, clipboard })
            {
                action.Dock = DockStyle.Fill;
                action.Margin = new Padding(9, 15, 0, 1);
                actions.Controls.Add(action);
            }
            panel.Controls.Add(actions, 0, 7);
            independent.Text = "配置多人独立桌面";
            independent.AutoSize = true;
            independent.Margin = new Padding(0, 7, 0, 0);
            independent.LinkClicked += delegate { ConfigureIndependent = true; Close(); };

            var tools = new FlowLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, WrapContents = false };
            foreach (Button action in new[] { allow, decline, files })
            {
                action.Size = new Size(action == files ? 222 : 126, 34);
                action.Margin = new Padding(0, 0, 8, 0);
                tools.Controls.Add(action);
            }
            projects.LinkClicked += delegate { OpenProjects(); };
            projectSharing.Changed += ProjectsChanged;
            tools.Controls.Add(projects);
            tools.Controls.Add(independent);
            panel.Controls.Add(tools, 0, 8);
            Idle("");
            Shown += delegate
            {
                RefreshInterfaces();
                try
                {
                    string network;
                    editableCode = HostCodeSettings.Load(out network);
                    pairing.Text = editableCode;
                    if (!String.IsNullOrEmpty(network))
                    {
                        SetAutoStartChecked(true);
                        foreach (InterfaceItem item in networks.Items)
                        {
                            if (ReadIdentity(item) != network) continue;
                            networks.SelectedItem = item;
                            StartSharing();
                            return;
                        }
                        status.Text = "上次共享的网络或地址已变更。请核对网络后手动开始共享。";
                    }
                }
                catch (Exception) { status.Text = "未能读取上次的控制码，请重新设置。"; }
                if (pairing.Text.Length == 0) pairing.Focus(); else start.Focus();
            };
            presenceTimer.Tick += delegate { RefreshPresence(); };
            timer.Tick += delegate {
                if (share != null) share.CheckLocalState();
                CheckSharedNetwork();
                if (projectSharing.Server != null && (projectSharing.Server.Stopped || !HostDesktop.Available()))
                {
                    StopAllSharing("共享已停止，请检查本机桌面和网络。");
                    return;
                }
                RefreshOfferNotice();
            };
            FormClosing += delegate {
                projectSharing.Changed -= ProjectsChanged;
                if (projectWindow != null) projectWindow.Close();
                projectSharing.Dispose();
                timer.Stop();
                ClearPresence();
                if (terminalWindow != null) terminalWindow.Close();
                if (clipboardWindow != null) clipboardWindow.Close();
                if (share != null) share.Stop("窗口已关闭。");
            };
            FormClosed += delegate { timer.Dispose(); presenceTimer.Dispose(); desktopEdge.Dispose(); };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            registered = WTSRegisterSessionNotification(Handle, 0);
        }
        protected override void OnHandleDestroyed(EventArgs e)
        {
            if (registered) WTSUnRegisterSessionNotification(Handle);
            registered = false;
            base.OnHandleDestroyed(e);
        }
        protected override void WndProc(ref Message m)
        {
            long change = m.WParam.ToInt64();
            if ((m.Msg == 0x02b1 && (change == 2 || change == 4 || change == 6 || change == 7)) ||
                (m.Msg == 0x0218 && change == 4))
            {
                const string reason = "本地会话已锁定、切换或挂起，共享已停止。";
                StopAllSharing(reason);
            }
            base.WndProc(ref m);
        }

        private static Label LabelText(string title)
        {
            return new Label { Text = title, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty };
        }
        private static TableLayoutPanel InputRow(Field input, Button action)
        {
            var row = Thixis.Row(100, -108);
            action.Dock = DockStyle.Fill;
            action.Margin = new Padding(9, 0, 0, 0);
            row.Controls.Add(input, 0, 0);
            row.Controls.Add(action, 1, 0);
            return row;
        }

        private void RefreshInterfaces()
        {
            InterfaceItem previous = networks.SelectedItem as InterfaceItem;
            networks.Items.Clear();
            try
            {
                int preferred = -1, retained = -1;
                foreach (LanSubnet subnet in NetworkSnapshot.Read().Subnets)
                {
                    int index = networks.Items.Add(new InterfaceItem(subnet));
                    if (preferred < 0 && subnet.HasGateway) preferred = index;
                    if (previous != null && previous.Local.InterfaceIndex == subnet.InterfaceIndex &&
                        previous.Local.Address == subnet.Address) retained = index;
                }
                if (networks.Items.Count != 0)
                    networks.SelectedIndex = retained >= 0 ? retained : Math.Max(0, preferred);
                status.Text = networks.Items.Count == 0 ? "没有可用的直连私有 IPv4 网卡。连接局域网后请刷新。" :
                    "已选中本机的局域网地址。使用多张网卡时，可在上方切换。";
            }
            catch (Exception ex) { status.Text = "无法读取本机网卡。" + ex.Message; }
            start.Enabled = networks.SelectedItem != null;
        }

        private void SetLocalDialogOpen(bool value)
        {
            localDialogOpen = value;
            UpdateInputPermission();
        }

        private bool AcceptsProjectInput(IntPtr tag)
        {
            return tag == IntPtr.Zero || (share != null && share.IsCurrentInput(tag));
        }

        private bool AcceptsManagementInput(IntPtr tag)
        {
            return tag == IntPtr.Zero || (share != null && share.IsTrustedInput(tag));
        }

        private void OpenProjects()
        {
            if (!AcceptsProjectInput(HostInput.RemoteMessageTag()))
            {
                status.Text = "请在当前桌面连接中重新打开「Agent 项目」。";
                return;
            }
            if (projectWindow != null)
            {
                if (projectWindow.WindowState == FormWindowState.Minimized) projectWindow.WindowState = FormWindowState.Normal;
                projectWindow.Activate();
                return;
            }
            var network = networks.SelectedItem as InterfaceItem;
            if (network == null) { status.Text = "请先选择项目共享使用的局域网网卡。"; return; }
            projectWindow = new HostProjectWindow(network.Local, projectSharing, SetLocalDialogOpen,
                AcceptsProjectInput, AcceptsManagementInput);
            projectWindow.FormClosed += delegate
            {
                projectWindow = null;
                if (!projectSharing.WithDesktop) projectSharing.Stop();
                UpdateProjectState();
            };
            UpdateProjectState();
            projectWindow.Show();
        }

        private void UpdateProjectState()
        {
            bool active = projectSharing.Server != null;
            if (!active && projectWindow == null) projectSharing.ForgetProjects();
            // One network selection applies to both listeners and to the address in the editor.
            networks.Enabled = refresh.Enabled = share == null && !active && projectWindow == null;
            independent.Visible = share == null && !active;
            timer.Enabled = active || share != null;
            projects.Text = !active ? (projectSharing.WithDesktop ? "Agent 项目 · 已暂停" : "Agent 项目") : projectSharing.Projects.Count == 0 ?
                "Agent 项目 · 已开启，添加文件夹" : "Agent 项目 · 共享中 (" + projectSharing.Projects.Count + ")";
            start.Text = active ? "开始桌面共享" : "共享桌面和 Agent";
            stop.Text = active && projectSharing.KeepAfterDesktop ? "停止桌面共享" : "停止桌面和 Agent";
            if (share == null)
            {
                Brand.State(active ? "仅共享 Agent" : "未共享", active ? Thixis.Ready : Thixis.Muted);
                Text = active ? Title + " · 仅共享 Agent 项目" : Title;
            }
        }

        private void ProjectsChanged()
        {
            UpdateProjectState();
            if (share != null || projectSharing.WithDesktop) return;
            status.ForeColor = Thixis.Muted;
            status.Text = projectSharing.Server == null ? "Agent 项目共享已停止。" :
                "仅共享 Agent 项目。开启桌面共享不会中断现有项目连接。";
        }

        private void UpdateInputPermission()
        {
            if (share != null) share.SetLocalDialogOpen(localDialogOpen || overwriteDialogOpen ||
                (terminalWindow != null && terminalWindow.WaitingForApproval) ||
                (clipboardWindow != null && clipboardWindow.WaitingForApproval));
        }

        private void OpenClipboard()
        {
            if (clipboardWindow != null) { clipboardWindow.Activate(); return; }
            InterfaceItem selected = networks.SelectedItem as InterfaceItem;
            clipboardWindow = new ClipboardWindow(true, selected == null ? null : Ipv4.Format(selected.Local.Address));
            clipboardWindow.ApprovalStateChanged += UpdateInputPermission;
            clipboardWindow.FormClosed += delegate { clipboardWindow = null; UpdateInputPermission(); };
            clipboardWindow.Show(this);
        }

        private void OpenTerminal()
        {
            if (RouteTerminalClickToViewer()) return;
            if (terminalWindow != null) { terminalWindow.Activate(); return; }
            InterfaceItem selected = networks.SelectedItem as InterfaceItem;
            terminalWindow = new HostTerminalWindow(selected == null ? null : Ipv4.Format(selected.Local.Address),
                ShowTerminalSetup, OpenClipboard, RouteTerminalClickToViewer);
            terminalWindow.ApprovalStateChanged += UpdateInputPermission;
            terminalWindow.FormClosed += delegate { terminalWindow = null; UpdateInputPermission(); };
            terminalWindow.Show(this);
        }

        private bool RouteTerminalClickToViewer()
        {
            IntPtr tag = HostInput.RemoteMessageTag();
            if (AcceptsManagementInput(tag)) return false;
            if (share == null || !share.RequestViewerTerminal(tag))
            {
                const string hint = "请在控制端桌面窗口的侧边工具栏点“终端”。";
                status.Text = hint;
                if (terminalWindow != null) terminalWindow.ShowConnectionHint(hint);
            }
            return true;
        }

        private void ShowTerminalSetup()
        {
            InterfaceItem selected = networks.SelectedItem as InterfaceItem;
            HostShare currentShare = share;
            SetLocalDialogOpen(true);
            try
            {
                using (HostTerminalSetup dialog = new HostTerminalSetup(
                    selected == null ? null : selected.Local, connectedPeer, currentShare != null && Legacy))
                    dialog.ShowDialog(terminalWindow);
            }
            finally { SetLocalDialogOpen(false); }
        }

        private void ShowOrCopyCode()
        {
            if (!Legacy)
            {
                pairing.UseSystemPasswordChar = !pairing.UseSystemPasswordChar;
                codeAction.Symbol = pairing.UseSystemPasswordChar ? Glyph.Eye : Glyph.Hidden;
                codeAction.Text = pairing.UseSystemPasswordChar ? "显示" : "隐藏";
                return;
            }
            if (pairing.Text.Length == 0) return;
            try { Clipboard.SetText(pairing.Text); }
            catch (ExternalException) { status.Text = "剪贴板暂不可用，可在配对码框中选中并复制。"; }
        }

        private string WaitingMessage()
        {
            if (share.Discoverable)
                return "等待连接。在控制端选择「" + Environment.MachineName + "」，输入控制码即可连接。";
            return "自动发现暂不可用。在控制端手动输入 " +
                Ipv4.Format(((InterfaceItem)networks.SelectedItem).Local.Address) + " 和控制码即可连接。";
        }

        // The accept worker owns the sockets. Follow its current binding from
        // the UI thread so project grants and the editor move together.
        private void CheckSharedNetwork()
        {
            LanSubnet local;
            if (share == null || !stop.Enabled || !share.TryGetBinding(out local)) return;
            var selected = (InterfaceItem)networks.SelectedItem;
            if (local == null)
            {
                if (waitingForNetwork) return;
                waitingForNetwork = true;
                autoStart.Enabled = false;
                ClearPresence();
                connectedPeer = null;
                SetFiles(null);
                projectSharing.RebindDesktop(null);
                Text = "Thixis · 等待原网络恢复 · " + Environment.MachineName;
                Brand.State("等待网络", Thixis.Muted);
                status.Text = "共享已暂停，等待原网络恢复。两分钟后仍未恢复将停止共享。";
                return;
            }
            bool restored = waitingForNetwork || selected.Local != local;
            if (!restored && projectSharing.Server != null && !projectSharing.Server.Stopped) return;
            if (!restored && projectSharing.Server == null && projectRetry.IsRunning &&
                projectRetry.ElapsedMilliseconds < 10000) return;
            if (restored)
            {
                waitingForNetwork = false;
                autoStart.Enabled = true;
                networks.Items[networks.SelectedIndex] = new InterfaceItem(local);
                if (projectWindow != null) projectWindow.UpdateNetwork(local);
                if (connectedPeer == null)
                {
                    Text = "Thixis · 正在共享 · " + Environment.MachineName;
                    Brand.State("等待连接", Accent);
                    status.Text = "原网络已恢复，当前地址 " + Ipv4.Format(local.Address) + "。" + WaitingMessage();
                }
            }
            try
            {
                projectSharing.RebindDesktop(local, share.ProjectNetwork(local));
                projectRetry.Reset();
            }
            catch (Exception ex)
            {
                projectRetry.Restart();
                status.Text = "项目共享暂未恢复，稍后重试。" + ex.Message;
            }
        }

        private static string ReadIdentity(InterfaceItem item)
        {
            return item == null ? null : TrustedNetwork.StartupIdentity(item.Local);
        }

        private void SetAutoStartChecked(bool value)
        {
            updatingAutoStart = true;
            try { autoStart.Checked = value; }
            finally { updatingAutoStart = false; }
        }

        private void SaveControlSettings()
        {
            string network = autoStart.Checked ? ReadIdentity((InterfaceItem)networks.SelectedItem) : null;
            HostCodeSettings.Save(editableCode, network);
            if (autoStart.Checked && network == null)
            {
                SetAutoStartChecked(false);
                status.Text += "　无法核对网络身份，下次需手动开始共享。";
            }
        }

        private void AutoStartChanged()
        {
            if (updatingAutoStart) return;
            try
            {
                if (!autoStart.Checked) HostCodeSettings.DisableAutoStart();
                else if (share != null) SaveControlSettings();
                else status.Text = "开始桌面共享后将记住此网络。下次打开被控端时会自动共享桌面和 Agent。";
            }
            catch (Exception)
            {
                SetAutoStartChecked(!autoStart.Checked);
                status.Text = "未能保存自动共享设置。";
            }
        }

        private void StartSharing()
        {
            InterfaceItem item = networks.SelectedItem as InterfaceItem;
            if (share != null || item == null) return;
            try
            {
                if (!Legacy) editableCode = ControlCode.Validate(pairing.Text);
                projectSharing.Start(item.Local, true);
                share = new HostShare(this, item.Local, Legacy ? null : editableCode);
                UpdateInputPermission();
                share.Start();
                pairing.Text = Legacy ? share.Invitation : editableCode;
                pairing.ReadOnly = true;
                pairing.UseSystemPasswordChar = !Legacy;
                codeAction.Text = Legacy ? "复制" : "显示";
                codeAction.Enabled = true;
                start.Visible = false;
                stop.Visible = stop.Enabled = true;
                networks.Enabled = refresh.Enabled = mode.Enabled = false;
                AcceptButton = null;
                Text = "Thixis · 正在共享 · " + Environment.MachineName;
                Brand.State("等待连接", Accent);
                status.Text = Legacy ? "请把地址和一次性配对码交给控制端。邀请 5 分钟内有效，收到请求后请在此确认。" : WaitingMessage();
                if (!Legacy)
                {
                    try { SaveControlSettings(); }
                    catch (Exception) { status.Text += "　未能保存控制码，下次打开需重新输入。"; }
                }
            }
            catch (Exception ex)
            {
                if (share != null) share.Stop("未能开始共享。");
                share = null;
                projectSharing.EndDesktop();
                if (!Legacy) editableCode = pairing.Text;
                Idle("无法开始共享。" + ex.Message);
            }
        }

        private void Idle(string message)
        {
            waitingForNetwork = false;
            autoStart.Enabled = true;
            projectRetry.Reset();
            ClearPresence();
            SetFiles(null);
            pairing.UseSystemPasswordChar = !Legacy;
            pairing.ReadOnly = Legacy;
            pairing.MaxLength = Legacy ? 80 : 64;
            pairing.Text = Legacy ? "" : editableCode;
            pairing.AccessibleName = Legacy ? "一次性配对码" : "控制码";
            codeLabel.Text = Legacy ? "一次性配对码" : "控制码（8–64 个字符）";
            codeAction.Symbol = Legacy ? Glyph.Copy : Glyph.Eye;
            codeField.SetHint(Legacy ? "开始共享后自动生成" : "设置 8–64 个字符的控制码，本机会记住");
            autoStart.Visible = !Legacy;
            codeAction.Text = Legacy ? "复制" : "显示";
            codeAction.Enabled = !Legacy;
            start.Visible = true;
            start.Enabled = networks.SelectedItem != null;
            stop.Visible = allow.Visible = decline.Visible = false;
            mode.Enabled = true;
            AcceptButton = start;
            UpdateProjectState();
            status.ForeColor = Thixis.Muted;
            status.Text = message;
            pendingPeer = null;
            connectedPeer = null;
        }

        private void StopSharing(string reason)
        {
            if (share == null) return;
            share.Stop(reason);
            ClearPresence();
            projectSharing.EndDesktop();
            SetFiles(null);
            Brand.State("正在停止", Thixis.Muted);
            stop.Enabled = false;
            pairing.Clear();
            codeAction.Enabled = false;
            allow.Visible = decline.Visible = false;
            status.Text = reason;
        }

        private void StopAllSharing(string reason)
        {
            if (share == null && projectSharing.Server == null) return;
            projectSharing.Stop();
            if (share != null) StopSharing(reason);
            else status.Text = reason;
        }

        private void Answer(bool accept)
        {
            if (share == null || pendingPeer == null) return;
            bool accepted = share.Answer(accept);
            allow.Visible = decline.Visible = false;
            Brand.State(accepted ? "正在接入" : "请求结束", Accent);
            status.Text = accepted ? "正在接入控制端…" : "控制请求已拒绝或过期。";
            pendingPeer = null;
        }

        private void Dispatch(HostShare source, Action update)
        {
            try { BeginInvoke((Action)delegate { if (share == source && !IsDisposed) update(); }); }
            catch (InvalidOperationException) { }
        }

        public void ShowRequest(HostShare source, string address)
        {
            Dispatch(source, delegate
            {
                if (!stop.Enabled) return;
                Brand.State("请求控制", Thixis.Alert);
                pendingPeer = address;
                pairing.Clear();
                codeAction.Enabled = false;
                status.Text = address + " 请求控制当前桌面。请在 30 秒内确认。";
                status.ForeColor = Accent;
                allow.Visible = decline.Visible = true;
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                Activate();
                decline.Focus();
            });
        }

        public IDisposable StartAttachedService(HostShare source, uint local, uint peer, string key, bool clipboard,
            IntPtr owner, out Task exited)
        {
            exited = null;
            string name = clipboard ? "剪贴板" : "终端";
            try
            {
                if (!clipboard)
                {
                    var terminal = SharedTerminalHost.Open(Ipv4.Format(local), Ipv4.Format(peer), key);
                    exited = terminal.Exited;
                    return terminal;
                }
                var service = new AttachedClipboard(Ipv4.Format(local), Ipv4.Format(peer), key, delegate {
                    Dispatch(source, delegate { if (source.IsServiceOwner(owner)) UpdateClipboard(false); });
                });
                Dispatch(source, delegate { if (source.IsServiceOwner(owner)) UpdateClipboard(true); });
                return service;
            }
            catch (Exception ex)
            {
                Dispatch(source, delegate {
                    if (stop.Enabled && connectedPeer != null && (!clipboard || source.IsServiceOwner(owner)))
                        status.Text = "无法开启" + name + "。" + ex.Message;
                });
                return null;
            }
        }

        private bool sharingClipboard;
        private int viewerCount;

        private void RefreshPresence()
        {
            if (share == null || !stop.Enabled || connectedPeer == null) { ClearPresence(); return; }
            DesktopPresence state = share.PollPresence();
            if (state.Connected == 0) { ClearPresence(); return; }
            Brand.Connected(state);
            desktopEdge.Update(state);
        }

        private void ClearPresence()
        {
            presenceTimer.Stop();
            desktopEdge.Update(null);
        }

        public void RefreshTerminals(HostShare source)
        {
            Dispatch(source, delegate { if (stop.Enabled && connectedPeer != null) ShowDesktopState(); });
        }

        private void UpdateClipboard(bool active)
        {
            sharingClipboard = active;
            ShowDesktopState();
        }

        private void ShowDesktopState()
        {
            int terminals = share.TerminalCount;
            string services = "桌面" + (terminals == 0 ? "" : "、终端" + (viewerCount > 1 ? "（" + terminals + " 人）" : "")) +
                (sharingClipboard ? "、剪贴板" : "");
            string count = viewerCount + "/" + DesktopProtocol.MaxViewers + " 个控制端在线";
            Text = "Thixis · 共享" + services + " · " + count;
            status.Text = viewerCount == 1 ? connectedPeer + " 正在使用" + services + "。" :
                count + "，均可操作。发生冲突时后加入者优先，" + connectedPeer + " 优先级最高。";
        }

        public void ShowConnected(HostShare source, string address, int count, bool changed, FileTransfer transfer)
        {
            Dispatch(source, delegate
            {
                if (!stop.Enabled) return;
                connectedPeer = address;
                viewerCount = count;
                presenceTimer.Start();
                RefreshPresence();
                if (changed) sharingClipboard = false;
                status.ForeColor = Accent;
                if (!Legacy)
                {
                    pairing.UseSystemPasswordChar = true;
                    codeAction.Symbol = Glyph.Eye;
                    codeAction.Text = "显示";
                    ShowDesktopState();
                }
                else
                {
                    Text = "Thixis · 正在共享给 " + address;
                    status.Text = address + " 正在临时控制本机主屏幕。";
                }
                if (changed) SetFiles(transfer);
            });
        }

        private void SetFiles(FileTransfer transfer)
        {
            if (activeFiles != transfer && fileWindow != null) fileWindow.Close();
            activeFiles = transfer;
            files.Visible = transfer != null;
            RefreshOfferNotice();
        }

        private void OpenFiles()
        {
            if (activeFiles == null) return;
            if (fileWindow == null)
            {
                fileWindow = new FileTransferWindow(activeFiles, connectedPeer ?? "控制端", ImportProject);
                fileWindow.HandleCreated += delegate { transferWindowHandle = fileWindow.Handle; };
                fileWindow.HandleDestroyed += delegate { transferWindowHandle = IntPtr.Zero; };
                fileWindow.FormClosed += delegate { fileWindow = null; };
            }
            // This window is part of the shared desktop. Opening it must leave
            // the peer's mouse and keyboard live, including during a receive.
            fileWindow.Present(this, true);
        }

        private bool importing;

        private async void ImportProject(string zip)
        {
            if (importing) return;
            var origin = activeFiles;
            var owner = fileWindow;
            var tag = HostInput.RemoteMessageTag();
            Func<bool> current = () => !IsDisposed && origin != null && activeFiles == origin &&
                fileWindow == owner && !owner.IsDisposed && AcceptsManagementInput(tag);
            if (!current()) { status.Text = "请用桌面控制码连接后再导入项目。"; return; }
            importing = true;
            if (tag == IntPtr.Zero) SetLocalDialogOpen(true);
            try
            {
                string parent;
                using (var picker = new FolderBrowserDialog { Description = "选择项目父目录。将自动创建一层项目文件夹。" })
                {
                    if (picker.ShowDialog(owner) != DialogResult.OK || !current()) return;
                    parent = picker.SelectedPath;
                }
                using (var plan = await Task.Run(() => new ProjectArchive(zip, parent)))
                {
                    if (!current()) return;
                    string preview = plan.Target + "\r\n" + plan.Count + " 个文件　·　" +
                        FileTransferWindow.FileSize(plan.Bytes) + "\r\n\r\n";
                    try { plan.CheckTarget(projectSharing); }
                    catch (Exception ex)
                    {
                        MessageBox.Show(owner, preview + ex.Message, "项目导入冲突", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    string code = projectSharing.Server.Code;
                    if (MessageBox.Show(owner, preview + "无同名冲突。将添加为只读项目，断开现有项目连接并生成新项目码。继续吗？",
                        "导入为项目", MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2)
                        != DialogResult.OK || !current()) return;
                    owner.Text = "文件传输 · 正在解压 " + plan.Count + " 个文件…";
                    await Task.Run(() => plan.Extract());
                    if (!current()) return;
                    if (projectSharing.Server == null || projectSharing.Server.Code != code)
                        throw new InvalidOperationException("项目清单已变化，请重新预览并确认。");
                    plan.Publish(projectSharing);
                    OpenProjects();
                    status.Text = "已导入 " + plan.Count + " 个文件。项目默认只读，项目码已更新。";
                }
            }
            catch (Exception ex)
            {
                if (current()) MessageBox.Show(owner, ex.Message, "无法导入项目", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                importing = false;
                if (!owner.IsDisposed) owner.Text = "文件传输";
                if (tag == IntPtr.Zero) SetLocalDialogOpen(false);
            }
        }

        private void RefreshOfferNotice()
        {
            OverwriteRequest request = activeFiles == null ? null : activeFiles.PendingOverwrite;
            if (request != null && !overwriteDialogOpen && !localDialogOpen && Enabled)
            {
                overwriteDialogOpen = true;
                UpdateInputPermission();
                try { AgentOverwriteDialog.Ask(this, activeFiles, request, connectedPeer ?? "控制端"); }
                finally { overwriteDialogOpen = false; UpdateInputPermission(); }
            }
            FileOffer offer = activeFiles == null ? null : activeFiles.IncomingOffer;
            Guid id = offer == null ? Guid.Empty : offer.Id;
            if (id == notifiedOffer) return;
            notifiedOffer = id;
            files.Text = offer == null ? "文件传输" : "文件传输 · 有文件待接收";
            if (Text.StartsWith(OfferPrefix, StringComparison.Ordinal)) Text = Text.Substring(OfferPrefix.Length);
            if (offer == null) return;
            Text = OfferPrefix + Text;
            if (Form.ActiveForm == this && WindowState != FormWindowState.Minimized) return;
            FlashInfo flash = new FlashInfo { Size = (uint)Marshal.SizeOf(typeof(FlashInfo)), Window = Handle,
                Flags = 2, Count = 3, Timeout = 0 }; // FLASHW_TRAY only, keep the current app focused.
            FlashWindowEx(ref flash);
        }

        public void ShowFiles(HostShare source, FileTransfer transfer)
        {
            Dispatch(source, delegate { if (stop.Enabled) SetFiles(transfer); });
        }

        public void ShowWaiting(HostShare source)
        {
            Dispatch(source, delegate
            {
                if (!stop.Enabled || waitingForNetwork) return;
                ClearPresence();
                connectedPeer = null;
                SetFiles(null);
                Text = "Thixis · 正在共享 · " + Environment.MachineName;
                Brand.State("等待连接", Accent);
                status.ForeColor = Ink;
                status.Text = "控制端已断开。" + WaitingMessage();
            });
        }

        public void Finished(HostShare source, string message)
        {
            Dispatch(source, delegate
            {
                share = null;
                if (waitingForNetwork || !HostDesktop.Available()) projectSharing.Stop();
                else projectSharing.EndDesktop();
                Idle(message);
            });
        }
    }
}
