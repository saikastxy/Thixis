using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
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

    private static void DenyCode(string code)
    {
        using (var client = new ProjectClient(Target))
        {
            try { client.Connect(code); }
            catch (System.Security.Authentication.AuthenticationException) { count++; return; }
            throw new Exception("Invalid project code accepted");
        }
    }

    private static ProjectFiles PickFolder(LanSubnet local, ProjectSharing sharing, HostShare desktop,
        Stream tls, string root)
    {
        DesktopProtocol.WriteInput(tls, new DesktopInput(InputKind.ButtonDown, 12, 34, 1));
        Check(HostInput.Received.WaitOne(5000), "paired viewer begins a click");
        DesktopProtocol.WriteInput(tls, new DesktopInput(InputKind.ButtonUp, 12, 34, 1));
        Check(HostInput.Received.WaitOne(5000), "paired viewer click");
        IntPtr tag = HostInput.LastMessageTag;
        string before = sharing.Server.Code;
        using (var editor = new HostProjectWindow(local, sharing, desktop.SetLocalDialogOpen,
            input => input == IntPtr.Zero || desktop.IsCurrentInput(input),
            input => input == IntPtr.Zero || desktop.IsTrustedInput(input)))
        {
            // Drive the picker callback without bringing up a native dialog on the user's desktop.
            Check(editor.Handle != IntPtr.Zero, "project editor initialized");
            bool opened = false;
            editor.AddFolder(IntPtr.Add(tag, 1), delegate { opened = true; return root; });
            Check(!opened, "a different viewer cannot open the picker");
            editor.AddFolder(tag, delegate { opened = true; return null; });
            Check(opened && sharing.Projects.Count == 0 && sharing.Server.Code == before,
                "remote cancel leaves grants and project code alone");
            bool paused = false;
            editor.AddFolder(IntPtr.Zero, delegate { paused = !desktop.IsCurrentInput(tag); return null; });
            Check(!paused && desktop.IsTrustedInput(tag) && !desktop.IsTrustedInput(IntPtr.Add(tag, 1)),
                "local picker remains usable only by the current trusted viewer");
            bool interactive = false;
            editor.AddFolder(tag, delegate {
                DesktopProtocol.WriteInput(tls, new DesktopInput(InputKind.Move, 20, 50));
                interactive = HostInput.Received.WaitOne(5000);
                return root;
            });
            Check(interactive && sharing.Projects.Count == 1 && sharing.Projects[0].ReadOnly &&
                sharing.Projects[0].Root == root && sharing.Server.Code != before, "remote picker adds a read-only folder");
            string after = sharing.Server.Code;
            editor.AddFolder(tag, delegate { return root; });
            Check(sharing.Projects.Count == 1 && sharing.Server.Code == after, "duplicate folder rejected without rotation");
            editor.TogglePermission(IntPtr.Add(tag, 1));
            Check(sharing.Projects[0].ReadOnly && sharing.Server.Code == after, "stale remote permission change rejected");
            editor.TogglePermission(tag);
            Check(!sharing.Projects[0].ReadOnly && sharing.Server.Code != after, "trusted remote control grants write");
            editor.TogglePermission(tag);
            Check(sharing.Projects[0].ReadOnly, "trusted remote control revokes write");
            editor.Close();
            return sharing.Projects[0];
        }
    }

    private static void SharingModes(ProjectFiles project, bool projectsFirst)
    {
        var local = new LanSubnet();
        var window = new HostWindow();
        string desktopCode = ProjectProtocol.NewCode();
        using (var sharing = new ProjectSharing())
        using (var client = new ProjectClient(Target))
        {
            string original = null;
            if (projectsFirst)
            {
                sharing.SetProjects(new List<ProjectFiles> { project });
                sharing.Start(local, false);
                original = sharing.Server.Code;
                Check(!sharing.WithDesktop && client.Connect(original).Length == 1, "project-only pairing");
            }

            sharing.Start(local, true);
            Check(sharing.WithDesktop && sharing.Server != null && sharing.KeepAfterDesktop == projectsFirst,
                "desktop starts or adopts the project listener");
            var desktop = new HostShare(window, local, desktopCode);
            desktop.Start();
            try
            {
                using (var viewer = new TcpClient())
                {
                    viewer.ReceiveTimeout = viewer.SendTimeout = 5000;
                    viewer.Connect(IPAddress.Loopback, DesktopProtocol.Port);
                    using (var tls = ControlCode.OpenViewer(viewer.GetStream(), desktopCode))
                    {
                        Check(DesktopProtocol.ReadDecision(tls) && DesktopProtocol.ReadFrame(tls).Width == 8,
                            "desktop streaming alongside projects");
                        if (projectsFirst)
                        {
                            Check(sharing.Server.Code == original, "desktop preserved existing code");
                            client.Select(project.Id);
                        }
                        else
                        {
                            string emptyCode = sharing.Server.Code;
                            using (var empty = new ProjectClient(Target))
                                Check(empty.Connect(emptyCode).Length == 0, "automatic sharing grants no implicit folders");
                            var picked = PickFolder(local, sharing, desktop, tls, project.Root);
                            DenyCode(emptyCode);
                            DenyCode(desktopCode);
                            using (var check = new ProjectClient(Target))
                            {
                                var exposed = check.Connect(sharing.Server.Code).Single();
                                Check(exposed.Id == picked.Id && exposed.ReadOnly, "remote folder is published read-only");
                            }
                            sharing.SetProjects(new List<ProjectFiles> { project });
                            string code = sharing.Server.Code;
                            Check(client.Connect(code).Single().Id == project.Id, "add folder during desktop sharing");
                            client.Select(project.Id);
                            sharing.SetProjects(new List<ProjectFiles> { new ProjectFiles(project.Root, true) });
                            bool revoked = false;
                            try { client.Select(project.Id); }
                            catch (IOException) { revoked = true; }
                            Check(revoked && sharing.Server.Code != code, "editing permissions revoked the old session");
                            DenyCode(code);
                            using (var changed = new ProjectClient(Target))
                                Check(changed.Connect(sharing.Server.Code).Single().ReadOnly, "new grant is read-only");
                        }
                        DesktopProtocol.WriteInput(tls, new DesktopInput(InputKind.Move, 100, 100));
                        Check(HostInput.Received.WaitOne(5000), "desktop remains interactive during project use");
                    }
                }
            }
            finally
            {
                desktop.Stop("test complete");
                sharing.EndDesktop();
            }
            Check(window.Ended.WaitOne(5000), "desktop stopped");
            if (projectsFirst)
            {
                client.Select(project.Id);
                Check(sharing.Server.Code == original && !sharing.WithDesktop && !client.Closed,
                    "standalone project session survived the desktop");
                sharing.Start(local, true);
                sharing.SetKeepAfterDesktop(false);
                sharing.EndDesktop();
            }
            Check(sharing.Server == null && !sharing.WithDesktop, "coupled shutdown");
            sharing.Start(local, true);
            string kept = sharing.Server.Code;
            sharing.SetKeepAfterDesktop(true);
            sharing.EndDesktop();
            Check(sharing.Server.Code == kept && !sharing.WithDesktop, "explicitly keep projects after desktop");
            sharing.Start(local, true);
            var running = sharing.Server;
            sharing.Stop();
            Check(running.Stopped && !sharing.WithDesktop && !sharing.KeepAfterDesktop, "full shutdown overrides keep");

            sharing.Start(local, true);
            var before = sharing.Server;
            var grants = sharing.Projects;
            sharing.RebindDesktop(null);
            sharing.ForgetProjects();
            Check(before.Stopped && sharing.WithDesktop && sharing.Server == null && sharing.Projects == grants,
                "network suspension closes project connections but keeps grants");
            bool refused = false;
            try { sharing.RebindDesktop(local, "other-network"); }
            catch (InvalidOperationException) { refused = true; }
            Check(refused && sharing.Server == null, "no project listener on an unverified network");
            sharing.RebindDesktop(local, TrustedNetwork.Profile);
            Check(sharing.Server != null && sharing.Server.Code != before.Code && sharing.Projects == grants,
                "network recovery rotates the project code without adding permissions");
            sharing.RebindDesktop(null);
            sharing.EndDesktop();
            sharing.RebindDesktop(local, TrustedNetwork.Profile);
            Check(!sharing.WithDesktop && sharing.Server == null, "stop while offline cancels project rebind");
        }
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
            DenyCode(ProjectProtocol.NewCode());
            Check(a.Connect(host.Code).Length == 2 && b.Connect(host.Code).Length == 2, "project choices");
            Check(a.Summary.Contains("待选择") && a.Summary.Contains(Environment.MachineName), "authenticated project summary");
            Check(!mcp.Sessions("project_sessions").Any(item => item["target"] == Target), "unpublished session leaked");
            a.Select(edit.Id);
            a.Publish();
            string first = mcp.Sessions("project_sessions").Single(p => p["target"] == Target)["session"];
            b.Publish();
            string second = mcp.Sessions("project_sessions").Single(p => p["target"] == Target && p["session"] != first)["session"];
            Check(mcp.Sessions("project_sessions").Single(p => p["session"] == second)["project_status"] == "pending",
                "delegated project choice pending");
            Check(mcp.Sessions("project_sessions").Single(p => p["session"] == first)["summary"] == a.Summary &&
                a.Summary.Contains("读写"), "controller and agent see the same scope");
            Check(Failed(mixed.Call("terminal_run", new { session = first, command = "hostname" })), "project exposed SSH");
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

    private static void Archive(string root)
    {
        string file = Path.Combine(root, "收到.zip");
        using (var stream = File.Create(file))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            foreach (var path in new[] { "DE_Develop/", "DE_Develop/说明.txt", "DE_Develop/src/app.cs" })
                using (var output = zip.CreateEntry(path).Open())
                    if (!path.EndsWith("/")) output.WriteByte(65);
        using (var sharing = new ProjectSharing())
        {
            sharing.Start(new LanSubnet(), true);
            string before = sharing.Server.Code;
            string target = Path.Combine(root, "DE_Develop");
            using (var plan = new ProjectArchive(file, root))
                Check(plan.Count == 2 && plan.Target == target && plan.Bytes == 2, "ZIP preview path and count");
            Check(sharing.Server.Code == before && sharing.Projects.Count == 0 && !Directory.Exists(target), "preview cancelled");
            using (var plan = new ProjectArchive(file, root))
            {
                plan.CheckTarget(sharing);
                plan.Extract();
                plan.Publish(sharing);
            }
            Check(sharing.Server.Code != before && sharing.Projects.Single().ReadOnly &&
                File.ReadAllText(Path.Combine(target, "src", "app.cs")) == "A", "single-root import");
            before = sharing.Server.Code;
            bool conflict = false;
            using (var plan = new ProjectArchive(file, root))
                try { plan.CheckTarget(sharing); } catch (IOException) { conflict = true; }
            Check(conflict && sharing.Server.Code == before, "existing directory preserved");
            foreach (string invalid in new[] { "../outside", "dir/../escape", "C:/escape", "/absolute", "dir/CON", "dir/file:ads" })
            {
                using (var stream = File.Create(file))
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Create)) zip.CreateEntry(invalid);
                bool denied = false;
                try { using (new ProjectArchive(file, root)) { } } catch (InvalidDataException) { denied = true; }
                Check(denied && sharing.Server.Code == before, "unsafe ZIP " + invalid);
            }
        }
    }

    // Optional large regression. Uses synthetic files and bounded in-memory
    // queues, without contacting a LAN host or reading an existing project.
    private static void Migration(string root)
    {
        const int countFiles = 6706;
        var block = new byte[69100];
        new Random(1234).NextBytes(block);
        string source = Path.Combine(root, "sample.zip"), inbox = Path.Combine(root, "inbox");
        using (var stream = File.Create(source))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            for (int i = 0; i < countFiles; i++)
                using (var entry = zip.CreateEntry("sample/src/" + (i / 100) + "/" + i + ".bin",
                    CompressionLevel.NoCompression).Open()) entry.Write(block, 0, block.Length);

        using (var toA = new BlockingCollection<byte[]>(64))
        using (var toB = new BlockingCollection<byte[]>(64))
        using (var client = new ProtocolTests.TestPipe(toA, toB, 30000))
        using (var host = new ProtocolTests.TestPipe(toB, toA, 30000))
        using (var sender = new FileTransfer(client, new object(), delegate { }, agentClient: true, agentV2: true))
        using (var receiver = new FileTransfer(host, new object(), delegate { }, agentRoot: inbox))
        {
            var id = sender.StartAgentFile(true, source, "sample.zip", "", true);
            receiver.ReadPacket(DesktopProtocol.ReadTag(host));
            sender.ReadPacket(DesktopProtocol.ReadTag(client));
            long length = new FileInfo(source).Length;
            for (long offset = 0; offset < length; offset += FileTransfer.ChunkSize)
                receiver.ReadPacket(DesktopProtocol.ReadTag(host));
            receiver.ReadPacket(DesktopProtocol.ReadTag(host)); // EndVerified
            sender.ReadPacket(DesktopProtocol.ReadTag(client));
            var receipt = Json.Deserialize<Dictionary<string, object>>(Json.Serialize(sender.AgentStatus(id, 0)));
            Check((bool)receipt["verified"] && (string)receipt["status"] == "saved", "large upload receipt");
            Console.WriteLine("Verified one upload of {0} bytes: {1}", receipt["bytes"], receipt["sha256"]);
        }
        using (var sharing = new ProjectSharing())
        using (var plan = new ProjectArchive(Path.Combine(inbox, "sample.zip"), root))
        {
            plan.CheckTarget(sharing);
            Check(plan.Count == countFiles && plan.Target == Path.Combine(root, "sample"), "large preview");
            plan.Extract();
            plan.Publish(sharing);
            Check(sharing.Projects.Single().ReadOnly &&
                Directory.GetFiles(plan.Target, "*", SearchOption.AllDirectories).Length == countFiles, "large import");
            Console.WriteLine("Imported {0} files under one read-only root.", countFiles);
        }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (TagentModelTests.Fixture(args)) return 0;
        string root = Path.Combine(Path.GetTempPath(), "Thixis-projects-" + Guid.NewGuid().ToString("N"));
        try
        {
            if (args.Length == 1 && args[0] == "--migration")
            {
                Directory.CreateDirectory(root);
                Migration(root);
                return 0;
            }
            var edit = new ProjectFiles(Directory.CreateDirectory(Path.Combine(root, "项目")).FullName, false);
            var view = new ProjectFiles(Directory.CreateDirectory(Path.Combine(root, "只读")).FullName, true);
            File.WriteAllText(Path.Combine(edit.Root, "README.md"), "项目说明");
            File.WriteAllText(Path.Combine(edit.Root, "AGENTS.md"), "协作规则");
            Local(root, edit, view);
            TagentModelTests.Run();
            TagentWindowTests.Run();
            TagentTests.Run(root, args.Length > 0 ? args[0] : null);
            if (args.Length > 0)
            {
                SharingModes(edit, false);
                SharingModes(edit, true);
                Archive(root);
                Network(args[0], edit, new ProjectFiles(view.Root, true));
            }
            Console.WriteLine("Passed {0} project sandbox, context and collaboration checks.", count);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
