using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Security.Principal;
using System.Windows.Forms;
using Microsoft.Win32;
using LanDesktop.Controller;
using LanDesktop.Direct;

internal static class HostLauncher
{
    private const string Title = "Thixis · 被控端";

    [STAThread]
    private static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        string folder = AppDomain.CurrentDomain.BaseDirectory;
        try
        {
            // Elevated inspection stays in the terminal settings dialog, without starting desktop sharing.
            if (args.Length == 2 && args[0] == "--manage-ssh")
            {
                uint ip;
                if (!Ipv4.TryParse(args[1], out ip) || Ipv4.PrivatePrefix(ip) == 0)
                    throw new ArgumentException("无效的本机局域网地址。");
                LanSubnet local = NetworkSnapshot.Read().Subnets.Find(s => s.Address == ip);
                if (local == null) throw new InvalidOperationException("所选网卡地址已变化，请返回被控端重新选择。");
                using (HostTerminalSetup dialog = new HostTerminalSetup(local, null, false))
                    Application.Run(dialog);
                return 0;
            }
            // The elevated child goes straight back to the selected RDS task.
            bool configureRds = args.Length == 1 && args[0] == "--configure-rds";
            if (!configureRds && !DesktopHost.Run()) return 0;
            object product = Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\ProductOptions",
                "ProductType", null);
            if (product == null)
                throw new InvalidOperationException("无法识别 Windows 版本。请检查系统的 ProductOptions 注册表项。");
            if (String.Equals(product.ToString(), "WinNT", StringComparison.OrdinalIgnoreCase))
            {
                ShowDesktopOptions(folder);
                return 0;
            }

            string script = Path.Combine(folder, "host-windows", "Host.ps1");
            if (!File.Exists(script))
                throw new FileNotFoundException("请解压完整的软件包后运行被控端。", script);
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                {
                    ProcessStartInfo elevate = new ProcessStartInfo(Application.ExecutablePath);
                    elevate.Arguments = "--configure-rds";
                    elevate.Verb = "runas";
                    elevate.UseShellExecute = true;
                    using (Process.Start(elevate)) { }
                    return 0;
                }
            }
            string powershell = Path.Combine(Environment.SystemDirectory,
                @"WindowsPowerShell\v1.0\powershell.exe");
            ProcessStartInfo start = new ProcessStartInfo(powershell);
            start.Arguments = "-NoLogo -NoProfile -NonInteractive -STA -ExecutionPolicy RemoteSigned -File \"" + script + "\"";
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.RedirectStandardError = true;
            start.WorkingDirectory = Path.GetDirectoryName(script);
            using (Process child = Process.Start(start))
            {
                string error = child.StandardError.ReadToEnd();
                child.WaitForExit();
                if (child.ExitCode != 0)
                    throw new InvalidOperationException("管理界面启动或运行失败。\r\n" + error.Trim());
            }
            return 0;
        }
        catch (Win32Exception error)
        {
            if (error.NativeErrorCode == 1223) return 1;
            MessageBox.Show(error.Message, Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        return 1;
    }

    private static void ShowDesktopOptions(string folder)
    {
        string guide = Path.Combine(folder, "host-linux", "README.md");
        using (Form window = new AcrylicWindow())
        using (Font body = new Font("Microsoft YaHei UI", 10))
        using (Font heading = new Font("Microsoft YaHei UI", 16, FontStyle.Bold))
        {
            window.Text = Title;
            window.Font = body;
            window.AutoScaleMode = AutoScaleMode.Dpi;
            window.StartPosition = FormStartPosition.CenterScreen;
            window.ClientSize = new Size(650, 410);
            window.MinimumSize = new Size(530, 380);
            window.BackColor = Color.White;
            TableLayoutPanel panel = new TableLayoutPanel();
            panel.Dock = DockStyle.Fill;
            panel.Padding = new Padding(30, 26, 30, 24);
            panel.ColumnCount = 1;
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            panel.RowCount = 5;
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Label title = new Label { Text = "在这台电脑上提供多个桌面", AutoSize = true, Font = heading };
            Label details = new Label();
            details.AutoSize = true;
            details.Dock = DockStyle.Fill;
            details.Padding = new Padding(0, 14, 0, 0);
            details.Text = "这台电脑使用 Windows 桌面版。要让多人同时使用它，可以在本机的一台 Linux 虚拟机中运行被控端。每个用户登录自己的 Linux 桌面。";
            Label steps = new Label();
            steps.AutoSize = true;
            steps.Dock = DockStyle.Fill;
            steps.Padding = new Padding(0, 16, 0, 0);
            steps.Text = "1. 给虚拟机配置桥接网卡，让它取得局域网地址。\r\n\r\n2. 在虚拟机中按部署指南安装，打开共享账户注册表，为每位使用者添加账号。\r\n\r\n3. 在控制端选择“多人独立桌面”，从列表选择虚拟机，用登记的账号登录。";
            Label windows = new Label { AutoSize = true, Dock = DockStyle.Fill,
                Padding = new Padding(0, 8, 0, 12), Text = "需要运行 Windows 应用时，请在已部署 RDS 的 Windows Server 上启动此被控端。" };
            Button open = new AcrylicButton { Primary = true, Text = "打开虚拟机部署指南", AutoSize = true, Padding = new Padding(8, 4, 8, 4) };
            open.Click += delegate
            {
                try
                {
                    if (!File.Exists(guide))
                        throw new FileNotFoundException("请解压完整的软件包，以便读取 host-linux/README.md。");
                    Process.Start(Path.Combine(Environment.SystemDirectory, "notepad.exe"), "\"" + guide + "\"");
                }
                catch (Exception error) { MessageBox.Show(window, error.Message, Title); }
            };
            panel.Controls.Add(title, 0, 0);
            panel.Controls.Add(details, 0, 1);
            panel.Controls.Add(steps, 0, 2);
            panel.Controls.Add(windows, 0, 3);
            panel.Controls.Add(open, 0, 4);
            window.Controls.Add(panel);
            Application.Run(window);
        }
    }
}
