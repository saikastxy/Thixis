using System;
using System.Drawing;
using System.Security.Authentication;
using System.Threading;
using System.Windows.Forms;
using LanDesktop.Direct;

namespace LanDesktop.Controller
{
    internal sealed class ControllerProjectWindow : ProjectWindow
    {
        private readonly TextBox address = new TextBox { AccessibleName = "被控端 IPv4 地址", MaxLength = 15 };
        private readonly TextBox code = new TextBox { AccessibleName = "项目码", UseSystemPasswordChar = true, MaxLength = 40 };
        private readonly AcrylicButton connect = new AcrylicButton("获取项目", Glyph.Connect, true);
        private readonly Button choose = new AcrylicButton("使用所选项目", Glyph.Check, true);
        private readonly Button assign = new AcrylicButton("由 Agent 选择", Glyph.Users);
        private readonly Label hint;
        private ProjectClient client;
        private ProjectOption[] options;
        private bool published, busy;
        private string displayedTagent;

        public ControllerProjectWindow(string initial)
            : base("选择 Agent 项目", 3, "输入被控端地址和项目码，获取可用项目。", 36, 46, 42, 0, 61, 52)
        {
            address.Text = initial ?? "";
            address.TextChanged += delegate { UpdateTitle(); };
            var labels = Thixis.Row(-192, 100);
            labels.Controls.Add(Caption("被控端 IPv4", true), 0, 0);
            labels.Controls.Add(Caption("项目码", true), 1, 0);
            Card.Controls.Add(labels, 0, 0);
            var login = Thixis.Row(-185, 100, -132);
            login.Controls.Add(new Field(address, Glyph.Network, "192.168.1.20"), 0, 0);
            login.Controls.Add(new Field(code, Glyph.Key, "从被控端复制项目码") { Margin = new Padding(7, 0, 0, 0) }, 1, 0);
            connect.Dock = DockStyle.Fill;
            connect.Margin = new Padding(7, 0, 0, 0);
            login.Controls.Add(connect, 2, 0);
            Card.Controls.Add(login, 0, 1);
            Card.Controls.Add(Caption("被控端共享的项目", true), 0, 2);
            hint = Caption("");
            Card.Controls.Add(hint, 0, 4);
            Card.Controls.Add(Actions(choose, assign), 0, 5);
            connect.Click += delegate
            {
                if (client == null) LoadProjects();
                else Disconnect("项目已断开，原会话 ID 已失效。");
            };
            choose.Click += delegate { Publish(false); };
            assign.Click += delegate { Publish(true); };
            Projects.SelectedIndexChanged += delegate { UpdateButtons(); };
            Projects.DoubleClick += delegate { if (choose.Enabled) Publish(false); };
            RefreshTimer.Tick += delegate
            {
                if (client == null) return;
                if (client.Closed) Disconnect("项目连接已结束，请重新获取项目。", true);
                else if (published && client.Selected != null && Projects.Enabled) ShowSelection();
                else if (published && client.Selected != null && client.TagentState != displayedTagent) ShowAgentState();
            };
            Disconnect("桌面共享会同时开启 Agent。也可以在被控端的「Agent 项目」中单独开启。");
        }

        private void UpdateTitle()
        {
            var selected = client == null ? null : client.Selected;
            Text = "项目 · " + (address.Text.Trim().Length == 0 ? "新连接" : address.Text.Trim()) +
                (selected == null ? "" : " · " + selected.Name + (selected.AgentId == null ? "" : " · " + selected.AgentId));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                RefreshTimer.Dispose();
                if (client != null) client.Dispose();
                client = null;
            }
            base.Dispose(disposing);
        }

        private void UpdateButtons()
        {
            UpdateTitle();
            bool idle = client == null;
            address.Enabled = code.Enabled = idle;
            connect.Text = idle ? "获取项目" : "断开";
            connect.Symbol = idle ? Glyph.Connect : Glyph.Stop;
            connect.Primary = idle;
            connect.Danger = !idle;
            assign.Enabled = !busy && !published && options != null;
            choose.Enabled = assign.Enabled && Projects.SelectedIndex >= 0;
            ShowProjects();
            AcceptButton = idle ? connect : choose.Enabled ? choose : null;
        }

