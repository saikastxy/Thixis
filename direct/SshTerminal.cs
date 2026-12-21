using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.RegularExpressions;
using System.Windows.Forms;

using LanDesktop.Direct;

namespace LanDesktop.Controller
{
    internal sealed class SshTerminal : AcrylicWindow
    {
        private readonly uint target;
        private readonly TextBox account = new TextBox();
        private readonly TextBox command = new TextBox();
        private readonly Label status = new Label();
        private readonly Button launch = new AcrylicButton { Primary = true, Text = "打开终端", AutoSize = true };
        private readonly Button copy = new AcrylicButton { Text = "复制验证命令", AutoSize = true };
        private readonly Button publish = new AcrylicButton { Text = "供 Agent 使用", AutoSize = true };
        private SshAgentSession agent;
        private readonly Timer monitor = new Timer { Interval = 500 };
        private Process process;

        public SshTerminal(string address)
        {
            if (!Ipv4.TryParse(address, out target) || Ipv4.PrivatePrefix(target) == 0)
                throw new ArgumentException("需要被控端的局域网私有 IPv4 地址。");
            Text = "远程终端 · " + Ipv4.Format(target);
            Font = new Font("Microsoft YaHei UI", 10F);
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(605, 430);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1,
                Padding = new Padding(21), RowCount = 8 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int row = 0; row < layout.RowCount; row++)
                layout.RowStyles.Add(row == 4 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
            Controls.Add(layout);
            layout.Controls.Add(Note("请先在被控端启用 OpenSSH。首次登录时，将终端提示的 ED25519 指纹与被控端显示的 SHA256 指纹核对。"), 0, 0);
            layout.Controls.Add(Note("被控端 SSH 用户名（例如 desk01）"), 0, 1);
            account.AccessibleName = "被控端 SSH 用户名";
            account.MaxLength = 64;
            account.Dock = DockStyle.Fill;
            layout.Controls.Add(new Field(account, Glyph.Users, "输入本地账户名"), 0, 2);
            layout.Controls.Add(Note("Agent 验证命令（控制端 PowerShell）"), 0, 3);
            command.AccessibleName = "Agent 验证命令";
            command.Dock = DockStyle.Fill;
            command.Multiline = command.ReadOnly = true;
            command.ScrollBars = ScrollBars.Vertical;
            layout.Controls.Add(command, 0, 4);
            status.Dock = DockStyle.Fill;
            status.AutoSize = true;
            status.Padding = new Padding(0, 4, 0, 4);
            layout.Controls.Add(status, 0, 5);
            var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0) };
            var guide = new AcrylicButton { Text = "公钥配置指南", AutoSize = true };
            buttons.Controls.AddRange(new Control[] { launch, copy, guide, publish });
            layout.Controls.Add(Note("「供 Agent 使用」允许此 Windows 会话的 Agent 以该账号运行命令。关闭窗口或点击停止即可撤销。"), 0, 6);
            layout.Controls.Add(buttons, 0, 7);

