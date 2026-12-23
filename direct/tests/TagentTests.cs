using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using LanDesktop.Direct;
using LanDesktop.Controller;
using Data = System.Collections.Generic.Dictionary<string, object>;

internal static class TagentTests
{
    private const string Single = "{\"summary\":\"工程概况\",\"plan\":\"核对测试\"}";
    private const string Multiple = "{\"summary\":\"工程概况\",\"plan\":\"串行合并\",\"assignments\":{\"A1\":\"接口\",\"A2\":\"测试\"}}";
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception("Tagent: " + message);
    }

    private sealed class Request
    {
        public string Input;
        public bool High;
        public CancellationToken Token;
        public readonly TaskCompletionSource<string> Answer = new TaskCompletionSource<string>();
    }

    private sealed class Model : ITagentModel
    {
        public readonly BlockingCollection<Request> Calls = new BlockingCollection<Request>();
        public string Complete(string system, string input, bool highReasoning, CancellationToken cancellation)
        {
            var request = new Request { Input = input, High = highReasoning, Token = cancellation };
            Calls.Add(request);
            if (!request.Answer.Task.Wait(6000, cancellation)) throw new TimeoutException();
            return request.Answer.Task.Result;
        }

        public Request Next()
        {
            Request request;
            Check(Calls.TryTake(out request, 5000), "missing model request");
            return request;
        }
        public void Dispose() { }
    }

    private static Data Run(ProjectSession session, string tool, object args = null)
    {
        var values = args == null ? new Data() : Json.Deserialize<Data>(Json.Serialize(args));
        return Json.Deserialize<Data>(Json.Serialize(session.Execute(tool, values)));
    }

    private static Data Notice(Data result, string expected)
    {
        Check(result.ContainsKey("tagent"), "missing notice " + Json.Serialize(result));
        var tagent = (Data)result["tagent"];
        Check((string)tagent["state"] == expected, expected + " expected, got " + Json.Serialize(tagent));
        return tagent;
    }

    private static void Collaboration(ProjectFiles first, ProjectFiles other)
    {
        var model = new Model();
        var grants = new[] { first, other };
        using (var host = new TagentHarness(model, true))
        using (var a = new ProjectSession(grants, host))
        using (var b = new ProjectSession(grants, host))
        using (var c = new ProjectSession(grants, host))
        {
            Notice(Run(a, "project_list"), "purpose_required");
            Check(Run(a, "project_purpose", new { purpose = "bad" }).ContainsKey("error"), "selection required");
            var selected = new { project_id = first.Id };
            Notice(Run(a, "project_select", selected), "purpose_required");
            Notice(Run(b, "project_select", selected), "purpose_required");
            Notice(Run(c, "project_select", new { project_id = other.Id }), "purpose_required");
            Check(Run(a, "project_select", new { project_id = other.Id }).ContainsKey("error"), "cross-project switch");
            foreach (string purpose in new[] { "", "  ", "a\0b", new string('x', 801) })
                Check(Run(a, "project_purpose", new { purpose }).ContainsKey("error"), "purpose validation");
            Check(Run(a, "project_purpose", new { purpose = "valid", agent_id = "A2" }).ContainsKey("error"), "identity spoof");
            foreach (string tool in new[] { "project_context", "project_list_files", "project_read_text",
                "project_write_text", "project_load_checkpoint", "project_save_checkpoint" })
                Notice(Run(a, tool), "purpose_required");
            Check(host.Status.Contains("等待目的 3") && model.Calls.Count == 0, "automatic notice before inference");

            var goal = new { purpose = "修改接口" };
            Notice(Run(a, "project_purpose", goal), "waiting");
            var solo = model.Next();
            Check(!solo.High && solo.Input.Contains("修改接口") && solo.Input.Contains("模块说明") &&
                !solo.Input.Contains("不应发送") && !solo.Input.Contains("隐藏材料") && !solo.Input.Contains("另一个项目") &&
                !solo.Input.Contains("checkpoint") && !solo.Input.Contains(first.Id) && !solo.Input.Contains(".env") &&
                !solo.Input.Contains("version") && !solo.Input.Contains("Thixis-projects-"), "minimal project context");
            var write = new { path = "new.txt", text = "safe", expected_version = (string)null };
            Notice(Run(a, "project_write_text", write), "waiting");
            Notice(Run(a, "project_purpose", goal), "waiting");
            Check(Run(a, "project_purpose", new { purpose = "switch" }).ContainsKey("error"), "immutable purpose");
            Notice(Run(a, "project_select", selected), "waiting");

            // A slow model request for one project must not block a second project.
            Notice(Run(c, "project_purpose", new { purpose = "另一个目的" }), "waiting");
            var independent = model.Next();
            Check(!independent.High && independent.Input.Contains("另一个项目") &&
                independent.Input.Contains("另一个目的") && !independent.Input.Contains("修改接口") &&
                !independent.Input.Contains("模块说明"), "isolate concurrent projects");
            independent.Answer.SetResult(Single);
            Check(SpinWait.SpinUntil(() => host.Status.Contains("已答复 1"), 3000), "other project completed");
            Notice(Run(c, "project_tagent"), "ready");
            Check(Run(c, "project_write_text", write).ContainsKey("error"), "read-only grant remains enforced");
            Check(!solo.Token.IsCancellationRequested, "unrelated project disrupted planning");
            solo.Answer.SetResult(Single);
            Check(SpinWait.SpinUntil(() => host.Status.Contains("已答复 2"), 3000), "solo reply");
            Notice(Run(a, "project_list"), "ready");
            var reply = Notice(Run(a, "project_write_text", write), "ready");
            Check((string)reply["summary"] == "工程概况" && !File.Exists(Path.Combine(first.Root, "new.txt")),
                "first gated write delivered plan only");
            Check(Run(a, "project_write_text", write).ContainsKey("version"), "write after delivery");

            var purposeB = new { purpose = "补接口测试" };
            Notice(Run(b, "project_purpose", purposeB), "waiting");
            Notice(Run(a, "project_context"), "waiting");
            var joint = model.Next();
            Check(joint.High && joint.Input.Contains("修改接口") && joint.Input.Contains("补接口测试") &&
                !joint.Input.Contains("另一个目的"), "high reasoning only for project peers");
            joint.Answer.SetResult(Multiple);
            Check(SpinWait.SpinUntil(() => host.Status.Contains("已答复 3"), 3000), "joint plan");
            var update = Notice(Run(a, "project_context"), "ready");
            var updateB = Notice(Run(b, "project_tagent"), "ready");
            Check((int)update["revision"] > (int)reply["revision"] && update["plan"].Equals(updateB["plan"]) &&
                !update["agent_id"].Equals(updateB["agent_id"]) && ((string)update["plan"]).Contains("A2 · 测试"),
                "each peer sees the new plan and its own ID");
            Check(Run(a, "project_context").ContainsKey("documents"), "resume after revised plan");
            b.Dispose();
            var remaining = model.Next();
            Check(!remaining.High && !remaining.Input.Contains("补接口测试"), "drop disconnected agent");
            Notice(Run(a, "project_tagent"), "waiting");
            a.Dispose();
            Check(remaining.Token.IsCancellationRequested, "cancel on last disconnect");
            Check(Run(c, "project_context").ContainsKey("documents"), "unrelated project retained");
        }
    }

    private static void Failures(ProjectFiles project)
    {
        var model = new Model();
        var grants = new[] { project };
        using (var host = new TagentHarness(model, false))
        using (var a = new ProjectSession(grants, host))
        using (var b = new ProjectSession(grants, host))
        {
            var selection = new { project_id = project.Id };
            Run(a, "project_select", selection);
            Run(b, "project_select", selection);
            var purpose = new { purpose = "inspect" };
            Run(a, "project_purpose", purpose);
            var stale = model.Next();
            Run(b, "project_purpose", new { purpose = "test" });
            Check(stale.Token.IsCancellationRequested, "superseded generation");
            var invalid = model.Next();
            Check(!invalid.High, "high effort disabled");
            invalid.Answer.SetResult(Single);
            Check(SpinWait.SpinUntil(() => host.Status.Contains("失败 2"), 3000) && host.Failure.Contains("格式"),
                "reject missing assignments");
            Notice(Run(a, "project_context"), "failed");
            Notice(Run(a, "project_purpose", purpose), "waiting");
            model.Next().Answer.SetException(new IOException("example-secret"));
            Check(SpinWait.SpinUntil(() => host.Status.Contains("失败 2"), 3000), "provider errors handled");
            Check(!Json.Serialize(Notice(Run(a, "project_tagent"), "failed")).Contains("example-secret") &&
                !host.Failure.Contains("example-secret"), "no raw provider errors");
            Notice(Run(a, "project_purpose", purpose), "waiting");
            model.Next().Answer.SetResult(Multiple);
            Check(SpinWait.SpinUntil(() => host.Status.Contains("已答复 2"), 3000), "successful retry");
            Notice(Run(a, "project_tagent"), "ready");
            b.Dispose();
            var pending = model.Next();
            host.Dispose();
            Check(pending.Token.IsCancellationRequested, "cancel on revoke");
        }
    }

    private static Data Value(Data result)
    {
        Check(!result.ContainsKey("isError") && result.ContainsKey("structuredContent"), Json.Serialize(result));
        return (Data)result["structuredContent"];
    }

    // Round trip through the stdio MCP child, named pipe, Controller TLS client,
    // Host, and a real HTTP client talking only to our test loopback listener.
    private static void Network(string exe, ProjectFiles project)
    {
        const string key = "THIXIS_TAGENT_NETWORK_TEST_KEY";
        string previous = Environment.GetEnvironmentVariable(key);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            Environment.SetEnvironmentVariable(key, "dummy-test-bearer");
            var settings = new TagentSettings { Mode = TagentMode.Local, Model = "local-model", KeyVariable = key,
                Endpoint = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/v1" };
            using (var sharing = new ProjectSharing())
            using (var client = new ProjectClient("127.0.0.1"))
            using (var mcp = new McpTestClient(exe, "--projects"))
            {
                sharing.SetProjects(new List<ProjectFiles> { project });
                sharing.Start(new LanSubnet(), false);
                string old = sharing.Server.Code;
                sharing.ConfigureTagent(settings);
                settings.Mode = TagentMode.Off;
                Check(sharing.Tagent.Mode == TagentMode.Local && old != sharing.Server.Code, "configuration rotation");
                client.Connect(sharing.Server.Code);
                client.Select(project.Id);
                client.Publish();
                var row = mcp.Sessions("project_sessions").Single(item => item["target"] == "127.0.0.1");
                Check(row["agent_id"] == "A1" && row["tagent_state"] == "purpose_required", "published Agent ID");
                var session = row["session"];
                Notice(Value(mcp.Call("project_context", new { session })), "purpose_required");
                Check(!listener.Pending(), "no early inference");
                Notice(Value(mcp.Call("project_purpose", new { session, purpose = "review-docs" })), "waiting");
                Check(SpinWait.SpinUntil(listener.Pending, 5000), "no HTTP request");
                using (var provider = listener.AcceptTcpClient())
                using (var stream = provider.GetStream())
                {
                    provider.ReceiveTimeout = 5000;
                    string payload = TagentModelTests.Request(stream, "POST /v1/chat/completions", "dummy-test-bearer");
                    Check(payload.Contains("review-docs") && payload.Contains("模块说明"), "purpose to provider");
                    Notice(Value(mcp.Call("project_tagent", new { session })), "waiting");
                    TagentModelTests.Reply(stream, "200 OK", Json.Serialize(new {
                        choices = new[] { new { message = new { content = Single } } } }));
                }
                Check(SpinWait.SpinUntil(() => sharing.Server.TagentStatus.Contains("已答复"), 5000), "reply to Host");
                Notice(Value(mcp.Call("project_tagent", new { session })), "ready");
                Check(Value(mcp.Call("project_context", new { session })).ContainsKey("documents"), "resume over MCP");
                old = sharing.Server.Code;
                Environment.SetEnvironmentVariable(key, null);
                sharing.ResetCode();
                Check(old != sharing.Server.Code && sharing.Server.TagentStatus == "待命", "revocation with missing key");
                Check(mcp.Call("project_context", new { session }).ContainsKey("isError"), "stale connection rejected");
                sharing.ConfigureTagent(new TagentSettings());
                Check(sharing.Server.TagentStatus == "已关闭", "disable while sharing");
                sharing.Start(new LanSubnet(), true);
                bool rejected = false;
                try { sharing.ConfigureTagent(settings); } catch (InvalidOperationException) { rejected = true; }
                Check(rejected, "configuration blocked during desktop sharing");
            }
        }
        finally { listener.Stop(); Environment.SetEnvironmentVariable(key, previous); }
    }

    public static void Run(string root, string exe)
    {
        var first = new ProjectFiles(Directory.CreateDirectory(Path.Combine(root, "Tagent-one")).FullName, false);
        var other = new ProjectFiles(Directory.CreateDirectory(Path.Combine(root, "Tagent-two")).FullName, true);
        File.WriteAllText(Path.Combine(first.Root, "README.md"), "模块说明" + new string('a', 1600) + "不应发送");
        File.WriteAllText(Path.Combine(first.Root, ".env"), "隐藏材料");
        File.WriteAllText(Path.Combine(first.Root, "source.cs"), "不应发送");
        first.WriteText(null, "不应发送", null, true);
        File.WriteAllText(Path.Combine(other.Root, "README.md"), "另一个项目");
        Collaboration(first, other);
        Failures(first);
        if (exe != null) Network(exe, first);
        Console.WriteLine("Passed Tagent handshake, isolation, planning, revocation and retry checks.");
    }
}
