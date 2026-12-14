using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace LanDesktop.Direct
{
    internal sealed class HostTerminalWindow : AcrylicWindow
    {
        private readonly string address;
        private readonly Label status = new Label { AutoSize = true, MaximumSize = new Size(510, 0) };
        private readonly Button start = new AcrylicButton { Primary = true, Text = "设置配对码并开启终端", AutoSize = true };
        private readonly Button stop = new AcrylicButton { Danger = true, Text = "结束终端", AutoSize = true, Enabled = false };
        private Process helper;
        private bool stopping;
        public bool ChoosingPairingCode { get; private set; }
        public event Action PairingDialogChanged;

        public HostTerminalWindow(string localAddress, Action manageSsh, Action openClipboard, Func<bool> routeViewerClick)
        {
            address = localAddress;
            Text = "远程终端 · 被控端";
            Font = new Font("Microsoft YaHei UI", 10);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96, 96);
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(550, 235);
            MinimumSize = new Size(480, 280);
            var panel = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(23), ColumnCount = 1, RowCount = 5 };
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int row = 0; row < panel.RowCount; row++)
                panel.RowStyles.Add(row == 3 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
            Controls.Add(panel);
            panel.Controls.Add(new Label { AutoSize = true, Text = "本机局域网地址　" + (address ?? "未选择网卡") }, 0, 0);
            panel.Controls.Add(new Label { AutoSize = true, Text = "控制端输入此地址和本机设置的配对码，即可使用当前账号的 PowerShell。" }, 0, 1);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = Padding.Empty };
            actions.Margin = new Padding(0, 12, 0, 8);
            actions.Controls.AddRange(new Control[] { start, stop });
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
            stop.Click += delegate { EndSession(); };
            FormClosing += delegate { EndSession(); };
        }

        public void ShowConnectionHint(string hint) { status.Text = hint; }

        private void SetChoosingCode(bool value)
        {
            ChoosingPairingCode = value;
            if (PairingDialogChanged != null) PairingDialogChanged();
        }

        private void EndSession()
        {
            if (helper == null || stopping) return;
            stopping = true;
            stop.Enabled = false;
            try { helper.StandardInput.Close(); } catch (IOException) { }
            status.Text = "正在结束终端…";
        }

        private void ReadStatus(string line)
        {
            if (line.StartsWith("终端已开启　", StringComparison.Ordinal) || line == "等待终端连接。")
                status.Text = "终端已开启，等待控制端输入配对码。";
            else if (line.StartsWith("终端已连接　", StringComparison.Ordinal))
                status.Text = line + "。点击“结束终端”可断开并停止共享。";
        }

        private async void StartSession()
        {
            if (helper != null || address == null) return;
            string code;
            SetChoosingCode(true);
            try
            {
                using (var dialog = new TerminalPairingDialog(true, address, true))
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    code = dialog.Code;
                }
            }
            finally { SetChoosingCode(false); }
            var info = new ProcessStartInfo(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "LanTerminal.exe"), "host-gui " + address) {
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
                    try { TerminalPairingDialog.WriteCode(process, code); }
                    catch { process.StandardInput.Close(); throw; }
                    finally { code = null; }
                    stop.Enabled = true;
                    Task<string> error = process.StandardError.ReadToEndAsync();
                    string line;
                    while ((line = await process.StandardOutput.ReadLineAsync()) != null)
                        if (!stopping && !IsDisposed) ReadStatus(line);
                    string detail = (await error).Trim();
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
                if (!IsDisposed)
                {
                    stop.Enabled = false;
                    start.Enabled = true;
                }
            }
        }
    }
}
