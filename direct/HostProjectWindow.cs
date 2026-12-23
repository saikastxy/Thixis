using System;
using System.Collections.Generic;
using System.Windows.Forms;
using LanDesktop.Controller;

namespace LanDesktop.Direct
{
    internal sealed class HostProjectWindow : ProjectWindow
    {
        private readonly ProjectSharing sharing;
        private readonly Action<bool> setLocalDialogOpen;
        private readonly Func<IntPtr, bool> acceptsInput;
        private readonly Func<IntPtr, bool> acceptsManagementInput;
        private readonly Button add = new AcrylicButton("添加文件夹", Glyph.Folder);
        private readonly Button change = new AcrylicButton("允许读写", Glyph.Shield);
        private readonly Button remove = new AcrylicButton("移除项目", Glyph.None);
        private readonly Button copy = new AcrylicButton("复制项目码", Glyph.Copy);
        private readonly AcrylicButton share = new AcrylicButton("开始项目共享", Glyph.Share, true);
        private readonly CheckBox keep = new AcrylicCheckBox { Text = "停止桌面后继续共享项目", Anchor = AnchorStyles.Left };
        private readonly TextBox code = new TextBox { ReadOnly = true, AccessibleName = "项目码" };
        private readonly Label connections;
        private readonly Label network;
        private readonly TagentIndicator tagent = new TagentIndicator();
        private LanSubnet currentNetwork;
        private readonly ToolTip details = new ToolTip();

        public HostProjectWindow(LanSubnet local, ProjectSharing sharing, Action<bool> setLocalDialogOpen,
            Func<IntPtr, bool> acceptsInput, Func<IntPtr, bool> acceptsManagementInput)
            : base("共享 Agent 项目", 1, "添加允许访问的项目文件夹，默认只读。", 50, 0, 49, 32, 44, 46, 50)
        {
            this.sharing = sharing;
            this.setLocalDialogOpen = setLocalDialogOpen;
            this.acceptsInput = acceptsInput;
            this.acceptsManagementInput = acceptsManagementInput;
            network = Caption("", true);
            UpdateNetwork(local);
            var heading = Thixis.Row(-218, 100, -118);
            heading.Margin = new Padding(0, 0, 0, 4);
            var configure = new AcrylicButton("Tagent 设置", Glyph.None) { Dock = DockStyle.Fill, Margin = Padding.Empty };
            configure.Click += delegate { ConfigureTagent(HostInput.RemoteMessageTag()); };
            heading.Controls.Add(network, 0, 0);
            heading.Controls.Add(tagent, 1, 0);
            heading.Controls.Add(configure, 2, 0);
            Card.Controls.Add(heading, 0, 0);
            Card.Controls.Add(Actions(add, change, remove), 0, 2);
            Card.Controls.Add(Caption("项目码　·　更改清单或权限会断开项目连接并生成新码", true), 0, 3);
            var codeRow = Thixis.Row(100, -148);
            codeRow.Controls.Add(new Field(code, Glyph.Key, "开始共享后显示"), 0, 0);
            copy.Dock = DockStyle.Fill;
            copy.Margin = new Padding(8, 0, 0, 0);
            codeRow.Controls.Add(copy, 1, 0);
            Card.Controls.Add(codeRow, 0, 4);
            connections = Caption("");
            Card.Controls.Add(connections, 0, 5);
            var actions = Thixis.Row(52, 48);
            share.Dock = DockStyle.Fill;
            share.Margin = new Padding(0, 8, 0, 0);
            keep.Margin = new Padding(14, 8, 0, 0);
            actions.Controls.Add(share, 0, 0);
            actions.Controls.Add(keep, 1, 0);
            Card.Controls.Add(actions, 0, 6);
            keep.CheckedChanged += delegate
            {
                if (keep.Checked == sharing.KeepAfterDesktop) return;
                if (ManagementAction()) sharing.SetKeepAfterDesktop(keep.Checked);
                else keep.Checked = sharing.KeepAfterDesktop;
            };
            add.Click += delegate { AddFolder(HostInput.RemoteMessageTag(), SelectFolder); };
            remove.Click += delegate
            {
                int index = Projects.SelectedIndex;
                if (index < 0 || !ManagementAction()) return;
                var grants = new List<ProjectFiles>(sharing.Projects);
                grants.RemoveAt(index);
                try { Apply(grants, Math.Min(index, grants.Count - 1), "已移除项目。"); }
                catch (Exception ex) { Report(ex.Message, true); }
            };
            change.Click += delegate { TogglePermission(HostInput.RemoteMessageTag()); };
            Projects.SelectedIndexChanged += delegate { UpdateButtons(); };
            copy.Click += delegate
            {
                if (sharing.Server == null || !ManagementAction()) return;
                try { Clipboard.SetText(sharing.Server.Code); Report("项目码已复制，请仅交给受信任的协作者。"); }
                catch (Exception) { Report("复制失败，请手动复制项目码。", true); }
            };
            share.Click += delegate
            {
                if (!ManagementAction()) return;
                try
                {
                    if (sharing.WithDesktop)
                    {
                        sharing.ResetCode();
                        Report("已断开项目连接并生成新项目码，桌面共享继续。");
                    }
                    else if (sharing.Server != null) sharing.Stop();
                    else sharing.Start(currentNetwork, false);
                }
                catch (Exception ex) { Report("无法更新项目共享。" + ex.Message, true); }
            };
            RefreshTimer.Tick += delegate { RefreshPeers(); };
            sharing.Changed += RefreshState;
            FormClosed += delegate { sharing.Changed -= RefreshState; details.Dispose(); };
            ShowGrants(0);
            RefreshState();
        }

