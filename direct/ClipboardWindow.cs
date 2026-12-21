using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using LanDesktop.Controller;

namespace LanDesktop.Direct
{
    internal sealed class ClipboardWindow : AcrylicWindow
    {
        private enum Stage { Idle, Connecting, Confirming, Approved, Connected, Stopping }

        private readonly bool host;
        private readonly DesktopAttachment attachment;
        private DesktopAttachment.Lease lease;
        private readonly TextBox address = new TextBox();
        private readonly Label peer = new Label();
        private readonly Label status = new Label();
        private readonly Button start = new AcrylicButton { Primary = true };
        private readonly Button allow = new AcrylicButton { Primary = true, Text = "允许同步" };
        private readonly Button reject = new AcrylicButton { Danger = true, Text = "拒绝" };
        private readonly Button send = new AcrylicButton { Text = "发送当前剪贴板" };
        private readonly Button stop = new AcrylicButton { Danger = true };
        private Stage stage;
        private Process helper;
        public bool WaitingForApproval { get; private set; }
        public bool IsIdle { get { return stage == Stage.Idle; } }
        public string Target { get { return address.Text.Trim(); } }
        public event Action ApprovalStateChanged;

        public ClipboardWindow(bool host, string initialIPv4, DesktopAttachment attachment = null)
        {
            this.host = host;
            this.attachment = attachment;
            Text = "远程剪贴板 · " + (host ? "被控端" : "控制端");
            Font = new Font("Microsoft YaHei UI", 10);
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(530, 282);
            MinimumSize = new Size(420, 300);

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(23),
                RowCount = 6, ColumnCount = 1, AutoScroll = true };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < layout.RowCount; i++)
                layout.RowStyles.Add(i == 5 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
            Controls.Add(layout);

            string caption = host ? "本机局域网 IPv4" : "被控端局域网 IPv4";
            layout.Controls.Add(new Label { Text = caption, AutoSize = true }, 0, 0);
            address.Text = initialIPv4 ?? "";
            address.AccessibleName = caption;
            address.Dock = DockStyle.Fill;
            address.ReadOnly = host || attachment != null;
            layout.Controls.Add(new Field(address, Glyph.Network, "输入局域网地址"), 0, 1);
            peer.AutoSize = true;
            peer.Margin = new Padding(3, 8, 3, 3);
            ResetPeer();
            layout.Controls.Add(peer, 0, 2);
            layout.Controls.Add(new Label { Text = "连接后，新复制的纯文本会自动双向同步。", AutoSize = true }, 0, 3);
            var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
            start.Text = host ? "等待连接" : "连接剪贴板";
            foreach (Button button in new[] { start, allow, reject, send, stop })
            {
                button.AutoSize = true;
                actions.Controls.Add(button);
            }
            layout.Controls.Add(actions, 0, 4);
            status.Dock = DockStyle.Fill;
            status.Margin = new Padding(3, 6, 3, 0);
            status.ForeColor = Thixis.Muted;
            actions.Margin = new Padding(0, 8, 0, 0);
            status.AutoEllipsis = true;
            status.Text = host ? (address.Text.Length == 0 ? "请在主窗口选择局域网网卡，再重新打开此窗口。" :
                "点击“等待连接”，然后在控制电脑上输入本机地址。") :
                attachment == null ? "请先在被控电脑的远程剪贴板窗口点击“等待连接”。" : "正在连接当前桌面…";
            layout.Controls.Add(status, 0, 5);

            start.Click += delegate { StartSession(); };
            allow.Click += delegate { Answer(true); };
            reject.Click += delegate { Answer(false); };
            send.Click += delegate { if (stage == Stage.Connected) WriteCommand("send"); };
            stop.Click += delegate { EndSession(); };
            FormClosing += delegate { EndSession(); };
            Shown += delegate {
                uint ip;
                if (!host && (attachment != null || TryGetAddress(out ip))) StartSession();
            };
            SetStage(Stage.Idle);
        }

        private void ResetPeer()
        {
            peer.Text = host ? "请仅允许你信任的控制端。" :
                attachment != null ? "沿用当前桌面授权。断开桌面后同步也会停止。" : "独立连接需被控端允许，请仅在可信局域网内使用。";
        }

        private bool TryGetAddress(out uint ip)
        {
            return Ipv4.TryParse(address.Text.Trim(), out ip) && Ipv4.PrivatePrefix(ip) != 0;
        }

        private void SetStage(Stage next)
        {
            stage = next;
            // A pending decision stays local, including the time it takes the
            // helper to stop after a refusal or cancellation.
            bool waiting = next == Stage.Stopping ? WaitingForApproval :
                host && (next == Stage.Connecting || next == Stage.Confirming || next == Stage.Approved);
            if (WaitingForApproval != waiting)
            {
                WaitingForApproval = waiting;
                if (ApprovalStateChanged != null) ApprovalStateChanged();
            }
            if (IsDisposed || Disposing) return;
            start.Visible = next == Stage.Idle;
            start.Enabled = !host || address.Text.Length > 0;
            address.ReadOnly = host || attachment != null || next != Stage.Idle;
            allow.Visible = reject.Visible = next == Stage.Confirming;
            send.Visible = next == Stage.Connected;
            stop.Visible = next != Stage.Idle;
            stop.Enabled = next != Stage.Stopping;
            stop.Text = next == Stage.Connected ? "停止同步" : "取消连接";
            AcceptButton = next == Stage.Idle ? start : null;
        }

