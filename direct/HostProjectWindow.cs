using System;
using System.Collections.Generic;
using System.Windows.Forms;
using LanDesktop.Controller;

namespace LanDesktop.Direct
{
    internal sealed class HostProjectWindow : ProjectWindow
    {
        private readonly LanSubnet local;
        private readonly List<ProjectFiles> grants = new List<ProjectFiles>();
        private readonly Button add = new AcrylicButton("添加文件夹", Glyph.Folder);
        private readonly Button change = new AcrylicButton("允许读写", Glyph.Shield);
        private readonly Button remove = new AcrylicButton("移除项目", Glyph.None);
        private readonly Button copy = new AcrylicButton("复制项目码", Glyph.Copy);
        private readonly AcrylicButton share = new AcrylicButton("开始项目共享", Glyph.Share, true);
        private readonly TextBox code = new TextBox { ReadOnly = true, AccessibleName = "项目码" };
        private readonly Label connections;
        private readonly ToolTip details = new ToolTip();
        private ProjectServer server;

        public HostProjectWindow(LanSubnet local)
            : base("共享 Agent 项目", 1, "添加允许访问的项目文件夹，默认只读。", 36, 0, 49, 36, 44, 56, 50)
        {
            this.local = local;
            Card.Controls.Add(Caption("共享项目　·　" + Ipv4.Format(local.Address), true), 0, 0);
            Card.Controls.Add(Actions(add, change, remove), 0, 2);
            Card.Controls.Add(Caption("项目码　·　每次开始共享时生成，停止后失效", true), 0, 3);
            var codeRow = Thixis.Row(100, -148);
            codeRow.Controls.Add(new Field(code, Glyph.Key, "开始共享后显示"), 0, 0);
            copy.Dock = DockStyle.Fill;
            copy.Margin = new Padding(8, 0, 0, 0);
            codeRow.Controls.Add(copy, 1, 0);
            Card.Controls.Add(codeRow, 0, 4);
            connections = Caption("");
            Card.Controls.Add(connections, 0, 5);
            Card.Controls.Add(Actions(share), 0, 6);
            add.Click += delegate { AddFolder(); };
            remove.Click += delegate
            {
                int index = Projects.SelectedIndex;
                if (index < 0 || server != null) return;
                grants.RemoveAt(index);
                Projects.Items.RemoveAt(index);
                if (grants.Count != 0) Projects.SelectedIndex = Math.Min(index, grants.Count - 1);
                UpdateButtons();
            };
            change.Click += delegate
            {
                int index = Projects.SelectedIndex;
                if (index < 0 || server != null) return;
                var old = grants[index];
                try
                {
                    var grant = new ProjectFiles(old.Root, !old.ReadOnly);
                    grants[index] = grant;
                    Projects.Items[index] = new Row(grant.Name, grant.Root, grant.ReadOnly);
                    UpdateButtons();
                    Report(grant.ReadOnly ? "已设为只读。" : "已允许直接保存文件和交接记录，请确认该目录可供协作。");
                }
                catch (Exception ex) { Report(ex.Message, true); }
            };
            Projects.SelectedIndexChanged += delegate { UpdateButtons(); };
            copy.Click += delegate
            {
                if (server == null) return;
                try { Clipboard.SetText(server.Code); Report("项目码已复制，请仅交给受信任的协作者。"); }
                catch (Exception) { Report("复制失败，请手动复制项目码。", true); }
            };
            share.Click += delegate
            {
                if (server != null) { StopSharing("已停止共享，原项目码和所有连接均已失效。"); return; }
                try
                {
                    HostDesktop.RequireAvailable();
                    server = new ProjectServer(local, grants.ToArray());
                    code.Text = server.Code;
                    Brand.State("共享中", Thixis.Ready);
                    UpdateButtons();
                    RefreshPeers();
                    RefreshTimer.Start();
                    Report("将上方 IP 和项目码交给控制端。连接仅提供项目文件和上下文。");
                }
                catch (Exception ex) { StopSharing("无法开始项目共享。" + ex.Message, true); }
            };
            RefreshTimer.Tick += delegate { RefreshPeers(); };
            FormClosed += delegate { if (server != null) server.Dispose(); details.Dispose(); };
            StopSharing("只共享项目文件，不开放屏幕、键鼠或终端。");
        }

        private void AddFolder()
        {
            if (server != null) return;
            using (var dialog = new FolderBrowserDialog { Description = "选择可供 Agent 访问的项目根目录", ShowNewFolderButton = false })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try { AddProject(dialog.SelectedPath); }
                catch (Exception ex) { Report(ex.Message, true); }
            }
        }

        internal void AddProject(string path)
        {
            if (server != null) throw new InvalidOperationException("请先停止共享。");
            var grant = new ProjectFiles(path, true);
            ProjectFiles.CheckGrant(grants, grant);
            grants.Add(grant);
            Projects.SelectedIndex = Projects.Items.Add(new Row(grant.Name, grant.Root, true));
            Report("已添加只读项目。需要协作编辑时，选中项目后点击「允许读写」。");
            UpdateButtons();
        }

        private void UpdateButtons()
        {
            bool idle = server == null;
            int index = Projects.SelectedIndex;
            add.Enabled = idle && grants.Count < 32;
            remove.Enabled = change.Enabled = idle && index >= 0 && index < grants.Count;
            change.Text = index >= 0 && index < grants.Count && !grants[index].ReadOnly ? "设为只读" : "允许读写";
            share.Enabled = grants.Count > 0;
            copy.Enabled = !idle;
            share.Text = idle ? "开始项目共享" : "停止项目共享";
            share.Primary = idle;
            share.Danger = !idle;
            share.Symbol = idle ? Glyph.Share : Glyph.Stop;
            ShowProjects();
        }

        private void RefreshPeers()
        {
            if (server == null) return;
            if (server.Stopped || !HostDesktop.Available()) { StopSharing("共享已结束，请检查本机桌面和网络。"); return; }
            string[] peers = server.Connections;
            string text = peers.Length == 0 ? "等待连接　·　可同时接入 8 台控制端" :
                "已连接 " + peers.Length + " 台　·　" + String.Join("　/　", peers);
            if (text == connections.Text) return;
            connections.Text = text;
            details.SetToolTip(connections, String.Join("\r\n", peers));
        }

        public void StopSharing(string reason, bool failed = false)
        {
            RefreshTimer.Stop();
            if (server != null) server.Dispose();
            server = null;
            code.Clear();
            Brand.State("未共享", Thixis.Muted);
            connections.Text = "持码者可从列表中选择项目。读写权限允许直接修改和新建文本文件，无需逐次确认。";
            details.SetToolTip(connections, "");
            UpdateButtons();
            Report(reason, failed);
        }
    }
}