        private void ConfigureTagent(IntPtr tag)
        {
            if (tag != IntPtr.Zero || sharing.WithDesktop)
            {
                Report("请先停止桌面共享，再由机主在本机设置 Tagent。", true);
                return;
            }
            setLocalDialogOpen(true);
            try
            {
                using (var dialog = new TagentWindow(sharing.Tagent, sharing.Server != null))
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    sharing.ConfigureTagent(dialog.Settings);
                    Report("已" + (dialog.Settings.Mode == TagentMode.Off ? "关闭" : "启用") + " Tagent。" +
                        (sharing.Server == null ? "退出 Host 后设置失效。" : "原项目码和项目连接已失效。"));
                }
            }
            catch (Exception ex) { Report("未能更改 Tagent 设置。" + ex.Message, true); }
            finally { setLocalDialogOpen(false); }
        }

        internal void UpdateNetwork(LanSubnet local)
        {
            currentNetwork = local;
            network.Text = "共享项目 · " + Ipv4.Format(local.Address);
        }

        private bool ManagementAction()
        {
            return ManagementAction(HostInput.RemoteMessageTag());
        }

        private bool ManagementAction(IntPtr tag)
        {
            if (acceptsManagementInput(tag)) return true;
            Report("请使用当前有效的桌面控制码连接后管理项目。", true);
            return false;
        }

        internal void TogglePermission(IntPtr tag)
        {
            int index = Projects.SelectedIndex;
            if (index < 0 || !ManagementAction(tag)) return;
            var grants = new List<ProjectFiles>(sharing.Projects);
            var old = grants[index];
            try
            {
                var grant = new ProjectFiles(old.Root, !old.ReadOnly);
                grants[index] = grant;
                Apply(grants, index, grant.ReadOnly ? "已设为只读。" : "已允许直接保存文件和交接记录。");
            }
            catch (Exception ex) { Report(ex.Message, true); }
        }

        private string SelectFolder()
        {
            using (var dialog = new FolderBrowserDialog { Description = "选择要以只读方式共享给 Agent 的项目文件夹", ShowNewFolderButton = false })
                return dialog.ShowDialog(this) == DialogResult.OK ? dialog.SelectedPath : null;
        }

        internal void AddFolder(IntPtr tag, Func<string> selectFolder)
        {
            const string retry = "桌面连接已变化，请重新选择项目文件夹。";
            if (!acceptsInput(tag)) { Report(retry, true); return; }
            try
            {
                // Pause temporary guests while the local user chooses a directory.
                bool local = tag == IntPtr.Zero;
                string path;
                if (local) setLocalDialogOpen(true);
                try { path = selectFolder(); }
                finally { if (local) setLocalDialogOpen(false); }
                if (path == null) return;
                if (!acceptsInput(tag)) { Report(retry, true); return; }
                AddProject(path);
            }
            catch (Exception ex) { Report(ex.Message, true); }
        }

