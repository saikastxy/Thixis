using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace LanDesktop.Direct
{
    // Unlike terminals, the clipboard stays with the highest-priority desktop.
    internal sealed class AttachedClipboard : IDisposable
    {
        private readonly Process helper;
        private readonly Action stopped;
        public AttachedClipboard(string local, string peer, string key, Action stopped)
        {
            this.stopped = stopped;
            helper = Process.Start(new ProcessStartInfo(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "LanTerminal.exe"),
                "clipboard-host-attached " + local + " " + peer) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            });
            try
            {
                TerminalPairingDialog.WriteCode(helper, key);
                Task<string> ready = helper.StandardOutput.ReadLineAsync();
                if (!ready.Wait(5000) || ready.Result == null ||
                    !ready.Result.StartsWith("等待剪贴板连接：", StringComparison.Ordinal))
                    throw new IOException("无法启动剪贴板，请检查 TCP 45835。");
                helper.BeginErrorReadLine();
                // Drain subsequent status lines without retaining session history.
                Task.Run(async delegate {
                    try { while (await helper.StandardOutput.ReadLineAsync().ConfigureAwait(false) != null) { } }
                    catch (IOException) { }
                    catch (InvalidOperationException) { }
                });
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            try
            {
                try { helper.StandardInput.Close(); }
                catch (IOException) { }
                if (!helper.WaitForExit(2000))
                {
                    helper.Kill();
                    // Kill is asynchronous. Do not race the next listener's bind.
                    helper.WaitForExit(2000);
                }
            }
            catch (IOException) { }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            finally { helper.Dispose(); stopped(); }
        }
    }

    internal sealed class HostTerminalWindow : AcrylicWindow
    {
        private readonly string address;
        private readonly Label status = new Label { AutoSize = true, MaximumSize = new Size(510, 0) };
        private readonly Button start = new AcrylicButton { Primary = true, Text = "开启终端", AutoSize = true };
        private readonly Button allow = new AcrylicButton { Text = "允许此连接", AutoSize = true, Visible = false };
        private readonly Button deny = new AcrylicButton { Text = "拒绝", AutoSize = true, Visible = false };
        private string request;
        private int count;
        private readonly Button stop = new AcrylicButton { Danger = true, Text = "结束终端", AutoSize = true, Enabled = false };
        private Process helper;
        private bool stopping;
        public bool WaitingForApproval { get { return request != null; } }
        public event Action ApprovalStateChanged;

        public HostTerminalWindow(string localAddress, Action manageSsh, Action openClipboard, Func<bool> routeViewerClick)
        {
            address = localAddress;
            Text = "远程终端 · 被控端";
            Font = new Font("Microsoft YaHei UI", 10);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96, 96);
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(570, 285);
            MinimumSize = new Size(520, 330);
            var panel = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(23), ColumnCount = 1, RowCount = 5 };
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int row = 0; row < panel.RowCount; row++)
                panel.RowStyles.Add(row == 3 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
            Controls.Add(panel);
            panel.Controls.Add(new Label { AutoSize = true, Text = "本机局域网地址　" + (address ?? "未选择网卡") }, 0, 0);
            panel.Controls.Add(new Label { AutoSize = true, Text = "允许后，对方可用当前账号运行命令。结束终端将撤销所有授权。" }, 0, 1);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = Padding.Empty };
            actions.Margin = new Padding(0, 12, 0, 8);
            actions.Controls.AddRange(new Control[] { start, allow, deny, stop });
            panel.Controls.Add(actions, 0, 2);
            panel.Controls.Add(status, 0, 3);
            var advanced = new LinkLabel { AutoSize = true, Text = "配置 SSH 终端（系统服务 / agent）" };
            advanced.LinkClicked += delegate { manageSsh(); };
            var links = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = Padding.Empty };
            var clipboard = new LinkLabel { AutoSize = true, Text = "打开远程剪贴板", Margin = new Padding(3, 0, 18, 0) };
            clipboard.LinkClicked += delegate { openClipboard(); };
            links.Controls.AddRange(new Control[] { clipboard, advanced });
            panel.Controls.Add(links, 0, 4);
            start.Enabled = address != null;
            status.Text = address == null ? "请在主窗口选择局域网网卡，再重新打开此窗口。" : "终端已关闭。";
            start.Click += delegate { if (!routeViewerClick()) StartSession(); };
            allow.Click += delegate { Answer(true); };
            deny.Click += delegate { Answer(false); };
            stop.Click += delegate { EndSession(); };
            FormClosing += delegate { EndSession(); };
        }

        public void ShowConnectionHint(string hint) { status.Text = hint; }

        private void SetRequest(string id)
        {
            request = id;
            if (ApprovalStateChanged != null) ApprovalStateChanged();
            if (IsDisposed || Disposing) return;
            allow.Visible = deny.Visible = id != null;
            if (id == null) ShowCount();
        }

        private void ShowCount()
        {
            if (request == null && !stopping)
                status.Text = "终端已开启　·　当前连接 " + count + " / 8\r\n新连接需要在此允许。Agent 同一授权窗口内的后续任务可直接运行。";
        }

        private void Answer(bool approved)
        {
            if (request == null || helper == null || stopping) return;
            string id = request;
            SetRequest(null);
            try { helper.StandardInput.WriteLine((approved ? "y " : "n ") + id); }
            catch (IOException) { EndSession(); }
            catch (InvalidOperationException) { EndSession(); }
        }

        private void EndSession()
        {
            if (helper == null || stopping) return;
            stopping = true;
            SetRequest(null);
            stop.Enabled = false;
            try { helper.StandardInput.Close(); } catch (IOException) { }
            status.Text = "正在结束终端…";
        }

        private void ReadStatus(string line)
        {
            string[] parts = line.Split('\t');
            uint id, ip;
            if (parts.Length == 3 && parts[0] == "REQUEST" && UInt32.TryParse(parts[1], out id) &&
                Controller.Ipv4.TryParse(parts[2], out ip) && Controller.Ipv4.PrivatePrefix(ip) != 0)
            {
                SetRequest(parts[1]);
                status.Text = "允许 " + Controller.Ipv4.Format(ip) + " 以当前账号运行命令？\r\n请确认这是你信任的控制端。";
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                Activate();
                deny.Focus();
            }
            else if (parts.Length == 2 && parts[0] == "END" && request == parts[1]) SetRequest(null);
            else if (line.StartsWith("终端已开启　", StringComparison.Ordinal)) ShowCount();
            else if (line.StartsWith("终端连接数　", StringComparison.Ordinal) &&
                Int32.TryParse(line.Substring("终端连接数　".Length), out count)) ShowCount();
        }

        private async void StartSession()
        {
            if (helper != null || address == null) return;
            count = 0;
            var info = new ProcessStartInfo(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "LanTerminal.exe"), "host-direct " + address) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            start.Enabled = false;
            stopping = false;
            status.Text = "正在开启终端…";
            try
            {
                using (Process process = Process.Start(info))
                {
                    helper = process;
                    stop.Enabled = true;
                    Task<string> error = process.StandardError.ReadToEndAsync();
                    string line;
                    while ((line = await process.StandardOutput.ReadLineAsync()) != null)
                        if (!stopping && !IsDisposed) ReadStatus(line);
                    string detail = (await error).Trim();
                    if (WaitingForApproval) SetRequest(null);
                    if (!IsDisposed) status.Text = detail.Length == 0 || stopping ? "本次终端已结束。" : detail;
                }
            }
            catch (Exception ex)
            {
                if (!IsDisposed) status.Text = "无法启动终端，请确认已解压完整发布包。" + ex.Message;
            }
            finally
            {
                helper = null;
                if (WaitingForApproval) SetRequest(null);
                if (!IsDisposed)
                {
                    stop.Enabled = false;
                    start.Enabled = true;
                }
            }
        }
    }
}