        private void Answer(bool yes)
        {
            if (stage != Stage.Confirming) return;
            SetStage(yes ? Stage.Approved : Stage.Stopping);
            status.Text = yes ? "已允许，正在建立连接…" : "已拒绝本次连接。";
            WriteCommand(yes ? "y" : "n");
        }

        private void WriteCommand(string command)
        {
            try { helper.StandardInput.WriteLine(command); }
            catch (IOException) { EndSession(); }
            catch (InvalidOperationException) { EndSession(); }
        }

        private void CloseInput()
        {
            if (helper == null) return;
            try { helper.StandardInput.Close(); }
            catch (IOException) { }
            catch (InvalidOperationException) { }
        }

        private void ReleaseLease()
        {
            var current = lease;
            lease = null;
            if (current != null) current.Dispose();
        }

        private void EndSession()
        {
            if (stage == Stage.Idle) return;
            SetStage(Stage.Stopping);
            if (!IsDisposed && !Disposing) status.Text = "正在结束剪贴板连接…";
            CloseInput();
            ReleaseLease();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) EndSession();
            base.Dispose(disposing);
        }

        private void ReadStatus(string line)
        {
            if (stage == Stage.Stopping) return;
            if (line.StartsWith("REQUEST\t", StringComparison.Ordinal))
            {
                string[] parts = line.Split('\t');
                uint ip;
                if (!host || stage != Stage.Connecting || parts.Length != 2 ||
                    !Ipv4.TryParse(parts[1], out ip) || Ipv4.PrivatePrefix(ip) == 0)
                {
                    EndSession();
                    return;
                }
                peer.Text = "控制端　" + Ipv4.Format(ip);
                status.Text = "允许这台电脑与你同步剪贴板？请确认这是你信任的控制端。";
                SetStage(Stage.Confirming);
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                Activate();
                reject.Focus();
                return;
            }
            if (line == "READY")
            {
                if (stage != (host ? Stage.Approved : Stage.Connecting)) { EndSession(); return; }
                SetStage(Stage.Connected);
                status.Text = "剪贴板已连接。要发送连接前复制的文本，请点“发送当前剪贴板”。";
                return;
            }
            if (stage == Stage.Connecting && line.StartsWith("等待剪贴板连接：", StringComparison.Ordinal))
                status.Text = line;
            if (stage != Stage.Connected) return;
            switch (line)
            {
                case "RECEIVED": status.Text = "已更新本机剪贴板，可以粘贴。"; break;
                case "SENT": status.Text = "已发送本机剪贴板文本。"; break;
                case "READ_ERROR": status.Text = "暂时无法读取本机剪贴板，可重新复制或点“发送当前剪贴板”。"; break;
                case "WRITE_ERROR": status.Text = "暂时无法写入本机剪贴板，请让对方再次发送。"; break;
                case "NO_TEXT": status.Text = "当前剪贴板没有可发送的纯文本（上限 1 MiB）。"; break;
            }
        }

        private async void StartSession()
        {
            if (IsDisposed || Disposing || helper != null || stage != Stage.Idle) return;
            uint ip;
            if (!TryGetAddress(out ip))
            {
                status.Text = "请输入完整的局域网私有 IPv4 地址。";
                address.Focus();
                return;
            }
            string args = (host ? "clipboard-host-gui " : attachment != null ?
                "clipboard-connect-attached " : "clipboard-connect-gui ") + Ipv4.Format(ip);
            var info = new ProcessStartInfo(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "LanTerminal.exe"), args) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            SetStage(Stage.Connecting);
            status.Text = host ? "正在开启剪贴板连接…" : attachment != null ?
                "正在连接当前桌面的剪贴板…" : "正在连接，请在被控电脑上允许同步。";
            try
            {
                if (attachment != null)
                {
                    lease = await Task.Run(() => attachment.Acquire());
                    // The user may have stopped or closed the window while
                    // the desktop was starting its clipboard listener.
                    if (IsDisposed || Disposing) return;
                    if (stage == Stage.Stopping)
                    {
                        status.Text = "已取消剪贴板连接。";
                        return;
                    }
                }
                using (Process child = Process.Start(info))
                {
                    helper = child;
                    try
                    {
                        if (lease != null) TerminalPairingDialog.WriteCode(child, lease.Key);
                        Task<string> errors = child.StandardError.ReadToEndAsync();
                        string line;
                        while ((line = await child.StandardOutput.ReadLineAsync()) != null)
                            if (!IsDisposed && !Disposing) ReadStatus(line);
                        string detail = (await errors).Trim();
                        if (!IsDisposed && !Disposing)
                            status.Text = detail.Length > 0 ? detail : "本次剪贴板连接已结束。";
                    }
                    finally { CloseInput(); }
                }
            }
            catch (Exception ex)
            {
                if (!IsDisposed && !Disposing)
                    status.Text = stage == Stage.Stopping ? "已取消剪贴板连接。" :
                        "无法打开远程剪贴板。" + ex.GetBaseException().Message;
            }
            finally
            {
                helper = null;
                ReleaseLease();
                if (!IsDisposed && !Disposing) ResetPeer();
                SetStage(Stage.Idle);
            }
        }
    }
}