        internal void AddProject(string path)
        {
            sharing.AddFolder(path);
            Report("已添加只读项目。选中项目后可点击「允许读写」。" +
                (sharing.Server == null ? "" : "原项目码和项目连接已失效。"));
        }

        private void Apply(List<ProjectFiles> grants, int index, string message)
        {
            sharing.SetProjects(grants);
            ShowGrants(index);
            Report(message + (sharing.Server == null ? "" : "原项目码和项目连接已失效。"));
        }

        private void ShowGrants(int index)
        {
            Projects.Items.Clear();
            foreach (var grant in sharing.Projects)
                Projects.Items.Add(new Row(grant.Name, grant.Root, grant.ReadOnly));
            if (Projects.Items.Count > 0) Projects.SelectedIndex = index;
            UpdateButtons();
        }

        private void UpdateButtons()
        {
            var grants = sharing.Projects;
            bool idle = sharing.Server == null;
            int index = Projects.SelectedIndex;
            add.Enabled = grants.Count < 32;
            remove.Enabled = change.Enabled = index >= 0 && index < grants.Count;
            change.Text = index >= 0 && index < grants.Count && !grants[index].ReadOnly ? "设为只读" : "允许读写";
            share.Enabled = !idle || (!sharing.WithDesktop && grants.Count > 0);
            copy.Enabled = !idle;
            share.Text = sharing.WithDesktop ? "断开项目连接并重置项目码" : idle ? "开始项目共享" : "停止项目共享";
            share.Primary = idle;
            share.Danger = !idle;
            share.Symbol = sharing.WithDesktop ? Glyph.Refresh : idle ? Glyph.Share : Glyph.Stop;
            ShowProjects();
        }

        private void RefreshPeers()
        {
            var server = sharing.Server;
            string state = server == null ? "未共享" : server.TagentStatus;
            string failure = server != null && state.Contains("失败") ? server.TagentFailure : null;
            if (tagent.UpdateState(sharing.Tagent, state, failure)) details.SetToolTip(tagent, tagent.AccessibleName);
            if (server == null) return;
            string[] peers = server.Connections;
            string text = peers.Length == 0 ? "等待连接　·　可同时接入 8 台控制端" :
                "已连接 " + peers.Length + " 台　·　" + String.Join("　/　", peers);
            if (text == connections.Text) return;
            connections.Text = text;
            details.SetToolTip(connections, String.Join("\r\n", peers));
        }

        private void RefreshState()
        {
            var server = sharing.Server;
            if (Projects.Items.Count != sharing.Projects.Count) ShowGrants(sharing.Projects.Count - 1);
            keep.Visible = sharing.WithDesktop;
            keep.Checked = sharing.KeepAfterDesktop;
            ((TableLayoutPanel)share.Parent).SetColumnSpan(share, sharing.WithDesktop ? 1 : 2);
            RefreshTimer.Enabled = server != null;
            code.Text = server == null ? "" : server.Code;
            UpdateButtons();
            RefreshPeers();
            if (server == null)
            {
                if (sharing.WithDesktop)
                {
                    Brand.State("已暂停", Thixis.Muted);
                    connections.Text = "旧连接和项目码已失效，正在等待共享网络恢复。";
                    details.SetToolTip(connections, "");
                    Report("恢复后会生成新项目码，项目目录和读写权限保持不变。");
                    return;
                }
                Brand.State("未共享", Thixis.Muted);
                connections.Text = "持码者可从列表中选择项目。读写权限允许直接保存文件和交接记录。";
                details.SetToolTip(connections, "");
                Report("可单独开启项目共享，也可从主窗口同时开启桌面和 Agent。");
                return;
            }
            Brand.State("共享中", Thixis.Ready);
            Report(sharing.WithDesktop ? "桌面和 Agent 正在共享。关闭此窗口不会中断连接。" :
                "仅共享项目。将地址和项目码交给协作者，关闭此窗口会停止项目共享。");
        }
    }
}
