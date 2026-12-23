using System;
using System.Diagnostics;
using System.IO;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using LanDesktop.Direct;

namespace LanDesktop.Controller
{
    internal static class TerminalLauncher
    {
        public static bool Open(Form owner, string initialAddress, bool fixedAddress = false)
        {
            // Two windows can target the same IP with distinct lifetimes. Bind
            // the toolbar to its own desktop, and keep the dialog's selected grant.
            DesktopViewer selected = null;
            DesktopAttachment selectedGrant = null;
            var original = fixedAddress ? owner as DesktopViewer : null;
            var originalGrant = original == null ? null : original.TerminalService;
            using (var dialog = new TerminalPairingDialog(initialAddress, fixedAddress, delegate(string target) {
                selected = fixedAddress ? owner as DesktopViewer : DesktopViewer.FindTrusted(target, true);
                if (selected != null && !selected.SupportsAttachedTerminal) selected = null;
                selectedGrant = selected == null ? null : selected.TerminalService;
                return selected != null;
            }))
            {
                if (dialog.ShowDialog(owner) != DialogResult.OK) return false;
                var viewer = dialog.Independent ? null : selected;
                if ((original != null && !dialog.Independent && originalGrant != original.TerminalService) ||
                    (viewer != null && (!viewer.SupportsAttachedTerminal || viewer.TerminalService != selectedGrant)))
                {
                    MessageBox.Show(owner, "这条桌面连接的终端授权已结束，请重新连接。", "远程终端");
                    return false;
                }
                if (dialog.ForAgent)
                {
                    if (viewer != null) viewer.OpenAgentTerminal();
                    else AgentWorkspace.Open(owner is DesktopViewer ? owner.Owner ?? owner : owner,
                        new AgentTerminalWindow(dialog.Address, dialog.Code, null));
                    return true;
                }
                LaunchInteractive(owner, dialog.Address, dialog.Code, viewer);
                return true;
            }
        }

        private static async void LaunchInteractive(Form owner, string address, string code, DesktopViewer viewer)
        {
            DesktopAttachment.Lease lease = null;
            try
            {
                if (viewer != null)
                {
                    var grant = viewer.TerminalService;
                    lease = await Task.Run(() => grant.Acquire());
                    if (owner.IsDisposed || owner.Disposing || !lease.Active) return;
                    code = lease.Key;
                }
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "LanTerminal.exe");
                string mode = viewer != null && viewer.SharedTerminal ? "connect-attached" :
                    code.Length == 0 ? "connect-direct" : "connect-gui";
                string args = mode + (address.Length == 0 ? "" : " " + address);
                using (Process helper = Process.Start(new ProcessStartInfo(path, args) {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true }))
                {
                    try { if (code.Length != 0) TerminalPairingDialog.WriteCode(helper, code); }
                    finally { helper.StandardInput.Close(); code = null; }
                    if (lease != null)
                    {
                        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        helper.Exited += delegate { exited.TrySetResult(true); };
                        helper.EnableRaisingEvents = true;
                        if (!helper.HasExited) await exited.Task;
                    }
                }
            }
            catch (Exception ex)
            {
                if (!owner.IsDisposed && !owner.Disposing)
                    MessageBox.Show(owner, "无法打开终端。\r\n" + ex.GetBaseException().Message,
                        "远程终端", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally { if (lease != null) lease.Dispose(); }
        }
    }

    internal sealed class AgentTerminalWindow : AcrylicWindow
    {
        private readonly string address;
        private readonly DesktopViewer viewer;
        private readonly DesktopAttachment grant;
        private readonly Label status = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
            UseMnemonic = false, AutoEllipsis = true };
        private readonly TextBox command = new TextBox { Enabled = false, MaxLength = 8192, AccessibleName = "当前设备命令" };
        private readonly TextBox log = new TextBox { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true,
            BorderStyle = BorderStyle.None, ScrollBars = ScrollBars.Vertical, AccessibleName = "当前设备命令输出", MaxLength = 0 };
        private readonly Button run = new AcrylicButton("运行", Glyph.Terminal, true) { Dock = DockStyle.Fill, Enabled = false };
        private readonly object gate = new object();
        private SshAgentSession session;
        private DesktopAttachment.Lease lease;
        private bool revoked;

