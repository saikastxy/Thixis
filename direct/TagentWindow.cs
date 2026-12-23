using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace LanDesktop.Direct
{
    // A diamond of dots echoes the Thixis mark. Mode and state are also
    // written out so the cue works in high contrast and for screen readers.
    internal sealed class TagentIndicator : Label
    {
        private Color tone;
        private bool hollow, planning;
        private int phase;

        public TagentIndicator()
        {
            Dock = DockStyle.Fill;
            Margin = Padding.Empty;
            Padding = new Padding(36, 0, 4, 0);
            TextAlign = ContentAlignment.MiddleLeft;
            AutoEllipsis = true;
            UseMnemonic = false;
            DoubleBuffered = true;
        }

        public bool UpdateState(TagentSettings settings, string state, string failure)
        {
            bool off = settings.Mode == TagentMode.Off;
            string next = off ? "Tagent 已关闭" : TagentWindow.Caption(settings) + "\r\n" + state;
            bool failed = !off && state.Contains("失败");
            string description = off ? next : "Tagent · " + next.Replace("\r\n", " · ");
            if (failed && !String.IsNullOrWhiteSpace(failure)) description += "\r\n" + failure;
            // Use the project's existing half-second refresh. Only the three
            // rings change emphasis, and only while work is in progress.
            if (AccessibleName == description)
            {
                if (planning) { phase = (phase + 1) % 4; Invalidate(); }
                return false;
            }
            hollow = off || state == "未共享" || state == "待命";
            planning = !off && !failed && state.Contains("规划中") && !SystemInformation.HighContrast;
            phase = 0;
            tone = off ? Thixis.Muted : failed ?
                (Thixis.Dark ? Color.FromArgb(255, 172, 150) : Color.FromArgb(175, 48, 30)) :
                state.StartsWith("等待目的", StringComparison.Ordinal) ?
                (Thixis.Dark ? Color.FromArgb(247, 199, 111) : Color.FromArgb(153, 95, 12)) : Thixis.Teal;
            ForeColor = off ? Thixis.Muted : failed ? tone : Thixis.Ink;
            Text = next;
            AccessibleName = description;
            return true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            float s = g.DpiX / 96;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var dot = new SolidBrush(tone))
                for (int y = -2; y <= 2; y++)
                    for (int x = -2; x <= 2; x++)
                    {
                        int distance = Math.Abs(x) + Math.Abs(y);
                        if (distance > 2 || (hollow && distance < 2)) continue;
                        float r = (distance == 0 ? 2.8f : distance == 1 ? 1.25f : 1.85f) * s;
                        if (planning && distance == 2 - Math.Abs(2 - phase)) r += .75f * s;
                        g.FillEllipse(dot, (16 + 5 * x) * s - r, Height / 2f + 5 * y * s - r, 2 * r, 2 * r);
                    }
        }
    }

    internal sealed class TagentWindow : AcrylicWindow
    {
        // Keep endpoint and variable drafts independent across providers.
        // In particular, never carry an online credential over to localhost.
        private sealed class ApiFields
        {
            private readonly TextBox endpoint = new TextBox { MaxLength = 2048 };
            private readonly TextBox model = new TextBox { MaxLength = 256 };
            private readonly TextBox key = new TextBox { MaxLength = 128 };
            private readonly Dictionary<TagentProvider, TagentSettings> drafts = new Dictionary<TagentProvider, TagentSettings>();
            private TagentProvider current;

            internal void ReadInto(TagentSettings settings)
            {
                settings.Provider = current ?? TagentProvider.Custom;
                settings.Endpoint = endpoint.Text.Trim();
                settings.Model = model.Text.Trim();
                settings.KeyVariable = key.Text.Trim();
            }

            private void Switch(TagentProvider provider)
            {
                if (provider == null || provider == current) return;
                if (current != null)
                {
                    var previous = new TagentSettings();
                    ReadInto(previous);
                    drafts[current] = previous;
                }
                current = provider;
                TagentSettings saved;
                drafts.TryGetValue(current, out saved);
                endpoint.ReadOnly = current != TagentProvider.Custom;
                endpoint.Text = endpoint.ReadOnly || saved == null ? current.Endpoint : saved.Endpoint;
                endpoint.SelectionStart = 0;
                model.Text = saved == null ? current.Model : saved.Model;
                key.Text = saved == null ? current.KeyVariable : saved.KeyVariable;
            }

            public TableLayoutPanel Panel(TagentSettings settings, TagentMode mode)
            {
                bool local = mode == TagentMode.Local;
                var rows = new List<Control>();
                if (local)
                {
                    endpoint.Text = "http://127.0.0.1:11434/v1";
                    if (settings.Mode == mode)
                    {
                        endpoint.Text = settings.Endpoint;
                        model.Text = settings.Model;
                        key.Text = settings.KeyVariable;
                    }
                }
                else
                {
                    var picker = new AcrylicPicker("选择服务商") { AccessibleName = "服务商" };
                    picker.Items.AddRange(new object[] { TagentProvider.DeepSeek, TagentProvider.Qwen,
                        TagentProvider.Kimi, TagentProvider.Glm, TagentProvider.OpenAI, TagentProvider.Custom });
                    picker.SelectedIndexChanged += delegate { Switch(picker.SelectedItem as TagentProvider); };
                    var initial = TagentProvider.OpenAI;
                    if (settings.Mode == mode && !String.IsNullOrEmpty(settings.Endpoint))
                    {
                        initial = settings.Provider;
                        drafts[initial] = settings.Copy();
                    }
                    picker.SelectedItem = initial;
                    rows.Add(Input("服务商", picker, Glyph.Users, ""));
                }
                rows.Add(Input("接口地址", endpoint, Glyph.Network, local ? "本机服务的基础地址" : "HTTPS 基础地址，不含 /chat/completions"));
                rows.Add(Input("模型 ID", model, Glyph.Document, local ? "填写本机服务中的模型名称" : "填写服务商提供的模型 ID"));
                rows.Add(Input("密钥环境变量", key, Glyph.Key, local ? "可选，仅填变量名" : "仅填变量名，请勿输入密钥"));
                return Rows(rows.ToArray());
            }
        }

        private readonly ApiFields local = new ApiFields(), online = new ApiFields();
        private readonly TextBox server = new TextBox(), weights = new TextBox();
        private readonly CheckBox high = new AcrylicCheckBox {
            Text = "同一项目有多个 Agent 时使用高推理等级（需模型支持）", Anchor = AnchorStyles.Left };
        private readonly Label status = new Label();
        private readonly Label hint = Note("");
        private readonly Label notice = Note("");
        private readonly TableLayoutPanel tabs = Thixis.Row(25, 25, 25, 25);
        private readonly Panel body = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        private readonly bool sharing;
        private TagentMode selected;
        public TagentSettings Settings { get; private set; }

        public TagentWindow(TagentSettings settings, bool sharing)
        {
            this.sharing = sharing;
            var card = MainLayout("Tagent", status);
            Brand.State("当前 · " + Caption(settings), settings.Mode == TagentMode.Off ? Thixis.Muted : Thixis.Ready);
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = MinimizeBox = MaximizeBox = false;
            card.RowCount = 6;
            foreach (int h in new[] { 48, 34, 176, 34, 0, 48 })
                card.RowStyles.Add(h == 0 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.Absolute, h));
            card.Controls.Add(tabs, 0, 0);
            card.Controls.Add(hint, 0, 1);
            card.Controls.Add(body, 0, 2);
            card.Controls.Add(high, 0, 3);
            card.Controls.Add(notice, 0, 4);

            server.Text = settings.ServerPath;
            weights.Text = settings.WeightsPath;
            high.Checked = settings.HighReasoning;
            AddTab(TagentMode.Off, Rows(
                Step(Glyph.Users, "说明目的", "远程 Agent 选定项目后，先提交任务并等待答复。"),
                Step(Glyph.Folder, "了解项目", "Tagent 根据所选项目的目录和文档介绍工程概况。"),
                Step(Glyph.Check, "分配任务", "同一项目有多名 Agent 时，Tagent 会协调分工和验证顺序。")));
            AddTab(TagentMode.Local, local.Panel(settings, TagentMode.Local));
            AddTab(TagentMode.Gguf, Rows(
                Input("推理程序", server, Glyph.Terminal, "llama-server.exe", "llama-server.exe"),
                Input("本地权重", weights, Glyph.Document, "选择 .gguf 文件", "*.gguf"),
                Note("请使用可信的本地程序和权重。Tagent 会按需在本机启动 llama.cpp 服务。")));
            AddTab(TagentMode.Online, online.Panel(settings, TagentMode.Online));
            SelectMode(settings.Mode);

            var actions = Thixis.Row(100, -110, -146);
            var cancel = new AcrylicButton("取消", Glyph.None) { DialogResult = DialogResult.Cancel, Dock = DockStyle.Fill };
            var apply = new AcrylicButton("应用设置", Glyph.Check, true) { Dock = DockStyle.Fill };
            apply.Click += delegate { Apply(); };
            actions.Controls.Add(cancel, 1, 0);
            actions.Controls.Add(apply, 2, 0);
            card.Controls.Add(actions, 0, 5);
            CancelButton = cancel;
            AcceptButton = apply;
        }

        public static string Caption(TagentSettings settings)
        {
            if (settings.Mode != TagentMode.Online) return Caption(settings.Mode);
            return "线上 · " + settings.Provider.Name.Split(' ')[0];
        }

        private static string Caption(TagentMode mode)
        {
            switch (mode)
            {
                case TagentMode.Local: return "本地服务";
                case TagentMode.Online: return "线上 API";
                case TagentMode.Gguf: return "GGUF 权重";
                default: return "关闭";
            }
        }

        private void AddTab(TagentMode mode, Control page)
        {
            var button = new AcrylicButton(Caption(mode), Glyph.None) { Dock = DockStyle.Fill, Tag = mode };
            button.Click += delegate { SelectMode(mode); };
            tabs.Controls.Add(button);
            page.Tag = mode;
            body.Controls.Add(page);
        }

        private void SelectMode(TagentMode mode)
        {
            selected = mode;
            foreach (AcrylicButton button in tabs.Controls)
            {
                button.Primary = (TagentMode)button.Tag == mode;
                button.AccessibleName = button.Text + (button.Primary ? "，已选中" : "");
                button.Invalidate();
            }
            foreach (Control page in body.Controls) page.Visible = (TagentMode)page.Tag == mode;
            high.Visible = mode != TagentMode.Off;
            hint.ForeColor = Thixis.Ink;
            switch (mode)
            {
                case TagentMode.Local:
                    hint.Text = "通过回环地址连接本机的 Ollama、LM Studio 或 llama.cpp 等服务。";
                    break;
                case TagentMode.Gguf:
                    hint.Text = "选择本机磁盘上的 llama.cpp 服务程序和已有的 GGUF 模型文件。";
                    break;
                case TagentMode.Online:
                    hint.Text = "选择服务商后可修改模型 ID 和变量名。请勿粘贴密钥。";
                    break;
                default:
                    hint.Text = "选择模型并应用后，Tagent 会按以下流程接待远程 Agent。";
                    break;
            }
            notice.Text = mode == TagentMode.Off ? "关闭 Tagent 后，Thixis 不调用模型。项目读写权限保持不变。" :
                (mode == TagentMode.Online ? "线上服务会收到项目名、根目录条目、文档片段和访问目的。" : "") +
                "同项目的 Agent 可能看到彼此的目的，请勿填写机密信息。";
            status.ForeColor = Thixis.Muted;
            status.Text = "设置仅在本次 Host 运行期间有效。" + (sharing ? "应用后将断开项目连接并更换项目码。" : "");
        }

        internal TagentSettings Draft()
        {
            var next = new TagentSettings { Mode = selected, HighReasoning = selected != TagentMode.Off && high.Checked };
            if (selected == TagentMode.Local || selected == TagentMode.Online)
                (selected == TagentMode.Local ? local : online).ReadInto(next);
            if (selected == TagentMode.Gguf)
            {
                next.ServerPath = server.Text.Trim();
                next.WeightsPath = weights.Text.Trim();
            }
            return next;
        }

        private void Apply()
        {
            if (HostInput.RemoteMessageTag() != IntPtr.Zero) return;
            var next = Draft();
            try { next.Validate(); }
            catch (ArgumentException ex) { status.Text = ex.Message; status.ForeColor = Thixis.Alert; return; }
            if (selected == TagentMode.Online && MessageBox.Show(this,
                "是否允许以下服务处理本次 Host 运行期间共享的所有项目？\r\n\r\n" +
                next.Provider.Name + "  /  " + next.Model + "\r\n" + next.Endpoint +
                "\r\n使用 " + next.KeyVariable + " 中的密钥进行认证。" +
                "\r\n\r\n收到访问目的后，Tagent 会发送所选项目名、根目录条目、README.md、AGENTS.md 和 CONTRIBUTING.md 片段，以及同项目 Agent 的访问目的。请确认这些内容可对外提供。服务商可能收费。",
                "确认使用线上 API", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            Settings = next;
            DialogResult = DialogResult.OK;
        }

        private static Label Note(string text)
        {
            return new Label { Dock = DockStyle.Fill, Margin = Padding.Empty, Text = text, UseMnemonic = false,
                TextAlign = ContentAlignment.MiddleLeft, ForeColor = Thixis.Muted, AutoEllipsis = true };
        }

        private static TableLayoutPanel Rows(params Control[] rows)
        {
            var panel = Thixis.Row(100);
            panel.RowCount = rows.Length;
            panel.RowStyles.Clear();
            foreach (var row in rows)
            {
                panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / rows.Length));
                panel.Controls.Add(row);
            }
            return panel;
        }

        private static Control Step(Glyph icon, string title, string detail)
        {
            var row = Thixis.Row(-32, -90, 100);
            row.Paint += delegate(object sender, PaintEventArgs e) {
                float s = e.Graphics.DpiX / 96;
                Art.Icon(e.Graphics, icon, 3 * s, row.Height / 2f - 10 * s, 20 * s, Thixis.Teal);
            };
            var name = Note(title);
            name.ForeColor = Thixis.Ink;
            row.Controls.Add(name, 1, 0);
            row.Controls.Add(Note(detail), 2, 0);
            return row;
        }

        private static Control Input(string caption, Control box, Glyph icon, string placeholder, string file = null)
        {
            box.AccessibleName = caption;
            var row = file == null ? Thixis.Row(-112, 100) : Thixis.Row(-112, 100, -90);
            row.Controls.Add(Note(caption), 0, 0);
            row.Controls.Add(new Field(box, icon, placeholder) { Margin = new Padding(0, 3, 0, 3) }, 1, 0);
            if (file != null)
            {
                var browse = new AcrylicButton("浏览", Glyph.Folder) { Dock = DockStyle.Fill, AccessibleName = "选择" + caption };
                browse.Click += delegate {
                    using (var dialog = new OpenFileDialog { Title = "选择" + caption, Filter = caption + "|" + file,
                        CheckFileExists = true, RestoreDirectory = true })
                        if (dialog.ShowDialog(row.FindForm()) == DialogResult.OK) box.Text = dialog.FileName;
                };
                row.Controls.Add(browse, 2, 0);
            }
            return row;
        }
    }
}