        private void RunNetwork(ProjectClient current, Action work, Action done)
        {
            busy = true;
            UpdateButtons();
            ThreadPool.QueueUserWorkItem(delegate
            {
                Exception error = null;
                try { work(); }
                catch (Exception ex) { error = ex; }
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        if (current != client || IsDisposed || Disposing) return;
                        busy = false;
                        if (error != null)
                        {
                            Disconnect(error is AuthenticationException ? "项目码错误，请核对被控端是否已开启项目共享。" :
                                "项目连接失败。" + error.Message, true);
                            return;
                        }
                        try { done(); }
                        catch (Exception ex) { Disconnect("无法启用项目。" + ex.Message, true); }
                    });
                }
                catch (InvalidOperationException) { current.Dispose(); }
            });
        }

        private void LoadProjects()
        {
            var current = client = new ProjectClient(address.Text.Trim());
            string secret = code.Text;
            Brand.State("正在验证", Thixis.Accent);
            Report("正在核对项目码并读取列表…");
            ProjectOption[] list = null;
            RunNetwork(current, delegate { list = current.Connect(secret); }, delegate
            {
                if (list.Length == 0)
                {
                    code.Clear();
                    Disconnect("暂无项目。请在远程桌面打开 Host → Agent 项目，添加目录后用新项目码重连。");
                    return;
                }
                options = list;
                code.Clear();
                foreach (var item in list)
                    Projects.Items.Add(new Row(item.Name, address.Text.Trim() + "　·　" +
                        (item.ReadOnly ? "可读取文件与交接记录" : "可直接保存文件与交接记录"), item.ReadOnly));
                if (list.Length == 1) Projects.SelectedIndex = 0;
                Brand.State("等待选择", Thixis.Accent);
                hint.Text = current.TagentState == null ? "你可以指定项目，也可以交给 Agent 选择。每条连接只能使用一个项目。" :
                    "已启用 Tagent。每个 Agent 请单独连接，选择项目后需说明访问目的。";
                Report(current.Summary);
                UpdateButtons();
                RefreshTimer.Start();
            });
        }

        private void Publish(bool delegateChoice)
        {
            if (!assign.Enabled || (!delegateChoice && !choose.Enabled)) return;
            var current = client;
            string id = delegateChoice ? null : options[Projects.SelectedIndex].Id;
            RunNetwork(current, delegate
            {
                if (id != null) current.Select(id);
                current.Publish();
            }, delegate
            {
                published = true;
                UpdateButtons();
                if (current.Selected != null) ShowSelection();
                else
                {
                    Brand.State("等待 Agent 选择", Thixis.Accent);
                    hint.Text = "Agent 可通过 project_list 查看列表，再用 project_select 选择一个项目。";
                    Report(current.Summary);
                }
            });
        }

        private void ShowSelection()
        {
            var selected = client.Selected;
            Projects.Items.Clear();
            Projects.Items.Add(new Row(selected.Name, address.Text.Trim() + "　·　已锁定此连接的访问范围", selected.ReadOnly));
            Projects.Enabled = false;
            UpdateButtons();
            ShowAgentState();
        }

        private void ShowAgentState()
        {
            displayedTagent = client.TagentState;
            Brand.State(displayedTagent == null ? "MCP 已就绪" : SessionInfo.TagentLabel(displayedTagent),
                displayedTagent == "failed" ? Thixis.Alert : displayedTagent == null || displayedTagent == "ready" ? Thixis.Ready : Thixis.Accent);
            switch (displayedTagent)
            {
                case "purpose_required":
                    hint.Text = "请让 Agent 用 project_purpose 说明目标和范围。目的可能发送给在线模型，请勿包含敏感信息。";
                    break;
                case "waiting":
                    hint.Text = "请让 Agent 用 project_tagent 查询答复，收到项目介绍和协作安排后再继续。";
                    break;
                case "failed":
                    hint.Text = "请在 Host 检查模型设置，再让 Agent 用 project_purpose 提交相同目的重试。";
                    break;
                default:
                    hint.Text = "请让 Agent 用 project_sessions 查找此连接，再用 project_context 获取目录、说明文档和最新交接记录。";
                    break;
            }
            Report(client.Summary);
        }

        private void Disconnect(string message, bool error = false)
        {
            RefreshTimer.Stop();
            if (client != null) client.Dispose();
            client = null;
            options = null;
            published = busy = false;
            Projects.Items.Clear();
            Projects.Enabled = true;
            UpdateButtons();
            Brand.State("未连接", Thixis.Muted);
            hint.Text = "项目连接仅提供文件与上下文。多台控制端可连接同一个项目，修改文件时会检查版本。";
            Report(message, error);
        }
    }
}