            account.TextChanged += delegate { UpdatePreview(); };
            launch.Click += delegate { Connect(false); };
            copy.Click += delegate { Connect(true); };
            publish.Click += delegate { ToggleAgent(); };
            guide.Click += delegate { OpenGuide(); };
            monitor.Tick += delegate { CheckExit(); };
            AcceptButton = launch;
            UpdatePreview();
        }

        private static Label Note(string value)
        {
            return new Label { Text = value, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(3, 5, 3, 4) };
        }

        internal static string Arguments(uint target, string account, bool batch, string remoteCommand = null)
        {
            if (Ipv4.PrivatePrefix(target) == 0) throw new ArgumentException("需要局域网私有地址。");
            string user = (account ?? "").Trim(' ');
            if (!Regex.IsMatch(user, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}\z"))
                throw new ArgumentException("请输入本地用户名，可用字母、数字、下划线、点及短横线。");
            string options = "-F none -p 22 -a -x -o ClearAllForwardings=yes -o ConnectTimeout=10 -o HostKeyAlgorithms=ssh-ed25519 ";
            options += batch ? "-T -o StrictHostKeyChecking=yes -o BatchMode=yes -o PreferredAuthentications=publickey " :
                "-o StrictHostKeyChecking=ask ";
            string login = options + "-l " + user + " " + Ipv4.Format(target);
            if (!batch) return login;
            if (remoteCommand == null) return login + " whoami";
            // One Windows argv element after the fixed SSH destination. No local shell.
            var quoted = new System.Text.StringBuilder(login).Append(" \"");
            int slashes = 0;
            foreach (char c in remoteCommand)
            {
                if (c == '\\') { slashes++; continue; }
                quoted.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
                slashes = 0;
            }
            return quoted.Append('\\', slashes * 2).Append('"').ToString();
        }

        private static string SshPath()
        {
            string system = Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess ?
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Sysnative") : Environment.SystemDirectory;
            string ssh = Path.Combine(system, "OpenSSH", "ssh.exe");
            if (!File.Exists(ssh)) throw new FileNotFoundException("请在控制端的 Windows 可选功能中安装 OpenSSH 客户端。");
            return ssh;
        }

        private async void ToggleAgent()
        {
            if (agent != null)
            {
                agent.Dispose();
                agent = null;
                publish.Text = "供 Agent 使用";
                account.Enabled = true;
                status.Text = "已撤销 Agent 的终端授权。";
                return;
            }
            string user = account.Text.Trim(' ');
            publish.Enabled = account.Enabled = false;
            status.Text = "正在通过 SSH 核对主机和公钥登录…";
            var session = new SshAgentSession(Ipv4.Format(target), user, delegate(string remoteCommand) {
                if (!NetworkSnapshot.Read().CanConnect(target))
                    throw new IOException("被控端当前不在直连私有网段内。");
                return new ProcessStartInfo(SshPath(), Arguments(target, user, true, remoteCommand));
            });
            agent = session;
            try
            {
                string summary = await System.Threading.Tasks.Task.Run(() => session.VerifyAndPublish());
                if (IsDisposed) return;
                status.Text = summary;
                publish.Text = "停止 Agent 使用";
            }
            catch (Exception ex)
            {
                session.Dispose();
                agent = null;
                if (IsDisposed) return;
                account.Enabled = true;
                status.Text = ex.GetBaseException().Message;
            }
            finally { if (!IsDisposed) publish.Enabled = true; }
        }

        private void UpdatePreview()
        {
            try
            {
                command.Text = "ssh.exe " + Arguments(target, account.Text, true);
                copy.Enabled = true;
                status.Text = "首次登录并核对指纹后，使用被控端已授权的公钥运行验证命令。";
            }
            catch (ArgumentException ex)
            {
                command.Clear();
                copy.Enabled = false;
                status.Text = account.Text.Length == 0 ? "请输入允许登录 SSH 的被控端账号。" : ex.Message;
            }
            launch.Enabled = copy.Enabled && process == null;
            publish.Enabled = copy.Enabled;
        }

        private void Connect(bool copyCommand)
        {
            try
            {
                if (!NetworkSnapshot.Read().CanConnect(target))
                    throw new InvalidOperationException("被控端当前不在直连私有网段内，请检查网络。");
                string args = Arguments(target, account.Text, copyCommand);
                if (copyCommand)
                {
                    Clipboard.SetText("ssh.exe " + args);
                    status.Text = "已复制验证命令。验证成功后，可将末尾的 whoami 换成需要在被控端执行的命令。";
                    return;
                }
                string ssh = SshPath();
                process = Process.Start(new ProcessStartInfo(ssh, args) { UseShellExecute = false, CreateNoWindow = false });
                if (process == null) throw new InvalidOperationException("Windows 未能启动 SSH 终端。");
                launch.Enabled = false;
                monitor.Start();
                status.Text = "请在 SSH 窗口完成登录，输入 exit 可结束终端会话。";
            }
            catch (Exception ex)
            {
                if (!(ex is ArgumentException || ex is IOException ||
                    ex is SecurityException || ex is UnauthorizedAccessException || ex is NetworkInformationException ||
                    ex is ExternalException || ex is InvalidOperationException)) throw;
                status.Text = ex.Message;
            }
        }

        private void CheckExit()
        {
            if (!process.HasExited) return;
            int code = process.ExitCode;
            process.Dispose();
            process = null;
            monitor.Stop();
            launch.Enabled = copy.Enabled;
            status.Text = code == 255 ? "SSH 连接失败。请检查被控端的服务、指纹和登录凭据。" :
                "SSH 终端已关闭，退出码为 " + code + "。";
        }

        private void OpenGuide()
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "agent", "TERMINAL.md");
            if (!File.Exists(path))
            {
                status.Text = @"请解压完整发布包并打开 agent\TERMINAL.md。";
                return;
            }
            try
            {
                using (Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"),
                    "\"" + path + "\"") { UseShellExecute = false })) { }
            }
            catch (ExternalException) { status.Text = "请用文本编辑器打开 " + path; }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                monitor.Dispose();
                if (agent != null) agent.Dispose();
                if (process != null) process.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
