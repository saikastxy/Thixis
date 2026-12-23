using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using LanDesktop.Controller;

namespace LanDesktop.Direct
{
    // One TLS connection can select at most one project. The host is authoritative
    // even for requests that bypass the controller UI and the MCP schema.
    internal sealed class ProjectSession : IDisposable
    {
        private readonly ProjectFiles[] grants;
        private readonly TagentHarness harness;
        private TagentHarness.Peer agent;
        public ProjectFiles Selected { get; private set; }

        public ProjectSession(ProjectFiles[] grants, TagentHarness harness = null)
        {
            this.grants = grants;
            this.harness = harness;
        }

        public void Dispose()
        {
            if (agent != null) agent.Dispose();
        }

        private static void Fields(Dictionary<string, object> args, params string[] allowed)
        {
            foreach (string field in args.Keys)
                if (Array.IndexOf(allowed, field) < 0) throw new ArgumentException("不支持该参数。");
        }

        private static string Text(Dictionary<string, object> args, string key, string fallback = null)
        {
            object value;
            if (args.TryGetValue(key, out value))
            {
                if (value is string) return (string)value;
            }
            else if (fallback != null) return fallback;
            throw new ArgumentException(key + " 必须为字符串。");
        }

        private static string Expected(Dictionary<string, object> args)
        {
            object expected;
            if (!args.TryGetValue("expected_version", out expected) || (expected != null &&
                (!(expected is string) || !Regex.IsMatch((string)expected, @"\A[0-9a-f]{64}\z"))))
                throw new ArgumentException("需要提供上次读取的 expected_version，新建时显式传 null。");
            return (string)expected;
        }

        private object Run(string name, Dictionary<string, object> args, out Action afterReply)
        {
            afterReply = null;
            if (name == "ping") { Fields(args); return new { ok = true }; }
            if (name == "project_list")
            {
                Fields(args);
                var available = Selected == null ? grants : new[] { Selected };
                var projects = Array.ConvertAll(available, p => p.Description);
                string selected = Selected == null ? null : Selected.Id;
                if (harness == null) return new { projects, selected };
                return new { projects, selected, tagent = agent == null ? TagentHarness.BeforeSelection() : agent.Status(false) };
            }
            if (name == "project_select")
            {
                Fields(args, "project_id");
                string id = Text(args, "project_id");
                if (Selected != null && Selected.Id != id)
                    throw new ArgumentException("此连接已锁定项目。如需切换，请在控制端断开后重新连接。");
                var project = Array.Find(grants, p => p.Id == id);
                if (project == null) throw new ArgumentException("未找到已授权的项目。");
                if (Selected == null && harness != null) agent = harness.Join(project);
                Selected = project;
                if (agent != null) return new { project = project.Description, tagent = agent.Status(false) };
                return new { project = project.Description };
            }
            if (Selected == null) throw new ArgumentException("请先用 project_list 和 project_select 选择项目。");
            if (name == "project_tagent")
            {
                Fields(args);
                if (agent == null) return new { tagent = new { state = "off", message = "未启用 Tagent。" } };
                return new { tagent = agent.Status(true) };
            }
            if (name == "project_purpose")
            {
                Fields(args, "purpose");
                if (agent == null) throw new ArgumentException("此连接未启用 Tagent，无需提交目的。");
                return new { tagent = agent.Submit(Text(args, "purpose"), out afterReply) };
            }
            if (agent != null)
            {
                object notice = agent.Status(true, true);
                if (notice != null) return new { tagent = notice };
            }
            switch (name)
            {
                case "project_context":
                    Fields(args);
                    return Selected.Context();
                case "project_list_files":
                    Fields(args, "path", "after");
                    return Selected.List(Text(args, "path", ""), Text(args, "after", ""));
                case "project_read_text":
                    Fields(args, "path");
                    return Selected.ReadText(Text(args, "path"), false);
                case "project_write_text":
                    Fields(args, "path", "text", "expected_version");
                    return Selected.WriteText(Text(args, "path"), Text(args, "text"), Expected(args), false);
                case "project_load_checkpoint":
                    Fields(args);
                    return Selected.ReadText(null, true);
                case "project_save_checkpoint":
                    Fields(args, "text", "expected_version");
                    return Selected.WriteText(null, Text(args, "text"), Expected(args), true);
                default: throw new ArgumentException("项目连接仅支持项目工具。");
            }
        }

        internal object Execute(string name, Dictionary<string, object> args)
        {
            Action afterReply;
            object result = Execute(name, args, out afterReply);
            if (afterReply != null) afterReply();
            return result;
        }

        private object Execute(string name, Dictionary<string, object> args, out Action afterReply)
        {
            try { return Run(name, args, out afterReply); }
            catch (Exception ex)
            {
                afterReply = null;
                // Never include OS errors, absolute paths or raw filenames in remote errors.
                if (!ProjectFiles.EntryError(ex)) throw;
                if (ex.GetType() == typeof(ArgumentException)) return new { error = ex.Message };
                if (ex is FileNotFoundException) return new { error = "项目中的文件或目录不存在。" };
                return new { error = "请检查相对路径、UTF-8 编码和权限。隐藏项、链接、别名及被占用的文件不可用。" };
            }
        }

        public void Serve(Stream stream, Func<bool> authorized, Action<ProjectFiles> selected)
        {
            while (true)
            {
                var packet = JsonPacket.Read(stream, JsonPacket.RequestLimit);
                if (!authorized()) return;
                object name, args;
                if (packet.Count != 2 || !packet.TryGetValue("name", out name) || !(name is string) ||
                    !packet.TryGetValue("arguments", out args) || !(args is Dictionary<string, object>))
                    throw new InvalidDataException();
                ProjectFiles before = Selected;
                Action afterReply;
                object result = Execute((string)name, (Dictionary<string, object>)args, out afterReply);
                if (before != Selected) selected(Selected);
                JsonPacket.Write(stream, result, JsonPacket.RequestLimit);
                if (afterReply != null && authorized()) afterReply();
            }
        }
    }
}
