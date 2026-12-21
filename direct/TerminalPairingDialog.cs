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
        private readonly CheckBox legacy = new AcrylicCheckBox { Text = "使用旧版配对码", AutoSize = true };
        private readonly CheckBox independent = new AcrylicCheckBox { Text = "连接独立终端", AutoSize = true };
        public string Code { get { return legacy.Checked ? password.Text : ""; } }
        public bool Independent { get { return independent.Checked || legacy.Checked; } }
        public bool ForAgent { get; private set; }

        public TerminalPairingDialog(string initialAddress, bool fixedAddress, Func<string, bool> hasDesktop)
        {
            Text = "连接远程终端";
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
            layout.Controls.Add(new Label { AutoSize = true, Text = "被控端局域网 IPv4 地址" }, 0, 0);
            address.Text = initialAddress ?? "";
            address.ReadOnly = fixedAddress;
            var ip = new Field(address, Glyph.Network, "输入局域网地址") { Margin = new Padding(0, 2, 0, 9) };
            layout.Controls.Add(ip, 0, 1);
            hint.ForeColor = Thixis.Muted;
            hint.Margin = new Padding(3, 2, 3, 10);
            layout.SetColumnSpan(ip, 2);
            var options = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
            options.Controls.AddRange(new Control[] { independent, legacy });
            layout.Controls.Add(options, 0, 2);
            layout.SetColumnSpan(options, 2);
            var code = new Field(password, Glyph.Key, "输入旧版终端配对码");
            layout.Controls.Add(code, 0, 3);
            var paste = new AcrylicButton { Text = "粘贴", AutoSize = true, Margin = new Padding(5, 2, 3, 0) };
            paste.Click += delegate { password.Paste(); password.Focus(); };
            layout.Controls.Add(paste, 1, 3);
            Action refresh = delegate {
                bool attach = hasDesktop(Address);
                independent.Visible = attach;
                independent.Enabled = !legacy.Checked;
                code.Visible = paste.Visible = legacy.Checked;
                hint.ForeColor = Thixis.Muted;
                hint.Text = legacy.Checked ? "仅用于旧版独立终端。交互连接也可粘贴旧版完整邀请。" :
                    attach && !Independent ? "沿用当前桌面授权，断开桌面时终端也会关闭。" :
                    "请输入已开启独立终端的地址。连接时只需在被控端允许。";
            };
            address.TextChanged += delegate { independent.Checked = false; refresh(); };
            legacy.CheckedChanged += delegate { password.Clear(); refresh(); };
            independent.CheckedChanged += delegate { refresh(); };
            refresh();
            layout.Controls.Add(hint, 0, 4);
            layout.SetColumnSpan(hint, 2);
            var submit = new AcrylicButton { Primary = true, Text = "连接终端", AutoSize = true };
            var cancel = new AcrylicButton { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true };
            var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
            actions.Controls.Add(submit);
            var agent = new AcrylicButton { Text = "供 Agent 使用", AutoSize = true };
            actions.Controls.Add(agent);
            actions.Controls.Add(cancel);
            layout.Controls.Add(actions, 0, 5);
            layout.SetColumnSpan(actions, 2);
            AcceptButton = submit;
            CancelButton = cancel;
            Action<bool> finish = delegate(bool forAgent) {
                string error = InputError(false, Address, Code);
                if (legacy.Checked && Code.Length == 0) error = "请输入旧版终端配对码，或取消勾选后直接连接。";
                if (forAgent && Code.Length > 64) error = "Agent 终端不支持旧版完整邀请。";
                if (error == null) { ForAgent = forAgent; DialogResult = DialogResult.OK; }
                else { hint.ForeColor = Thixis.Alert; hint.Text = error; }
            };
            submit.Click += delegate { finish(false); };
            agent.Click += delegate { finish(true); };
            Shown += delegate { if (Address.Length == 0) address.Focus(); else submit.Focus(); };
        }

        internal static string InputError(bool host, string target, string code)
        {
            string trimmed = code.Trim();
            bool invitation = !host && trimmed.Length == 76 && trimmed.StartsWith("LANT1-", StringComparison.Ordinal);
            uint ip;
            if ((!invitation || target.Length != 0) && (!Ipv4.TryParse(target, out ip) || Ipv4.PrivatePrefix(ip) == 0))
                return "请输入被控端的局域网 IPv4 地址。";
            if (!host && code.Length == 0) return null;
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
