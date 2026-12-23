using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;
using System.Web.Script.Serialization;
using LanDesktop.Direct;

namespace LanDesktop.Controller
{
    internal sealed class ProjectOption
    {
        public readonly string Id, Name, AgentId;
        public readonly bool ReadOnly;

        public ProjectOption(Dictionary<string, object> values, string agentId = null)
        {
            object id, name, readOnly;
            Guid parsed;
            if (values == null || !values.TryGetValue("project_id", out id) || !(id is string) ||
                !Guid.TryParseExact((string)id, "N", out parsed) ||
                !values.TryGetValue("name", out name) || !(name is string) ||
                !values.TryGetValue("read_only", out readOnly) || !(readOnly is bool))
                throw new InvalidDataException("被控端的项目说明无效。");
            FileTransfer.ValidateName((string)name);
            Id = (string)id;
            Name = (string)name;
            ReadOnly = (bool)readOnly;
            // Only the short project-scoped label belongs in the tab title.
            if (agentId != null && System.Text.RegularExpressions.Regex.IsMatch(agentId, @"\AA[1-9][0-9]{0,9}\z"))
                AgentId = agentId;
        }

    }

    internal sealed class ProjectClient : IDisposable
    {
        private readonly string address;
        private readonly TcpClient tcp = new TcpClient();
        private readonly object io = new object(), lifecycle = new object();
        private SslStream stream;
        private Timer heartbeat;
        private DesktopPipeServer pipe;
        private volatile bool closed;
        private volatile ProjectOption selected;
        private volatile string tagentState;
        private SessionInfo info;
        public string Summary { get { lock (lifecycle) return info == null ? address : info.Summary; } }
        public bool Closed { get { return closed; } }
        public ProjectOption Selected { get { return selected; } }
        public string TagentState { get { return tagentState; } }

        public ProjectClient(string address) { this.address = address; }

        public ProjectOption[] Connect(string code)
        {
            string key = ProjectProtocol.Key(code);
            uint target;
            if (!Ipv4.TryParse(address, out target) || !NetworkSnapshot.Read().CanConnect(target))
                throw new ArgumentException("请填写同一直连私有网段内的被控端 IPv4 地址。");
            tcp.NoDelay = true;
            tcp.ReceiveTimeout = tcp.SendTimeout = 7000;
            IAsyncResult connecting = tcp.BeginConnect(new IPAddress(Ipv4.Bytes(target)), ProjectProtocol.Port, null, null);
            using (WaitHandle ready = connecting.AsyncWaitHandle)
                if (!ready.WaitOne(7000)) throw new IOException("连接超时，请检查被控端是否已开启项目共享。");
            tcp.EndConnect(connecting);
            var tls = ControlCode.OpenViewer(tcp.GetStream(), key);
            lock (lifecycle)
            {
                if (closed) { tls.Dispose(); throw new IOException("项目连接已关闭。"); }
                stream = tls;
            }
            var reply = Exchange("project_list", new Dictionary<string, object>());
            object values;
            if (!reply.TryGetValue("projects", out values) || !(values is IList) || ((IList)values).Count > 32)
                throw new InvalidDataException("未收到有效的共享项目列表。");
            var projects = new List<ProjectOption>();
            foreach (object item in (IList)values) projects.Add(new ProjectOption(item as Dictionary<string, object>));
            lock (lifecycle)
            {
                if (closed) throw new IOException("项目连接已关闭。");
                info = new SessionInfo(address, DesktopProtocol.SessionHost(tls.RemoteCertificate), "project");
                info.UpdateProject(null, false, tagentState);
                heartbeat = new Timer(KeepAlive, null, 5000, 5000);
            }
            return projects.ToArray();
        }

        private void KeepAlive(object state)
        {
            if (closed || !Monitor.TryEnter(io)) return;
            try { Exchange("ping", new Dictionary<string, object>()); }
            catch (Exception) { Dispose(); }
            finally { Monitor.Exit(io); }
        }

        private Dictionary<string, object> Exchange(string name, Dictionary<string, object> args)
        {
            if (!Monitor.TryEnter(io, 500)) throw new InvalidOperationException("项目连接忙，请稍后重试。");
            try
            {
                if (closed || stream == null) throw new IOException("项目连接已关闭。");
                if (tagentState == null)
                {
                    if (name == "project_purpose") throw new InvalidOperationException("此项目连接未启用 Tagent，未发送目的。");
                    if (name == "project_tagent")
                    {
                        if (args.Count != 0) throw new ArgumentException("不支持该参数。");
                        return new Dictionary<string, object> { { "tagent", new { state = "off", message = "此项目连接未启用 Tagent。" } } };
                    }
                }
                Dictionary<string, object> result;
                try { result = ProjectProtocol.Call(stream, name, args); }
                catch { Dispose(); throw; } // Never reuse a stream after a partial response.
                object value;
                if (result.TryGetValue("error", out value)) throw new InvalidOperationException(value as string ?? "操作失败。");
                // Remember only the state observed by the Agent. A background status
                // poll could consume a new plan before the Agent has seen it.
                string previous = tagentState, agentId = null;
                if (result.TryGetValue("tagent", out value))
                {
                    var data = value as Dictionary<string, object>;
                    string state = data != null && data.TryGetValue("state", out value) ? value as string : null;
                    if (state == "purpose_required" || state == "waiting" || state == "ready" || state == "failed")
                    {
                        tagentState = state;
                        if (data.TryGetValue("agent_id", out value)) agentId = value as string;
                    }
                }
                if (name == "project_select")
                {
                    if (!result.TryGetValue("project", out value)) throw new InvalidDataException("选择项目失败。");
                    selected = new ProjectOption(value as Dictionary<string, object>, agentId);
                }
                if (name == "project_select" || previous != tagentState)
                    lock (lifecycle) if (info != null) info.UpdateProject(selected, pipe != null, tagentState);
                return result;
            }
            finally { Monitor.Exit(io); }
        }

        public void Select(string id)
        {
            Exchange("project_select", new Dictionary<string, object> { { "project_id", id } });
            if (selected.Id != id) { Dispose(); throw new InvalidDataException("被控端返回了不同的项目。"); }
        }

        // Only publish after the controller user chooses a project or explicitly
        // delegates selection. The pipe ID dies with this single authenticated link.
        public void Publish()
        {
            lock (lifecycle)
            {
                if (closed || stream == null) throw new IOException("项目连接已关闭。");
                if (pipe != null) return;
                pipe = new DesktopPipeServer(Tool);
                pipe.Start();
                info.UpdateProject(selected, true, tagentState);
            }
        }

        private object Tool(string name, Dictionary<string, object> args)
        {
            if (closed) throw new IOException("项目连接已关闭。");
            if (name == "desktop_info") return info.Describe();
            if (!name.StartsWith("project_", StringComparison.Ordinal))
                throw new InvalidOperationException("项目连接不允许桌面、键鼠、终端或普通文件传输操作。");
            var result = Exchange(name, args);
            return new { structuredContent = result, content = new[] {
                new { type = "text", text = new JavaScriptSerializer().Serialize(result) } } };
        }

        public void Dispose()
        {
            lock (lifecycle)
            {
                if (closed) return;
                closed = true;
                if (info != null) info.Dispose();
                if (heartbeat != null) heartbeat.Dispose();
                if (pipe != null) pipe.Dispose();
                tcp.Close();
                if (stream != null) stream.Dispose();
            }
        }
    }
}
