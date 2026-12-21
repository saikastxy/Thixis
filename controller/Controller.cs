using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net.NetworkInformation;
using System.Security;
using System.Threading;
using System.Windows.Forms;
using LanDesktop.Direct;

namespace LanDesktop.Controller
{
    internal sealed class ControllerForm : AcrylicWindow
    {
        private static readonly Color Ink = Thixis.Ink, Muted = Thixis.Muted, Accent = Thixis.Accent;
        private readonly Label manualHint = MakeLabel("在被控端的「共享网络」中查看本机地址。", 9.5f, Muted, false);
        private readonly ListWell listing = new ListWell();
        private readonly TextBox address = new TextBox();
        private readonly TextBox account = new TextBox();
        private readonly TextBox pairing = new TextBox();
        private readonly RadioButton currentDesktop;
        private readonly ListBox devices = new ListBox();
        private readonly DeviceNotice emptyList = new DeviceNotice();
        private readonly Field addressField, accountField, pairingField;
        private readonly Label targetLabel = MakeLabel("", 10, Ink, true);
        private readonly LinkLabel switchEntry = new LinkLabel();
        private readonly LinkLabel refreshDevices = new LinkLabel();
        private readonly CheckBox invitation = new AcrylicCheckBox();
        private readonly System.Windows.Forms.Timer discoveryTimer = new System.Windows.Forms.Timer { Interval = 8000 };
        private int searchVersion;
        private bool manual, searching, replacingDevices;
        private readonly Label credentialLabel = MakeLabel("", 10, Ink, true);
        private readonly Button connect = new AcrylicButton("", Glyph.Connect, true);
        private readonly Button refreshNetworks = new AcrylicButton("刷新网段", Glyph.None) { AutoSize = true, Margin = Padding.Empty };
        private readonly TableLayoutPanel networkRow = new TableLayoutPanel();
        private readonly LinkLabel certificate = new LinkLabel();
        private readonly Label networks = new Label();
        private readonly Label status = new Label();
        private readonly ErrorProvider errors = new ErrorProvider();
        private readonly ToolTip details = new ToolTip();
        private ClipboardWindow clipboardWindow;

        public ControllerForm()
        {
            var card = MainLayout("控制端", status);
            errors.ContainerControl = this;
            errors.BlinkStyle = ErrorBlinkStyle.NeverBlink;
            card.RowCount = 8;
            foreach (int height in new[] { 48, 43, 0, 33, 29, 46, 64, 34 })
                card.RowStyles.Add(height == 0 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.Absolute, height));
            var modes = new SegmentBar("当前桌面", Glyph.Desktop, "多人独立桌面", Glyph.Users);
            currentDesktop = modes.First;
            card.Controls.Add(modes, 0, 0);