        public AgentTerminalWindow(string address, string code, DesktopViewer viewer)
        {
            this.address = address;
            this.viewer = viewer;
            grant = viewer == null ? null : viewer.TerminalService;
            Text = "Agent 终端 · " + address;
            Font = new Font("Microsoft YaHei UI", 10);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96, 96);
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(700, 560);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            Padding = new Padding(20);
            var layout = Thixis.Row(100);
            layout.RowCount = 5;
            layout.RowStyles.Clear();
            foreach (int height in new[] { 68, 0, 54, 44, 46 })
                layout.RowStyles.Add(height == 0 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.Absolute, height));
            log.Font = new Font("Consolas", 11);
            if (Thixis.Dark) log.HandleCreated += delegate { Thixis.SetWindowTheme(log.Handle, "DarkMode_Explorer", null); };
            var output = new ListWell { Padding = new Padding(12, 10, 8, 10) };
            output.Controls.Add(log);
            layout.Controls.Add(status, 0, 0);
            layout.Controls.Add(output, 0, 1);
            var entry = Thixis.Row(100, -110);
            entry.Controls.Add(new Field(command, Glyph.Terminal, "输入命令，仅在 " + address + " 运行"), 0, 0);
            entry.Controls.Add(run, 1, 0);
            layout.Controls.Add(entry, 0, 2);
            layout.Controls.Add(new Label { Text = "每条命令在新的 Shell 中运行。切换标签时任务继续，关闭连接会撤销授权。",
                ForeColor = Thixis.Muted, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 3);
            var footer = Thixis.Row(-115, 100, -185);
            var clear = new AcrylicButton { Text = "清屏", Dock = DockStyle.Fill };
            var stop = new AcrylicButton { Text = "关闭并撤销授权", Dock = DockStyle.Fill, Danger = true };
            footer.Controls.Add(clear, 0, 0);
            footer.Controls.Add(stop, 2, 0);
            layout.Controls.Add(footer, 0, 4);
            Controls.Add(layout);
            clear.Click += delegate { log.Clear(); };
            stop.Click += delegate { Close(); };
            run.Click += delegate { RunCommand(); };
            command.KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.KeyCode != Keys.Enter) return;
                e.SuppressKeyPress = true;
                RunCommand();
            };
            Shown += async delegate {
                status.Text = viewer == null && code.Length == 0 ? "正在连接 " + address + "，请在被控端允许此连接…" :
                    "正在验证内置终端…";
                try
                {
                    string summary = await Task.Run(() => Authorize(code));
                    if (!IsDisposed)
                    {
                        Text = "终端 · " + address + " · 已授权";
                        status.Text = summary + "\r\n" + address + (viewer == null ? "　·　独立终端" : "　·　随桌面断开");
                        AppendLog("当前 Windows 会话中的 Agent 可运行命令。\r\n" +
                            "用 desktop_sessions 选择终端，或用 terminal_run_many 分派多台设备的任务。\r\n");
                        command.Enabled = run.Enabled = true;
                        if (Visible) command.Focus();
                    }
                }
                catch (Exception ex)
                {
                    Revoke();
                    if (!IsDisposed)
                    {
                        Text = "终端 · " + address + " · 未授权";
                        status.Text = "终端未授权。" + ex.GetBaseException().Message;
                    }
                }
                finally { code = null; }
            };
        }

        private void AppendLog(string text)
        {
            if (IsDisposed || Disposing) return;
            // Bound the tab history independently of the Agent's task log.
            if (log.TextLength > 1024 * 1024)
            {
                log.Select(0, log.TextLength - 512 * 1024);
                log.SelectedText = "";
            }
            log.AppendText(text.Replace("\0", "�").Replace("\r\n", "\n").Replace("\n", "\r\n"));
        }

        private async void RunCommand()
        {
            if (!run.Enabled || String.IsNullOrWhiteSpace(command.Text)) return;
            string text = command.Text;
            run.Enabled = false;
            command.Clear();
            Text = "终端 · " + address + " · 运行中";
            AppendLog("\r\n" + address + " > " + text + "\r\n");
            try
            {
                int exit = await session.RunInWindow(text, AppendLog);
                AppendLog("\r\n退出码 " + exit + "\r\n");
                if (!IsDisposed) Text = "终端 · " + address + " · 退出码 " + exit;
            }
            catch (Exception ex)
            {
                AppendLog("\r\n" + ex.GetBaseException().Message + "\r\n");
                if (!IsDisposed) Text = "终端 · " + address + " · 运行失败";
            }
            finally
            {
                if (!IsDisposed && !revoked)
                {
                    run.Enabled = true;
                    if (Visible) command.Focus();
                }
            }
        }

        private string Authorize(string code)
        {
            var acquired = grant == null ? null : grant.Acquire();
            SshAgentSession current;
            lock (gate)
            {
                if (revoked)
                {
                    if (acquired != null) acquired.Dispose();
                    throw new IOException("终端窗口已关闭。");
                }
                lease = acquired;
                if (lease != null) code = lease.Key;
                current = session = new SshAgentSession(address, "Thixis 内置终端", delegate {
                    uint ip;
                    if (!Ipv4.TryParse(address, out ip) || !NetworkSnapshot.Read().CanConnect(ip))
                        throw new IOException("被控端已离开直连私有网段。");
                    string helper = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "LanTerminal.exe");
                    string mode = viewer != null && viewer.SharedTerminal ? "agent-attached " : "agent-gui ";
                    return new ProcessStartInfo(helper, mode + Ipv4.Format(ip));
                }, code);
            }
            return current.VerifyAndPublish();
        }

        public void Revoke()
        {
            lock (gate)
            {
                if (revoked) return;
                revoked = true;
                if (session != null) session.Dispose();
                if (lease != null) lease.Dispose();
            }
            if (viewer != null) viewer.ReleaseTerminal(this);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Revoke();
            base.Dispose(disposing);
        }
    }
}
