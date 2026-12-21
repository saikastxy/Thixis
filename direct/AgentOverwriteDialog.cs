using System;
using System.Drawing;
using System.Windows.Forms;

namespace LanDesktop.Direct
{
    // Trusted uploads show this on the controller. Downloads remain local decisions.
    internal sealed class AgentOverwriteDialog : AcrylicWindow
    {
        private readonly Timer timer = new Timer { Interval = 250 };

        private static Label Caption(string text)
        {
            return new Label { Text = text, AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 4, 0, 5) };
        }

        private static TextBox Detail(string title, string text, int height)
        {
            return new TextBox { AccessibleName = title, ReadOnly = true, Multiline = true, Text = text,
                BorderStyle = BorderStyle.FixedSingle,
                ScrollBars = ScrollBars.Vertical, Width = 510, Height = height, TabStop = false,
                Margin = new Padding(0, 0, 0, 6) };
        }

        internal AgentOverwriteDialog(FileTransfer files, OverwriteRequest request, string peer)
        {
            Text = "确认覆盖文件";
            Font = new Font("Microsoft YaHei UI", 10F);
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MinimizeBox = MaximizeBox = false;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            var body = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false,
                FlowDirection = FlowDirection.TopDown, Padding = new Padding(20, 15, 20, 14) };
            Controls.Add(body);
            var heading = Caption("已有同名文件，是否用新版本覆盖？");
            heading.Font = new Font(Font.FontFamily, 14F, FontStyle.Bold);
            var countdown = Caption("");
            var keep = new AcrylicButton { AutoSize = true, Primary = true, Text = "保留原文件", DialogResult = DialogResult.Cancel,
                Padding = new Padding(9, 3, 9, 3) };
            var replace = new AcrylicButton { AutoSize = true, Text = "确认覆盖", DialogResult = DialogResult.Yes,
                Danger = true, Padding = new Padding(9, 3, 9, 3) };
            var actions = new FlowLayoutPanel { Width = 510, AutoSize = true, FlowDirection = FlowDirection.RightToLeft,
                Margin = new Padding(0, 8, 0, 0) };
            actions.Controls.AddRange(new Control[] { keep, replace });
            body.Controls.AddRange(new Control[] {
                heading, Caption(request.OnViewer ? "将替换被控端 " + peer + " 的 Agent 文件夹中的文件" :
                    "来自 " + peer + " 的文件将保存到本机"),
                Detail("目标文件", request.Target, 55),
                Caption("原文件 " + FileTransferWindow.FileSize(request.ExistingBytes) + "　修改于 " +
                    request.Modified.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") +
                    "　　新文件 " + FileTransferWindow.FileSize(request.NewBytes)),
                Caption("Agent 更新说明"), Detail("Agent 更新说明", request.Summary, 104), countdown, actions
            });
            AcceptButton = CancelButton = keep;
            Action refresh = delegate {
                if (files.PendingOverwrite != request || request.SecondsLeft == 0)
                    DialogResult = DialogResult.Cancel;
                else countdown.Text = "剩余 " + request.SecondsLeft + " 秒，超时将保留原文件。";
            };
            timer.Tick += delegate { refresh(); };
            Shown += delegate { keep.Focus(); refresh(); timer.Start(); };
        }

        public static void Ask(Form owner, FileTransfer files, OverwriteRequest request, string peer)
        {
            bool replace = false;
            try
            {
                if (files.PendingOverwrite != request) return;
                if (owner.WindowState == FormWindowState.Minimized) owner.WindowState = FormWindowState.Normal;
                using (var dialog = new AgentOverwriteDialog(files, request, peer))
                    replace = dialog.ShowDialog(owner) == DialogResult.Yes;
            }
            finally { files.ResolveOverwrite(request, replace); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) timer.Dispose();
            base.Dispose(disposing);
        }
    }
}
