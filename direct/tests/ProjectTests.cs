using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using LanDesktop.Controller;
using LanDesktop.Direct;

internal static class ProjectTests
{
    private const string Target = "127.0.0.1";
    private static int count;
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr security);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        count++;
    }

    private static Dictionary<string, object> Run(ProjectSession session, string tool, object args, bool error = false)
    {
        var values = Json.Deserialize<Dictionary<string, object>>(Json.Serialize(args));
        string raw = Json.Serialize(session.Execute(tool, values));
        var result = Json.Deserialize<Dictionary<string, object>>(raw);
        Check(result.ContainsKey("error") == error, tool + " unexpected: " + raw);
        return result;
    }

    private static void Local(string root, ProjectFiles edit, ProjectFiles view)
    {
        var grants = new[] { edit, view };
        var session = new ProjectSession(grants);
        var list = Run(session, "project_list", new { });
        Check(!Json.Serialize(list).Contains(root.Replace("\\", "\\\\")), "Host paths leaked");
        Run(session, "project_context", new { }, true);
        Run(session, "project_select", new { project_id = root }, true);
        Run(session, "project_select", new { project_id = edit.Id });
        Run(session, "project_select", new { project_id = view.Id }, true);
        Run(session, "desktop_key", new { }, true);
        Run(session, "project_write_text", new { text = "x", path = "new.txt" }, true);
        Run(session, "project_write_text", new { text = "x", path = "new.txt", expected_version = false }, true);
        Run(session, "project_read_text", new { path = "README.md", root }, true);
        foreach (string path in new[] { "", ".", "..", "/absolute", "a//b", "sub/../../other", "../private",
            @"C:\path", @"..\escape", @"\\server\share", "aux.txt", "x:ads", "dir/NUL", ".git/config",
            ".lan-desktop-agent/checkpoint.txt", "tail.", "tail ", ".env", "a\u202eb", "a\0b" })
        {
            Run(session, "project_write_text", new { text = "x", path, expected_version = (string)null }, true);
            Run(session, "project_read_text", new { path }, true);
        }
        Check(!File.Exists(Path.Combine(root, "private")), "Wrote outside project");
        var readOnly = new ProjectSession(grants);
        Run(readOnly, "project_select", new { project_id = view.Id });
        Run(readOnly, "project_write_text", new { path = "x", text = "new", expected_version = (string)null }, true);
        Run(readOnly, "project_save_checkpoint", new { text = "new", expected_version = (string)null }, true);
        Check(!Directory.EnumerateFileSystemEntries(view.Root).Any(), "Read-only side effects");
        Directory.CreateDirectory(Path.Combine(edit.Root, "sub"));
        File.WriteAllText(Path.Combine(edit.Root, ".env"), "secret");
        string hidden = Path.Combine(edit.Root, "hidden.txt");
        File.WriteAllText(hidden, "secret");
        File.SetAttributes(hidden, FileAttributes.Hidden);
        Run(session, "project_read_text", new { path = "hidden.txt" }, true);
        string outside = Path.Combine(root, "private");
        File.WriteAllText(outside, "private");
        if (CreateHardLink(Path.Combine(edit.Root, "alias"), outside, IntPtr.Zero))
            Run(session, "project_read_text", new { path = "alias" }, true);
        else Console.WriteLine("Hard link fixture unavailable.");
        File.WriteAllBytes(Path.Combine(edit.Root, "binary"), new byte[] { 0xff, 0x00 });
        Run(session, "project_read_text", new { path = "binary" }, true);
        Run(session, "project_write_text", new { path = "x", text = new string('中', 90000), expected_version = (string)null }, true);
        Run(session, "project_save_checkpoint", new { text = new string('a', 16385), expected_version = (string)null }, true);
        var context = Run(session, "project_context", new { });
        string raw = Json.Serialize(context);
        Check(raw.Contains("协作规则") && raw.Contains("项目说明") && !raw.Contains("hidden.txt") &&
            !raw.Contains("secret") && !raw.Contains(".env") && !raw.Contains("alias"), "Context scope: " + raw);
        for (int i = 0; i < 102; i++) File.WriteAllText(Path.Combine(edit.Root, "sub", "entry" + i), "");
        var page = Run(session, "project_list_files", new { path = "sub" });
        var tail = Run(session, "project_list_files", new { path = "sub", after = page["next_after"] });
        Check(((IList)page["entries"]).Count == 100 && ((IList)tail["entries"]).Count == 2 &&
            tail["next_after"] == null, "pagination");
        var created = Run(session, "project_write_text", new { path = "sub/修改.md", text = "初始", expected_version = (string)null });
        var previous = (string)created["version"];
        var sync = new ManualResetEventSlim();
        Func<string, Task<bool>> writer = text => Task.Run(delegate
        {
            var other = new ProjectSession(grants);
            other.Execute("project_select", new Dictionary<string, object> { { "project_id", edit.Id } });
            sync.Wait();
            object result = other.Execute("project_write_text", new Dictionary<string, object> {
                { "path", "sub/修改.md" }, { "text", text }, { "expected_version", previous } });
            return new JavaScriptSerializer().Serialize(result).Contains("version");
        });
        var a = writer("一");
        var b = writer("二");
        sync.Set();
        Check(a.Result != b.Result, "One concurrent update must succeed");
        Check(File.ReadAllText(Path.Combine(edit.Root, "sub/修改.md")) == (a.Result ? "一" : "二"), "winner preserved");
        Directory.Move(view.Root, view.Root + "-moved");
        Directory.CreateDirectory(view.Root);
        File.WriteAllText(Path.Combine(view.Root, "private"), "other directory");
        Run(readOnly, "project_read_text", new { path = "private" }, true);
    }

    private static Dictionary<string, object> Value(Dictionary<string, object> result)
    {
        Check(!result.ContainsKey("isError") && result.ContainsKey("structuredContent"), Json.Serialize(result));
        return (Dictionary<string, object>)result["structuredContent"];
    }

    private static bool Failed(Dictionary<string, object> result)
    {
        return result.ContainsKey("isError") && Object.Equals(result["isError"], true);
    }

    // NetworkSnapshot and HostDesktop here are the loopback-only HostShareTests fixtures.
    private static void Network(string exe, ProjectFiles edit, ProjectFiles view)
    {
        using (var host = new ProjectServer(new LanSubnet(), new[] { edit, view }))
        using (var a = new ProjectClient(Target))
        using (var b = new ProjectClient(Target))
        using (var mcp = new McpTestClient(exe, "--projects"))
        using (var mixed = new McpTestClient(exe))
        {
            var tools = Json.Serialize(mcp.Request("tools/list", new { }));
            Check(tools.Contains("project_context") && !tools.Contains("desktop_key"), "project-only tool discovery");
            bool denied = false;
            using (var wrong = new ProjectClient(Target))
            {
                try { wrong.Connect(ProjectProtocol.NewCode()); }
                catch (System.Security.Authentication.AuthenticationException) { denied = true; }
            }
            Check(denied, "bad code accepted");
            Check(a.Connect(host.Code).Length == 2 && b.Connect(host.Code).Length == 2, "project choices");
            Check(!mcp.Sessions("project_sessions").Any(item => item["target"] == Target), "unpublished session leaked");
            a.Select(edit.Id);
            a.Publish();
            string first = mcp.Sessions("project_sessions").Single(p => p["target"] == Target)["session"];
            b.Publish();
            string second = mcp.Sessions("project_sessions").Single(p => p["target"] == Target && p["session"] != first)["session"];
            Check(Failed(mcp.Call("project_context", new { session = second })), "read before selection");
            Check(Failed(mixed.Call("desktop_screenshot", new { session = first })), "project exposed screen");
            Check(Failed(mixed.Call("desktop_download_file", new { session = first, local_path = "x", remote_path = "y" })), "legacy transfer");
            var listed = Value(mcp.Call("project_list", new { session = second }));
            Check(((IList)listed["projects"]).Count == 2, "delegated choices");
            Value(mcp.Call("project_select", new { session = second, project_id = edit.Id }));
            Check(b.Selected.Id == edit.Id && host.Connections.Length == 2, "two simultaneous peers");
            Check(Failed(mcp.Call("project_select", new { session = second, project_id = view.Id })), "project switch");
            Check(((IList)Value(mcp.Call("project_list", new { session = second }))["projects"]).Count == 1, "selection scope");
            string text = "测试\n" + new string('a', 170000);
            var saved = Value(mcp.Call("project_write_text", new { session = first, path = "remote.txt", text, expected_version = (string)null }));
            var read = Value(mixed.Call("project_read_text", new { session = second, path = "remote.txt" }));
            Check((string)read["text"] == text && (string)read["version"] == (string)saved["version"], "text read on peer");
            Value(mcp.Call("project_write_text", new { session = second, path = "remote.txt", text = "更新", expected_version = read["version"] }));
            Check(Failed(mcp.Call("project_write_text", new { session = first, path = "remote.txt", text, expected_version = read["version"] })), "stale version");
            Value(mcp.Call("project_save_checkpoint", new { session = second, text = "请复查", expected_version = (string)null }));
            Check(Json.Serialize(Value(mcp.Call("project_context", new { session = first }))).Contains("请复查"), "shared checkpoint");
            a.Dispose();
            Check(Failed(mcp.Call("project_context", new { session = first })), "old session after disconnect");
            Value(mcp.Call("project_load_checkpoint", new { session = second }));
            host.Dispose();
            Check(Failed(mcp.Call("project_context", new { session = second })), "stopped host");
        }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        string root = Path.Combine(Path.GetTempPath(), "Thixis-projects-" + Guid.NewGuid().ToString("N"));
        try
        {
            var edit = new ProjectFiles(Directory.CreateDirectory(Path.Combine(root, "项目")).FullName, false);
            var view = new ProjectFiles(Directory.CreateDirectory(Path.Combine(root, "只读")).FullName, true);
            File.WriteAllText(Path.Combine(edit.Root, "README.md"), "项目说明");
            File.WriteAllText(Path.Combine(edit.Root, "AGENTS.md"), "协作规则");
            Local(root, edit, view);
            if (args.Length > 0) Network(args[0], edit, new ProjectFiles(view.Root, true));
            Console.WriteLine("Passed {0} project sandbox, context and collaboration checks.", count);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
