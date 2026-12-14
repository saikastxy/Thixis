using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;
using LanDesktop.Controller;

namespace LanDesktop.Direct
{
    internal sealed class TerminalPairingDialog : AcrylicWindow
    {
        private readonly TextBox address = new TextBox { Dock = DockStyle.Fill, AccessibleName = "被控端 IPv4 地址" };
        private readonly TextBox password = new TextBox { Dock = DockStyle.Fill,
            UseSystemPasswordChar = true, ShortcutsEnabled = true, AccessibleName = "终端配对码" };
        private readonly Label hint = new Label { AutoSize = true, MaximumSize = new Size(440, 0) };
        public string Address { get { return address.Text.Trim(); } }
        public string Code { get { return password.Text; } }

        public TerminalPairingDialog(bool host, string initialAddress, bool fixedAddress)
        {
            Text = host ? "设置终端配对码" : "连接远程终端";
            Font = new Font("Microsoft YaHei UI", 10F);
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = MaximizeBox = ShowInTaskbar = false;
            var layout = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill,
                Padding = new Padding(24), ColumnCount = 2, RowCount = 6 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 360));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Controls.Add(layout);
            layout.Controls.Add(new Label { AutoSize = true, Text = host ? "本机局域网 IPv4 地址" : "被控端局域网 IPv4 地址" }, 0, 0);
            address.Text = initialAddress ?? "";
            address.ReadOnly = fixedAddress;
            var ip = new Field(address, Glyph.Network, "输入局域网地址") { Margin = new Padding(0, 2, 0, 9) };
            layout.Controls.Add(ip, 0, 1);
            hint.ForeColor = Thixis.Muted;
            hint.Margin = new Padding(3, 2, 3, 10);
            layout.SetColumnSpan(ip, 2);
            layout.Controls.Add(new Label { AutoSize = true, Text = host ? "设置配对码（8 至 64 个字符）" : "被控端设置的终端配对码" }, 0, 2);
            layout.Controls.Add(new Field(password, Glyph.Key, "输入终端配对码"), 0, 3);
            var paste = new AcrylicButton { Text = "粘贴", AutoSize = true, Margin = new Padding(5, 2, 3, 0) };
            paste.Click += delegate { password.Paste(); password.Focus(); };
            layout.Controls.Add(paste, 1, 3);
            hint.Text = host ? "开启后，知道配对码的局域网用户可使用本机账号的终端。" : fixedAddress ?
                "可输入配对码或按 Ctrl+V 粘贴。此窗口连接当前桌面的被控端。" :
                "可输入配对码或按 Ctrl+V 粘贴。使用旧版完整邀请时，地址可留空。";
            layout.Controls.Add(hint, 0, 4);
            layout.SetColumnSpan(hint, 2);
            var submit = new AcrylicButton { Primary = true, Text = host ? "开启终端" : "连接终端", AutoSize = true };
            var cancel = new AcrylicButton { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true };
            var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
            actions.Controls.AddRange(new Control[] { submit, cancel });
            layout.Controls.Add(actions, 0, 5);
            layout.SetColumnSpan(actions, 2);
            AcceptButton = submit;
            CancelButton = cancel;
            submit.Click += delegate {
                string error = InputError(host, Address, Code);
                if (error == null) DialogResult = DialogResult.OK;
                else { hint.ForeColor = Color.Firebrick; hint.Text = error; }
            };
            Shown += delegate { if (Address.Length == 0) address.Focus(); else password.Focus(); };
        }

        internal static string InputError(bool host, string target, string code)
        {
            string trimmed = code.Trim();
            bool invitation = !host && trimmed.Length == 76 && trimmed.StartsWith("LANT1-", StringComparison.Ordinal);
            uint ip;
            if ((!invitation || target.Length != 0) && (!Ipv4.TryParse(target, out ip) || Ipv4.PrivatePrefix(ip) == 0))
                return "请输入被控端的局域网 IPv4 地址。";
            if (!invitation)
            {
                try { ControlCode.Validate(code); }
                catch (ArgumentException) { return "终端配对码须为 8 至 64 个可输入字符，且不能全为空格。"; }
            }
            return null;
        }

        internal static void WriteCode(Process helper, string code)
        {
            // Bypass the system console code page. No credential in command arguments.
            byte[] line = Encoding.UTF8.GetBytes("CODE " + code + "\n");
            try
            {
                Stream pipe = helper.StandardInput.BaseStream;
                pipe.Write(line, 0, line.Length);
                pipe.Flush();
            }
            finally { Array.Clear(line, 0, line.Length); }
        }
    }
}
