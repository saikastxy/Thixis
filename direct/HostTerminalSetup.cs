using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using LanDesktop.Controller;

namespace LanDesktop.Direct
{
    internal sealed class HostTerminalSetup : AcrylicWindow
    {
        private readonly LanSubnet local;
        private readonly TextBox addresses = new TextBox();
        private readonly ListBox configured = new ListBox();
        private readonly Label listStatus = new Label();
        private readonly TextBox fingerprint = new TextBox { ReadOnly = true };
        private readonly Label service = new Label();
        private readonly Label result = new Label();
        private readonly Button add = new AcrylicButton { Primary = true }, remove = new AcrylicButton(), disable = new AcrylicButton { Danger = true }, refresh = new AcrylicButton();
        private readonly LinkLabel adminView = new LinkLabel { Text = "以管理员身份管理", AutoSize = true };
        private readonly LinkLabel features = new LinkLabel { Text = "打开 Windows 可选功能", AutoSize = true };
        private readonly Timer completion = new Timer { Interval = 500 };
        private Process installer;
        private string pendingAction;
        private bool readingList;

        public HostTerminalSetup(LanSubnet selected, string peer, bool sharing)
        {
            local = selected;
            Text = "配置 SSH 终端 · 被控端";
            Font = new Font("Microsoft YaHei UI", 10);
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            ClientSize = new Size(630, 580);
            MinimumSize = new Size(545, 530);

            TableLayoutPanel panel = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18),
                ColumnCount = 1, RowCount = 11, AutoScroll = true };
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < panel.RowCount; i++) panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(panel);

            string guidance = "多台控制端可以同时通过 SSH 登录。为每台电脑上的 agent 分别授权公钥，停止桌面共享后终端仍可使用。";
            if (sharing) guidance += " 此窗口由被控端本机操作，关闭后恢复远程键鼠。";
            panel.Controls.Add(Note(guidance), 0, 0);

            TableLayoutPanel serviceRow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true,
                Margin = new Padding(0, 5, 0, 5), ColumnCount = 2 };
            serviceRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            serviceRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            service.AutoSize = true;
            service.Anchor = AnchorStyles.Left;
            refresh.Text = "刷新状态";
            refresh.AutoSize = true;
            refresh.Anchor = AnchorStyles.Right;
            refresh.Click += delegate { RefreshSshState(); };
            serviceRow.Controls.Add(service, 0, 0);
            serviceRow.Controls.Add(refresh, 1, 0);
            panel.Controls.Add(serviceRow, 0, 1);

            panel.Controls.Add(Note(local == null ? "本机地址　请在主窗口选择局域网网卡。" :
                "本机地址　" + Ipv4.Format(local.Address) + "　" + local.AdapterName + "　TCP 22"), 0, 2);
            listStatus.Text = "正在读取已配置的控制端…";
            listStatus.AutoSize = true;
            listStatus.Dock = DockStyle.Fill;
            panel.Controls.Add(listStatus, 0, 3);
            configured.AccessibleName = "已配置的控制端 IPv4";
            configured.SelectionMode = SelectionMode.MultiExtended;
            configured.IntegralHeight = false;
            configured.Height = 83;
            configured.SelectedIndexChanged += delegate { UpdateActions(); };
            remove.Text = "移除所选";
            remove.Click += delegate { RunSetup("Remove"); };
            panel.Controls.Add(WithButton(configured, remove), 0, 4);
            panel.Controls.Add(Note("要添加的控制端 IPv4（多台可用逗号、空格或换行分隔）"), 0, 5);
            addresses.AccessibleName = "要添加的控制端 IPv4";
            addresses.Multiline = true;
            addresses.ScrollBars = ScrollBars.Vertical;
            addresses.Height = 52;
            addresses.MaxLength = 12000;
            addresses.Text = peer ?? "";
            addresses.TextChanged += delegate { UpdateActions(); };
            add.Text = "添加并启用";
            add.Click += delegate { RunSetup("Enable"); };
            panel.Controls.Add(WithButton(addresses, add), 0, 6);
            panel.Controls.Add(Note("首次登录时，请核对本机的 ED25519 主机公钥指纹。"), 0, 7);
            fingerprint.Dock = DockStyle.Top;
            fingerprint.AccessibleName = "默认 ED25519 主机公钥 SHA256 指纹";
            panel.Controls.Add(fingerprint, 0, 8);

            FlowLayoutPanel actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true,
                Margin = new Padding(0, 8, 0, 0) };
            disable.Text = "停用全部控制端";
            disable.AutoSize = true;
            disable.Click += delegate {
                if (MessageBox.Show(this, "停用后，所有控制端都将无法通过本工具配置的入口建立新的 SSH 连接。要继续吗？",
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                    RunSetup("Disable");
            };
            features.Margin = new Padding(8, 9, 0, 0);
            features.LinkClicked += delegate
            {
                try { using (Process.Start(new ProcessStartInfo("ms-settings:optionalfeatures") { UseShellExecute = true })) { } }
                catch (Win32Exception ex) { result.Text = "请在 Windows 设置中搜索“可选功能”，添加 OpenSSH 服务器。" + ex.Message; }
            };
            adminView.Visible = false;
            adminView.Margin = new Padding(8, 9, 0, 0);
            adminView.LinkClicked += delegate { RunSetup("Manage"); };
            LinkLabel guide = new LinkLabel { Text = "本机 Codex 协作说明", AutoSize = true, Margin = new Padding(8, 9, 0, 0) };
            guide.LinkClicked += delegate
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "agent", "HOST-CODEX.md");
                if (!File.Exists(path)) { result.Text = "请解压完整发布包，缺少 agent\\HOST-CODEX.md。"; return; }
                try
                {
                    using (Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"),
                        "\"" + path + "\"") { UseShellExecute = false })) { }
                }
                catch (Win32Exception) { result.Text = "请用文本编辑器打开 " + path; }
            };
            actions.Controls.AddRange(new Control[] { disable, guide, adminView, features });
            panel.Controls.Add(actions, 0, 9);
            result.Dock = DockStyle.Fill;
            result.Padding = new Padding(0, 6, 0, 0);
            result.AutoSize = true;
            result.Text = "首次添加时按需安装 Windows OpenSSH 服务器。";
            panel.Controls.Add(result, 0, 10);

            completion.Tick += delegate { CheckCompletion(); };
            Shown += delegate { RefreshSshState(); };
            FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                if (installer != null && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    result.Text = "请先完成或关闭打开的配置窗口。";
                }
            };
            FormClosed += delegate { completion.Dispose(); if (installer != null) installer.Dispose(); };
        }

        private static Label Note(string text)
        {
            return new Label { Text = text, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(3, 5, 3, 3) };
        }

        private static TableLayoutPanel WithButton(Control field, Button button)
        {
            TableLayoutPanel row = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true,
                ColumnCount = 2, RowCount = 1, Margin = new Padding(0) };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row.RowStyles.Add(new RowStyle(SizeType.Absolute, field.Height + 6));
            field.Dock = DockStyle.Fill;
            button.AutoSize = true;
            button.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            row.Controls.Add(field, 0, 0);
            row.Controls.Add(button, 1, 0);
            return row;
        }

        private void RefreshSshState()
        {
            if (readingList || installer != null) return;
            bool missing = false;
            try
            {
                using (ServiceController sshd = new ServiceController("sshd"))
                {
                    ServiceControllerStatus state = sshd.Status;
                    service.Text = "OpenSSH 服务　" + (state == ServiceControllerStatus.Running ? "正在运行" :
                        state == ServiceControllerStatus.Stopped ? "已停止" : state.ToString());
                }
            }
            catch (InvalidOperationException ex)
            {
                Win32Exception cause = ex.InnerException as Win32Exception;
                missing = cause != null && cause.NativeErrorCode == 1060;
                service.Text = missing ? "OpenSSH 服务　尚未安装" : "无法读取 sshd 服务状态。 " + ex.Message;
            }
            catch (Win32Exception ex) { service.Text = "无法读取 sshd 服务状态。 " + ex.Message; }

            string pub = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "ssh", "ssh_host_ed25519_key.pub");
            fingerprint.Text = ReadFingerprint(pub);
            features.Visible = missing;
            ReadControllers();
        }

        private static string ScriptArguments(string args)
        {
            string script = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "host-windows", "Terminal.ps1");
            if (!File.Exists(script)) throw new FileNotFoundException("请解压完整发布包，缺少 host-windows\\Terminal.ps1。");
            return "-NoLogo -NoProfile -ExecutionPolicy RemoteSigned -File \"" + script + "\" " + args;
        }

        private static string PowerShell
        {
            get { return Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"); }
        }

        private void UpdateActions()
        {
            bool idle = !readingList && installer == null;
            configured.Enabled = addresses.Enabled = refresh.Enabled = disable.Enabled = adminView.Enabled = idle;
            add.Enabled = idle && local != null && !String.IsNullOrWhiteSpace(addresses.Text);
            remove.Enabled = idle && local != null && configured.SelectedItems.Count != 0;
        }

        private async void ReadControllers()
        {
            configured.Items.Clear();
            adminView.Visible = false;
            if (local == null)
            {
                listStatus.Text = "请在主窗口选择网卡，以查看该地址已配置的控制端。";
                UpdateActions();
                return;
            }
            readingList = true;
            UpdateActions();
            listStatus.Text = "正在读取已配置的控制端…";
            try
            {
                string args = ScriptArguments("-Action List -LocalAddress " + Ipv4.Format(local.Address));
                ProcessStartInfo start = new ProcessStartInfo(PowerShell, args) {
                    UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, CreateNoWindow = true
                };
                using (Process child = Process.Start(start))
                {
                    Task<string> output = child.StandardOutput.ReadToEndAsync();
                    Task<string> error = child.StandardError.ReadToEndAsync();
                    await Task.WhenAll(output, error);
                    child.WaitForExit();
                    if (IsDisposed || Disposing) return;
                    if (child.ExitCode != 0) throw new InvalidOperationException(error.Result.Trim());
                    List<uint> rows = ParseAddresses(output.Result);
                    configured.Items.AddRange(rows.ConvertAll(Ipv4.Format).ToArray());
                    listStatus.Text = "已配置的控制端（" + rows.Count + " 台）";
                }
            }
            catch (Exception ex)
            {
                if (IsDisposed || Disposing) return;
                string detail = new StringReader(ex.Message.Trim()).ReadLine() ?? "";
                listStatus.Text = "未能读取已配置的控制端。" + (detail.Length > 180 ? detail.Substring(0, 180) + "…" : detail);
                using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                    adminView.Visible = !new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            finally
            {
                readingList = false;
                if (!IsDisposed && !Disposing) UpdateActions();
            }
        }

        internal static List<uint> ParseAddresses(string value)
        {
            var result = new List<uint>();
            var seen = new HashSet<uint>();
            foreach (string field in (value ?? "").Split(new[] { ',', '，', '、', ';', '；', ' ', '\t', '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries))
            {
                uint address;
                if (!Ipv4.TryParse(field, out address) || Ipv4.PrivatePrefix(address) == 0)
                    throw new ArgumentException("请输入完整的局域网私有 IPv4 地址。无效地址：" + field);
                if (seen.Add(address)) result.Add(address);
            }
            return result;
        }

        private static string ReadFingerprint(string publicKeyPath)
        {
            try
            {
                string[] fields = File.ReadAllText(publicKeyPath).Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 2 || fields[0] != "ssh-ed25519") throw new FormatException();
                byte[] key = Convert.FromBase64String(fields[1]);
                using (SHA256 sha = SHA256.Create())
                    return "SHA256:" + Convert.ToBase64String(sha.ComputeHash(key)).TrimEnd('=');
            }
            catch (FileNotFoundException) { return "尚无默认 ED25519 主机公钥"; }
            catch (DirectoryNotFoundException) { return "尚无默认 ED25519 主机公钥"; }
            catch (FormatException) { return "默认 ED25519 主机公钥格式有误"; }
            catch (UnauthorizedAccessException) { return "当前用户无权读取默认 ED25519 主机公钥"; }
            catch (IOException ex) { return "无法读取默认 ED25519 主机公钥。 " + ex.Message; }
        }

        private string RequestedAddresses(bool adding)
        {
            var peers = new List<string>();
            if (adding)
            {
                NetworkSnapshot snapshot = NetworkSnapshot.Read();
                foreach (uint ip in ParseAddresses(addresses.Text))
                {
                    string address = Ipv4.Format(ip);
                    if (!snapshot.CanConnectVia(ip, local))
                        throw new ArgumentException("此地址不在所选网卡的直连局域网内：" + address);
                    peers.Add(address);
                }
            }
            else foreach (string address in configured.SelectedItems) peers.Add(address);
            if (peers.Count == 0) throw new ArgumentException("请先填写或选择控制端 IPv4 地址。");
            return String.Join(",", peers.ToArray());
        }

        private void RunSetup(string action)
        {
            if (installer != null || readingList) return;
            try
            {
                ProcessStartInfo start;
                if (action == "Manage")
                {
                    start = new ProcessStartInfo(Application.ExecutablePath, "--manage-ssh " + Ipv4.Format(local.Address));
                }
                else
                {
                    string args = "-Action " + action;
                    if (action != "Disable")
                    {
                        args += " -LocalAddress " + Ipv4.Format(local.Address) +
                            " -ControllerAddress " + RequestedAddresses(action == "Enable");
                    }
                    start = new ProcessStartInfo(PowerShell, ScriptArguments(args + " -PauseOnError"));
                }
                start.UseShellExecute = true;
                start.Verb = "runas";
                start.WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory;
                start.WindowStyle = ProcessWindowStyle.Normal;
                installer = Process.Start(start);
                if (installer == null) throw new InvalidOperationException("未能打开配置窗口。");
                pendingAction = action;
                result.Text = "请在本机完成管理员确认，并查看配置窗口中的进度。";
                UpdateActions();
                completion.Start();
            }
            catch (Win32Exception ex) { result.Text = ex.NativeErrorCode == 1223 ? "已取消管理员授权。" : ex.Message; }
            catch (Exception ex) { result.Text = ex.Message; }
        }

        private void CheckCompletion()
        {
            if (installer == null) return;
            try
            {
                if (!installer.HasExited) return;
                int code = installer.ExitCode;
                if (code != 0)
                    result.Text = "配置未完成，退出代码 " + code + "。请根据配置窗口的提示处理后重试。";
                else if (pendingAction == "Enable")
                {
                    addresses.Clear();
                    result.Text = "添加完成。请在各控制端核对指纹，并使用各自已授权的 SSH 公钥登录。";
                }
                else if (pendingAction == "Remove")
                    result.Text = "已移除所选地址。如需结束已有 SSH 会话，请在终端退出或由本机管理员结束。";
                else if (pendingAction == "Disable")
                    result.Text = "已停用全部控制端的终端配置。";
                else result.Text = "已关闭管理员窗口。";
            }
            catch (Win32Exception ex) { result.Text = "请在管理员窗口查看配置结果。 " + ex.Message; }
            completion.Stop();
            installer.Dispose();
            installer = null;
            RefreshSshState();
        }
    }
}