            var targetHeader = Thixis.Row(100, 0, 0);
            targetHeader.Controls.Add(targetLabel, 0, 0);
            foreach (LinkLabel link in new[] { refreshDevices, switchEntry })
            {
                link.Anchor = AnchorStyles.Right;
                link.AutoSize = true;
                link.LinkColor = Accent;
                link.Margin = new Padding(12, 0, 0, 0);
            }
            refreshDevices.Text = "刷新设备";
            refreshDevices.LinkClicked += delegate { RefreshNetworks(); StartSearch(true); };
            switchEntry.LinkClicked += delegate { manual = !manual; SetMode(); };
            targetHeader.Controls.Add(refreshDevices, 1, 0);
            targetHeader.Controls.Add(switchEntry, 2, 0);
            card.Controls.Add(targetHeader, 0, 1);
            Panel targetBox = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 3) };
            SetInput(address, 255, "被控端 IPv4 地址");
            addressField = new Field(address, Glyph.Network, "例如 192.168.1.20") { Dock = DockStyle.Top, Height = 46 };
            devices.BorderStyle = BorderStyle.None;
            devices.DrawMode = DrawMode.OwnerDrawFixed;
            devices.ItemHeight = 38;
            devices.DrawItem += DrawDevice;
            devices.AccessibleName = "局域网设备";
            devices.Dock = DockStyle.Fill;
            devices.IntegralHeight = false;
            devices.SelectedIndexChanged += delegate
            {
                if (replacingDevices) return;
                pairing.Clear();
                account.Clear();
                ClearSelectionError();
            };
            devices.DoubleClick += delegate
            {
                if (devices.SelectedItem != null) (currentDesktop.Checked ? pairing : account).Focus();
            };
            listing.Controls.Add(devices);
            listing.Controls.Add(emptyList);
            targetBox.Controls.AddRange(new Control[] { manualHint, addressField, listing });
            manualHint.Visible = false;
            card.Controls.Add(targetBox, 0, 2);
            card.Controls.Add(credentialLabel, 0, 4);
            Panel credentials = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
            SetInput(account, 256, "共享账户名");
            SetInput(pairing, 100, "控制码");
            pairing.UseSystemPasswordChar = true;
            accountField = new Field(account, Glyph.Users, "输入账号，或稍后在登录窗口填写");
            pairingField = new Field(pairing, Glyph.Key, "输入被控端的控制码");
            credentials.Controls.AddRange(new Control[] { accountField, pairingField });
            card.Controls.Add(credentials, 0, 5);

            networkRow.ColumnCount = 2;
            networkRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            networkRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            networkRow.Dock = DockStyle.Fill;
            networkRow.Margin = new Padding(0);
            networks.Dock = DockStyle.Fill;
            networks.ForeColor = Muted;
            networks.AutoEllipsis = true;
            networks.TextAlign = ContentAlignment.MiddleLeft;
            networks.Margin = new Padding(0);
            networkRow.Controls.Add(networks, 0, 0);
            refreshNetworks.Click += delegate { RefreshNetworks(); };
            networkRow.Controls.Add(refreshNetworks, 1, 0);
            invitation.Text = "使用一次性配对码";
            invitation.AutoSize = true;
            invitation.Location = new Point(3, 6);
            invitation.CheckedChanged += delegate { pairing.Clear(); SetCredentialLabel(); };
            Panel options = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0) };
            options.Controls.AddRange(new Control[] { invitation, networkRow });
            invitation.BringToFront();
            card.Controls.Add(options, 0, 3);

            FlowLayoutPanel helpRow = new FlowLayoutPanel();
            helpRow.Dock = DockStyle.Fill;
            helpRow.Margin = new Padding(0);
            certificate.AutoSize = true;
            certificate.LinkColor = Accent;
            certificate.Margin = new Padding(0, 7, 0, 0);
            certificate.LinkClicked += delegate
            {
                if (currentDesktop.Checked)
                    MessageBox.Show(this, "在被控电脑上打开 Host.exe，设置控制码并开启桌面共享。回到这里，选择局域网设备并输入同一个控制码。\r\n\r\n列表为空时，可以点“手动输入 IP”连接。使用一次性邀请或连接旧版 Host 时，在手动连接页面勾选“使用一次性配对码”。", "连接被控设备");
                else ShowCertificateHelp();
            };
            helpRow.Controls.Add(certificate);
            var projects = new LinkLabel { Text = "Agent 项目", AutoSize = true, LinkColor = Accent,
                Margin = new Padding(16, 7, 0, 0) };
            projects.LinkClicked += delegate
            {
                var selected = devices.SelectedItem as DiscoveredHost;
                string initial = FromList ? (selected == null ? null : selected.Address) : address.Text;
                AgentWorkspace.Open(this, new ControllerProjectWindow(initial));
            };
            helpRow.Controls.Add(projects);
            LinkLabel agent = new LinkLabel();
            agent.AutoSize = true;
            agent.Text = "Agent 接入指南";
            agent.LinkColor = Accent;
            agent.Margin = new Padding(16, 7, 0, 0);
            agent.LinkClicked += delegate { OpenAgentGuide(); };
            helpRow.Controls.Add(agent);
            LinkLabel ssh = new LinkLabel { Text = "已有 SSH 服务", AutoSize = true, LinkColor = Accent,
                Margin = new Padding(16, 7, 0, 0) };
            ssh.LinkClicked += delegate {
                errors.Clear();
                uint target;
                if (!TryReadTarget(out target)) return;
                new SshTerminal(Ipv4.Format(target)).Show(this);
            };
            helpRow.Controls.Add(ssh);
            card.Controls.Add(helpRow, 0, 7);

            connect.Click += delegate { Connect(); };
            Button terminal = new AcrylicButton("远程终端", Glyph.Terminal);
            details.SetToolTip(terminal, "连接交互终端，或将多台设备的终端添加到 Agent 协作窗口。");
            terminal.Click += delegate
            {
                DiscoveredHost selected = devices.SelectedItem as DiscoveredHost;
                string initial = FromList ? (selected == null ? null : selected.Address) : address.Text;
                if (TerminalLauncher.Open(this, initial))
                    Report("正在连接被控端终端。", false);
            };
            var actions = Thixis.Row(44, 27, 29);
            Button clipboard = new AcrylicButton("远程剪贴板", Glyph.Clipboard);
            clipboard.Click += delegate {
                DiscoveredHost selected = devices.SelectedItem as DiscoveredHost;
                OpenClipboard(FromList ? (selected == null ? null : selected.Address) : address.Text);
            };
            foreach (Button action in new[] { connect, terminal, clipboard })
            {
                action.Dock = DockStyle.Fill;
                action.Margin = new Padding(action == connect ? 0 : 9, 15, 0, 1);
                actions.Controls.Add(action);
            }
            card.Controls.Add(actions, 0, 6);
            AcceptButton = connect;
            currentDesktop.CheckedChanged += delegate { manual = false; SetMode(); };
            SetMode();
            Shown += delegate
            {
                RefreshNetworks();
                StartSearch(true);
                discoveryTimer.Start();
                pairing.Focus();
            };
            discoveryTimer.Tick += delegate { if (ActiveForm == this) StartSearch(false); };
            FormClosed += delegate { searchVersion++; discoveryTimer.Dispose(); errors.Dispose(); details.Dispose(); };
        }

        private bool FromList { get { return !manual; } }
        private bool WithInvitation { get { return currentDesktop.Checked && manual && invitation.Checked; } }

        private void SetCredentialLabel()
        {
            credentialLabel.Text = !currentDesktop.Checked ? "共享账户名（也可在登录窗口填写）" :
                WithInvitation ? "被控端显示的一次性配对码" : "控制码";
            pairing.AccessibleName = WithInvitation ? "一次性配对码" : "控制码";
            pairingField.SetHint("输入被控端的" + pairing.AccessibleName);
        }

        private void SetMode()
        {
            bool direct = currentDesktop.Checked;
            searchVersion++;
            searching = false;
            errors.Clear();
            pairing.Clear();
            account.Clear();
            listing.Visible = FromList;
            emptyList.Visible = false;
            addressField.Visible = manualHint.Visible = !FromList;
            if (manual) Brand.State("手动连接", Accent);
            targetLabel.Text = FromList ? (direct ? "局域网设备" : "可登录独立桌面的电脑") : "被控端 IPv4 地址";
            switchEntry.Text = manual ? "返回设备列表" : "手动输入 IP";
            refreshDevices.Visible = FromList;
            refreshDevices.Enabled = true;
            invitation.Visible = direct && manual;
            networkRow.Visible = !direct || FromList;
            refreshNetworks.Visible = !direct && manual;
            pairingField.Visible = direct;
            accountField.Visible = !direct;
            SetCredentialLabel();
            certificate.Text = direct ? "如何连接被控设备" : "如何核对被控端证书";
            certificate.AccessibleName = certificate.Text;
            connect.Text = direct ? "连接当前桌面" : "登录独立桌面";
            Report(direct ? (manual ? "输入被控端的局域网地址和对应的控制码或配对码。" :
                "选择已开始共享的电脑，输入它的控制码即可连接。") :
                (manual ? "输入被控端地址和共享账户名，密码在远程桌面登录窗口填写。" :
                "选择电脑，使用在该被控端登记的共享账户登录。密码在远程桌面窗口填写。"), false);
            if (FromList)
            {
                devices.Items.Clear();
                ShowEmptyList(SearchMessage);
                if (IsHandleCreated && Visible) StartSearch(true);
            }
        }

        private string SearchMessage
        {
            get { return currentDesktop.Checked ? "正在查找已开启共享的设备…" : "正在查找提供独立桌面的电脑…"; }
        }

        private void ShowEmptyList(string message)
        {
            emptyList.Text = message;
            if (FromList) Brand.State(searching ? "正在查找" : devices.Items.Count == 0 ? "未发现设备" :
                devices.Items.Count + " 台设备在线", devices.Items.Count == 0 ? Muted : Thixis.Ready);
            emptyList.Visible = FromList && devices.Items.Count == 0;
            if (emptyList.Visible) emptyList.BringToFront();
        }

        private void ClearSelectionError()
        {
            if (!FromList || devices.SelectedItem == null || errors.GetError(devices).Length == 0) return;
            errors.SetError(devices, "");
            Report(currentDesktop.Checked ? "已选择设备，输入它的控制码即可连接。" :
                "已选择电脑，请用该被控端登记的共享账户登录。", false);
        }

        private void StartSearch(bool requested)
        {
            if (!FromList || searching) return;
            searching = true;
            int version = ++searchVersion;
            DiscoveryMode mode = currentDesktop.Checked ? DiscoveryMode.CurrentDesktop : DiscoveryMode.IndependentDesktop;
            refreshDevices.Enabled = false;
            if (requested) ShowEmptyList(SearchMessage);
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<DiscoveredHost> found = null;
                string failure = null;
                try { found = LanDiscovery.Search(mode); }
                catch (Exception ex) { failure = "查找设备失败。" + ex.Message; }
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        if (version != searchVersion || IsDisposed) return;
                        searching = false;
                        refreshDevices.Enabled = true;
                        if (failure != null)
                        {
                            ApplyDevices(new List<DiscoveredHost>());
                            ShowEmptyList(failure);
                            return;
                        }
                        ApplyDevices(found);
                        ShowEmptyList(currentDesktop.Checked ? "未发现设备。请在被控端开始共享，或手动输入 IP。" :
                            "未发现独立桌面。请在被控端启用多人独立桌面，或手动输入 IP。");
                    });
                }
                catch (InvalidOperationException) { }
            });
        }

        private bool SameDeviceList(List<DiscoveredHost> found)
        {
            if (found.Count != devices.Items.Count) return false;
            for (int i = 0; i < found.Count; i++)
            {
                DiscoveredHost listed = (DiscoveredHost)devices.Items[i];
                if (!SameDevice(listed, found[i])) return false;
            }
            return true;
        }

        private static bool SameDevice(DiscoveredHost a, DiscoveredHost b)
        {
            return a.Address == b.Address && a.Name == b.Name && a.WindowsAccounts == b.WindowsAccounts;
        }

        private void ApplyDevices(List<DiscoveredHost> found)
        {
            if (SameDeviceList(found)) return;
            DiscoveredHost previous = devices.SelectedItem as DiscoveredHost;
            devices.BeginUpdate();
            replacingDevices = true;
            try
            {
                devices.Items.Clear();
                foreach (DiscoveredHost host in found)
                {
                    int index = devices.Items.Add(host);
                    if (previous != null && SameDevice(previous, host))
                        devices.SelectedIndex = index;
                }
                if (previous != null && devices.SelectedIndex < 0)
                {
                    pairing.Clear();
                    account.Clear();
                }
                if (previous == null && found.Count == 1) devices.SelectedIndex = 0;
            }
            finally { replacingDevices = false; devices.EndUpdate(); }
            ClearSelectionError();
        }

        private sealed class DeviceNotice : Control
        {
            public DeviceNotice()
            {
                BackColor = Thixis.Input;
                Dock = DockStyle.Fill;
                DoubleBuffered = true;
                ResizeRedraw = true;
                AccessibleRole = AccessibleRole.StaticText;
            }
            protected override void OnTextChanged(EventArgs e)
            {
                base.OnTextChanged(e);
                AccessibleName = Text;
                Invalidate();
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                float s = e.Graphics.DpiX / 96;
                var g = e.Graphics;
                float x = Width / 2f, y = Height / 2f - 13 * s;
                bool roomy = Height >= 68 * s;
                if (roomy)
                {
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    using (var wash = new SolidBrush(Thixis.Selection))
                        g.FillEllipse(wash, x - 20 * s, y - 20 * s, 40 * s, 40 * s);
                    Art.Icon(g, Glyph.Desktop, x - 13 * s, y - 12 * s, 26 * s, Accent);
                }
                int top = roomy ? (int)(y + 21 * s) : 0;
                TextRenderer.DrawText(g, Text, Font, new Rectangle(0, top, Width, Height - top), Muted,
                    TextFormatFlags.NoPrefix | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
            }
        }

        private void DrawDevice(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0) return;
            var host = (DiscoveredHost)devices.Items[e.Index];
            Graphics g = e.Graphics;
            float s = g.DpiX / 96;
            Rectangle r = e.Bounds;
            bool selected = (e.State & DrawItemState.Selected) != 0;
            using (var background = new SolidBrush(Thixis.Input)) g.FillRectangle(background, r);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            if (selected)
                Art.Tile(g, Rectangle.Inflate(r, -1, -1), 4 * s, Thixis.Selection, Thixis.Line, s);
            float y = r.Top + r.Height / 2f;
            Art.Icon(g, Glyph.Desktop, 12 * s, y - 10 * s, 20 * s, Accent);
            var flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix;
            TextRenderer.DrawText(g, host.Name, Font, new Rectangle((int)(40 * s), r.Top,
                Math.Max(1, r.Width - (int)(230 * s)), r.Height), Ink, flags);
            TextRenderer.DrawText(g, host.Address, Font, new Rectangle(r.Width - (int)(185 * s), r.Top,
                (int)(140 * s), r.Height), Muted, flags | TextFormatFlags.Right);
            if (selected) Art.Icon(g, Glyph.Check, r.Right - 31 * s, y - 10 * s, 20 * s, Thixis.Teal);
            if (devices.Focused) e.DrawFocusRectangle();
        }

        private static Label MakeLabel(string text, float size, Color color, bool bold)
        {
            Label label = new Label();
            label.Text = text;
            label.Font = new Font("Microsoft YaHei UI", size, bold ? FontStyle.Bold : FontStyle.Regular);
            label.ForeColor = color;
            label.TextAlign = ContentAlignment.MiddleLeft;
            label.Dock = DockStyle.Fill;
            label.Margin = new Padding(0);
            return label;
        }

        private static void SetInput(TextBox input, int maxLength, string name)
        {
            input.Font = new Font("Microsoft YaHei UI", 10.5f);
            input.MaxLength = maxLength;
            input.Margin = new Padding(0, 1, 0, 5);
            input.AccessibleName = name;
        }

        private void SetNetworks(NetworkSnapshot snapshot)
        {
            networks.Text = "直连网段　" + snapshot.Describe();
            details.SetToolTip(networks, networks.Text);
        }

        private void RefreshNetworks()
        {
            try { SetNetworks(NetworkSnapshot.Read()); }
            catch (NetworkInformationException ex) { NetworkError(ex); }
            catch (UnauthorizedAccessException ex) { NetworkError(ex); }
            catch (SecurityException ex) { NetworkError(ex); }
        }

        private void NetworkError(Exception ex)
        {
            networks.Text = "网卡信息暂时不可用";
            Report("读取本机网络失败。" + ex.Message, true);
        }

        private void ShowCertificateHelp()
        {
            MessageBox.Show(this,
                "请从被控端管理员处取得证书指纹和对应算法。\r\n\r\n" +
                "遇到证书警告时，选择“查看证书”，在“详细信息”中查看指纹。Windows 的“指纹”通常使用 SHA-1。若只拿到 SHA-256，可在“详细信息”中将证书导出为 DER 格式，再用 certutil -hashfile 证书文件.cer SHA256 计算。\r\n\r\n" +
                "逐位比对相同算法的指纹，忽略空格和大小写。指纹不同或无法核实时，请取消连接。证书更新后请向管理员重新核对。",
                "核对被控端身份", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void Report(string message, bool failed)
        {
            status.Text = message;
            status.ForeColor = failed ? Thixis.Alert : Muted;
            details.SetToolTip(status, message);
        }

        private void OpenAgentGuide()
        {
            string guide = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "agent", "CONNECT.md");
            if (!File.Exists(guide))
            {
                Report("请解压完整发布包，Agent 接入指南位于 agent\\CONNECT.md。", true);
                return;
            }
            try
            {
                using (Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"),
                    "\"" + guide + "\"") { UseShellExecute = false })) { }
            }
            catch (Win32Exception) { Report("请使用文本编辑器打开 " + guide, true); }
        }

        private void InvalidInput(Control field, string message)
        {
            errors.SetIconAlignment(field, ErrorIconAlignment.MiddleRight);
            errors.SetIconPadding(field, field == devices ? -24 : 4);
            errors.SetError(field, message);
            Report(message, true);
            field.Focus();
        }

        private bool TryReadTarget(out uint target)
        {
            DiscoveredHost selected = devices.SelectedItem as DiscoveredHost;
            target = 0;
            if (FromList && selected == null)
            {
                InvalidInput(devices, "请先选择一台被控设备，或点击“手动输入 IP”。");
                return false;
            }
            if (!Ipv4.TryParse(FromList ? selected.Address : address.Text, out target) || Ipv4.PrivatePrefix(target) == 0)
            {
                InvalidInput(FromList ? (Control)devices : address, "请输入完整的私有 IPv4 地址，例如 192.168.1.20。");
                return false;
            }
            return true;
        }

        private void OpenClipboard(string target)
        {
            target = (target ?? "").Trim();
            if (clipboardWindow != null)
            {
                if (target.Length == 0 || !clipboardWindow.IsIdle)
                {
                    clipboardWindow.Activate();
                    if (target.Length != 0 && clipboardWindow.Target != target)
                        MessageBox.Show(clipboardWindow, "剪贴板仍在连接 " + clipboardWindow.Target +
                            "。切换设备前请先停止当前同步。", "远程剪贴板");
                    return;
                }
                clipboardWindow.Close();
            }
            var viewer = DesktopViewer.FindTrusted(target);
            clipboardWindow = new ClipboardWindow(false, target, viewer == null ? null : viewer.ClipboardService);
            clipboardWindow.FormClosed += delegate { clipboardWindow = null; };
            clipboardWindow.Show(this);
        }

        private void Connect()
        {
            errors.Clear();
            uint target;
            if (!TryReadTarget(out target)) return;
            DiscoveredHost selected = devices.SelectedItem as DiscoveredHost;
            bool direct = currentDesktop.Checked;
            string credential;
            try { credential = !direct ? RdpProfile.LoginAccount(account.Text,
                    FromList && selected.WindowsAccounts ? selected.Name : null) :
                WithInvitation ? DesktopProtocol.NormalizeCode(pairing.Text) : ControlCode.Validate(pairing.Text); }
            catch (ArgumentException ex)
            {
                InvalidInput(direct ? pairing : account, ex.Message);
                return;
            }

            try
            {
                NetworkSnapshot snapshot = NetworkSnapshot.Read();
                SetNetworks(snapshot);
                if (!snapshot.CanConnect(target))
                {
                    InvalidInput(FromList ? (Control)devices : address, "被控端须位于本机直连网段内，请检查地址和当前网络。");
                    return;
                }
                if (direct)
                {
                    new DesktopViewer(Ipv4.Format(target), credential, WithInvitation, OpenClipboard).Show(this);
                    pairing.Clear();
                    Report("已打开当前桌面窗口，可在窗口中查看连接状态。", false);
                    return;
                }
                Rectangle area = Screen.FromControl(this).WorkingArea;
                string content = RdpProfile.Build(target, credential, Math.Min(area.Width - 80, 1600), Math.Min(area.Height - 120, 1000));
                Launch(content);
                Report("已打开 " + Ipv4.Format(target) + " 的远程桌面窗口，请在该窗口中完成登录。", false);
            }
            catch (NetworkInformationException ex) { NetworkError(ex); }
            catch (Win32Exception ex) { Report("无法启动 Windows 远程桌面。" + ex.Message, true); }
            catch (IOException ex) { Report("无法创建连接文件。" + ex.Message, true); }
            catch (UnauthorizedAccessException ex) { Report("访问被拒绝。" + ex.Message, true); }
            catch (SecurityException ex) { Report("系统阻止了连接。" + ex.Message, true); }
            catch (InvalidOperationException ex) { Report("无法打开远程桌面。" + ex.Message, true); }
        }

        private static void Launch(string content)
        {
            string executable = Path.Combine(Environment.SystemDirectory, "mstsc.exe");
            if (!File.Exists(executable))
                throw new InvalidOperationException("请安装 Windows 系统组件“远程桌面连接”。");
            string file = RdpProfile.Write(content);
            Process process;
            try
            {
                process = Process.Start(new ProcessStartInfo(executable, "\"" + file + "\"") { UseShellExecute = false });
            }
            catch
            {
                RdpProfile.Delete(file);
                throw;
            }
            if (process == null) return;
            // MSTSC 可能委派给现有进程，留出读取配置的时间。窗口提前关闭时，后续连接会清理过期文件。
            ThreadPool.QueueUserWorkItem(delegate {
                using (process)
                {
                    try { process.WaitForExit(); }
                    catch (Win32Exception) { return; }
                }
                Thread.Sleep(30000);
                RdpProfile.Delete(file);
            });
        }

        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new ControllerForm());
        }
    }
}
