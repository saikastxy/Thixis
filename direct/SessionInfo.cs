using System;
using System.Collections.Generic;

namespace LanDesktop.Controller
{
    // Immutable snapshot shared by the TLS reader, toolbar and local Agent.
    // Priority still controls files and clipboard. Terminals can be per-desktop.
    internal sealed class DesktopAccess
    {
        public static readonly DesktopAccess Single = new DesktopAccess(true, 0, false);
        public readonly bool CanManage, CanUseTerminal, ViewOnly;
        public readonly string Label, Hint;

        public DesktopAccess(bool primary, int count, bool sharedInput, bool sharedTerminal = false)
        {
            CanManage = primary;
            ViewOnly = !primary && (!sharedInput || count == 0);
            CanUseTerminal = primary || (sharedTerminal && !ViewOnly);
            if (count == 0) return;
            string role = ViewOnly ? "仅观看" : "控制中";
            if (sharedInput && count > 1)
            {
                role = primary ? "最高优先" : "共享操作";
                Hint = "所有人都能操作键鼠，同时操作时后加入者优先。" + (sharedTerminal
                    ? "每人可使用自己的终端。仅最后加入者可传文件、开启剪贴板。"
                    : "仅最后加入者可传文件、开启关联终端和剪贴板。");
            }
            else if (ViewOnly) Hint = "后加入的用户全部退出后，你将自动获得控制权。";
            Label = role + " " + count + "/" + LanDesktop.Direct.DesktopProtocol.MaxViewers;
        }
    }

    // Group labels for the same authenticated host in this Controller. This is
    // display data only. Projects and terminals always keep their own pipe IDs.
    internal sealed class SessionInfo : IDisposable
    {
        private static readonly List<SessionInfo> Active = new List<SessionInfo>();
        private readonly string address, hostname, mode, account;
        private readonly bool files, trusted, builtin;
        private ProjectOption selected;
        private bool published;
        private string tagentState;

        public SessionInfo(string address, string hostname, string mode, bool files = false,
            bool trusted = false, string account = null, bool builtin = false)
        {
            this.address = address;
            this.hostname = hostname;
            this.mode = mode;
            this.files = files;
            this.trusted = trusted;
            this.account = account;
            this.builtin = builtin;
            lock (Active) Active.Add(this);
        }

        public void UpdateProject(ProjectOption project, bool publish, string tagent = null)
        {
            lock (Active) { selected = project; published = publish; tagentState = tagent; }
        }

        internal static string TagentLabel(string state)
        {
            switch (state)
            {
                case "purpose_required": return "Tagent 待说明目的";
                case "waiting": return "Tagent 等待答复";
                case "ready": return "Tagent 已答复";
                case "failed": return "Tagent 答复失败";
                default: return "Tagent";
            }
        }

        public string Summary { get { return (string)Describe()["summary"]; } }

        public Dictionary<string, object> Describe(DesktopAccess access = null)
        {
            if (access == null) access = DesktopAccess.Single;
            lock (Active)
            {
                var projects = new List<SessionInfo>();
                bool terminal = mode == "terminal";
                if (mode == "project") projects.Add(this);
                if (mode == "desktop" && hostname != null)
                    foreach (var other in Active)
                    {
                        if (other.address != address || !String.Equals(hostname, other.hostname, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (other.mode == "terminal") terminal = true;
                        if (other.mode == "project") projects.Add(other);
                    }

                var parts = new List<string>();
                if (mode == "desktop" && access.Label != null)
                {
                    parts.Add(access.Label);
                    if (access.ViewOnly) parts.Add("后加入者全部退出后自动接管");
                    else if (access.Hint != null) parts.Add("同时操作时后加入者优先");
                }
                parts.Add(hostname ?? address);
                if (mode == "desktop")
                {
                    parts.Add(trusted ? "桌面已连接（控制码）" : "桌面已连接（临时邀请）");
                    if (access.CanManage) parts.Add(files ? "文件可传输" : "Agent 文件不可用");
                }
                string next = null;
                string state = projects.Count == 0 ? "unavailable" : projects.Count > 1 ? "multiple" : "pending";
                ProjectOption choice = null;
                if (mode == "desktop" && projects.Count == 0)
                {
                    parts.Add("项目未开放");
                    next = trusted ? "在远程画面打开 Host 的「Agent 项目」，添加目录或调整读写，再在控制端用最新项目码获取清单。" :
                        "请在控制端用项目码获取清单，选定项目或交给 Agent 选择。";
                }
                foreach (var project in projects)
                {
                    if (project.tagentState != null)
                        parts.Add(project.selected == null ? "Tagent 已启用" : TagentLabel(project.tagentState));
                    if (!project.published || project.selected == null)
                    {
                        parts.Add(project.published ? "项目待选择" : "项目待选择（未向 Agent 开放）");
                        next = project.published ? "在项目会话中用 project_list 和 project_select 选择项目。" :
                            "在控制端「Agent 项目」点击「使用所选项目」或「由 Agent 选择」。";
                        continue;
                    }
                    var item = project.selected;
                    parts.Add(item.Name + (item.AgentId == null ? "" : " · " + item.AgentId) + (item.ReadOnly ? " 只读" : " 读写"));
                    if (projects.Count == 1)
                    {
                        choice = item;
                        state = "selected";
                        if (item.ReadOnly) next = "如需写入，请在控制码桌面中打开 Host → Agent 项目，选中目录并点击「允许读写」，再用新项目码重连。";
                        if (project.tagentState == "purpose_required") next = "请用 project_purpose 说明本项目的访问目的，等待 Tagent 答复。";
                        if (project.tagentState == "waiting") next = "请按 retry_after_ms 指定的间隔调用 project_tagent 等待答复。";
                        if (project.tagentState == "failed") next = "请用 project_tagent 核对失败原因，重试时用 project_purpose 提交相同目的。";
                    }
                }
                parts.Add(terminal ? "终端已授权" + (account == null ? "" : "（" + account + "）") : "终端未授权");
                if (!access.CanManage) next = access.Hint ?? "正在等待桌面权限。";
                return new Dictionary<string, object> {
                    { "content", new[] { new { type = "text", text = address } } },
                    { "hostname", hostname }, { "mode", mode }, { "trusted_controller", trusted },
                    { "agent_files", files && access.CanManage }, { "sha256_supported", files && access.CanManage && hostname != null },
                    { "project_session", mode == "project" }, { "project_status", state },
                    { "tagent_enabled", tagentState != null }, { "tagent_state", tagentState },
                    { "agent_id", selected == null ? null : selected.AgentId },
                    { "project", choice == null ? null : choice.Name },
                    { "read_only", choice == null ? (bool?)null : choice.ReadOnly },
                    { "terminal_authorized", terminal }, { "account", account },
                    { "terminal_type", mode == "terminal" ? (builtin ? "thixis" : "ssh") : null },
                    { "summary", String.Join(" · ", parts) }, { "next_step", next }
                };
            }
        }

        public void Dispose() { lock (Active) Active.Remove(this); }
    }
}
