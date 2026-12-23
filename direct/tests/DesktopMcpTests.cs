using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using LanDesktop.Controller;
using LanDesktop.Direct;

// Drive the shipped stdio executable through two real viewer sessions. The host
// transports carry TLS in memory and receive desktop packets without invoking OS input.
internal static class DesktopMcpTests
{
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    private static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }

    private sealed class Host : IDisposable
    {
        private readonly BlockingCollection<byte[]> toHost = new BlockingCollection<byte[]>();
        private readonly BlockingCollection<byte[]> toViewer = new BlockingCollection<byte[]>();
        private readonly DesktopViewer viewer;
        private readonly Task receiving;
        public readonly SslStream Wire;
        public bool PointerEnabled;
        public readonly bool Invitation, SharedInput, SharedTerminal, Presence;
        public bool LastAgentInput;

        public Host(X509Certificate2 cert, string target, bool invitation)
        {
            Invitation = invitation;
            SharedInput = !invitation && DesktopProtocol.SupportsSharedInput(cert);
            SharedTerminal = SharedInput && DesktopProtocol.SupportsSharedTerminal(cert);
            Presence = DesktopProtocol.SupportsPresence(cert);
            string code = invitation ? DesktopProtocol.PairingCode(cert) : "fixture-paired-controller";
            viewer = new DesktopViewer(target, code, invitation, delegate { });
            Check(viewer.Handle != IntPtr.Zero, "Viewer window handle");
            receiving = Task.Run(delegate {
                using (var transport = new ProtocolTests.TestPipe(toViewer, toHost, 30000))
                    viewer.ReceiveDesktop(transport, code, delegate { });
            });
            var hostTransport = new ProtocolTests.TestPipe(toHost, toViewer, 30000);
            Wire = invitation ? DesktopProtocol.OpenHost(hostTransport, cert, code) :
                ControlCode.OpenHost(hostTransport, cert, code);
        }

        public DesktopInput ReadInput(FileTransfer files = null, bool includeViewport = false)
        {
            for (;;)
            {
                byte tag = DesktopProtocol.ReadTag(Wire);
                if (tag == DesktopProtocol.EnablePointer) { PointerEnabled = true; continue; }
                if (tag == DesktopProtocol.EnableFrameDelta) continue;
                if (tag == DesktopProtocol.EnableFileTransfer || tag == DesktopProtocol.EnableTerminalShortcut) continue;
                if (Presence && tag == DesktopProtocol.AgentActivity) continue;
                if (files != null && FileTransfer.IsPacket(tag)) { files.ReadPacket(tag); continue; }
                LastAgentInput = Presence && tag == DesktopProtocol.AgentInput;
                if (LastAgentInput) tag = DesktopProtocol.ReadTag(Wire);
                var input = DesktopProtocol.ReadInput(Wire, tag);
                if (includeViewport || input.Kind != InputKind.Viewport) return input;
            }
        }

        public void SetControl(bool owner, int count)
        {
            DesktopProtocol.WriteControlStatus(Wire, owner, count);
            var surface = (ViewerSurface)viewer.Controls[0];
            string label = SharedInput && count > 1 ? (owner ? "最高优先" : "共享操作") : (owner ? "控制中" : "仅观看");
            Check(SpinWait.SpinUntil(delegate {
                System.Windows.Forms.Application.DoEvents();
                return viewer.SupportsAttachedTerminal == (owner || SharedTerminal) && (viewer.ClipboardService != null) == owner &&
                    surface.Access.ViewOnly == (!owner && !SharedInput) && viewer.Text.Contains(label + " " + count + "/4");
            }, 5000), "viewer did not apply authenticated role and connection count");
        }

        public void ResetSharedInput()
        {
            var surface = (ViewerSurface)viewer.Controls[0];
            surface.Tools.Run(GlassAction.ResetInput);
            Check(ReadInput().Kind == InputKind.ReleaseAll && !LastAgentInput, "reset must stay a manual input");
        }

        private DesktopAttachment.Lease OpenTerminal(byte seed)
        {
            var opening = Task.Run(() => viewer.TerminalService.Acquire());
            Check(DesktopProtocol.ReadTag(Wire) == (SharedTerminal ? DesktopProtocol.StartSharedTerminal :
                DesktopProtocol.StartAgentTerminal), "viewer did not negotiate the correct terminal protocol");
            var key = Enumerable.Repeat(seed, DesktopProtocol.TerminalKeyBytes).ToArray();
            Wire.WriteByte(DesktopProtocol.TerminalReady);
            Wire.WriteByte((byte)key.Length);
            Wire.Write(key, 0, key.Length);
            Wire.Flush();
            Check(opening.Wait(5000) && opening.Result.Key == Convert.ToBase64String(key), "terminal credential was not delivered");
            return opening.Result;
        }

        public void CheckTerminalHandoff()
        {
            using (var original = OpenTerminal(1))
            {
                if (Presence) DesktopProtocol.WritePresence(Wire, new DesktopPresence(15, 5, 5, 1));
                SetControl(false, 4);
                Check(Presence ? viewer.Presence != null && viewer.Presence.Agents == 5 &&
                    viewer.Presence.Self == 1 : viewer.Presence == null, "viewer received negotiated agent colors");
                Check(original.Active == SharedTerminal, "only legacy host terminals should end on priority change");
                if (!SharedTerminal) return;
                using (var second = viewer.TerminalService.Acquire())
                    Check(second.Key == original.Key, "the current desktop should keep the same credential");
                DesktopProtocol.WriteTag(Wire, DesktopProtocol.TerminalEnded);
                Check(SpinWait.SpinUntil(() => !original.Active, 5000), "lost listener retained a stale credential");
                using (var replacement = OpenTerminal(2))
                    Check(original.Key != replacement.Key, "a lower-priority desktop can obtain a new credential");
                Check(DesktopProtocol.ReadTag(Wire) == DesktopProtocol.StopAgentTerminal, "replacement did not stop normally");
            }
        }

        public void CheckControlsBeforeFrame()
        {
            var surface = (ViewerSurface)viewer.Controls[0];
            // The first role notification refreshes the hidden test form and
            // requests its fitted viewport. Read it before the higher-priority
            // reset can overtake it and leave it in front of the 100% request.
            if (!Invitation)
            {
                var initial = ReadInput(includeViewport: true);
                Check(initial.Kind == InputKind.Viewport && initial.X == surface.ClientSize.Width &&
                    initial.Y == surface.ClientSize.Height, "initial shared desktop requests the fitted viewport");
            }
            surface.Tools.Update("waiting", true, true, false, false);
            surface.Tools.Run(GlassAction.ResetInput);
            Check(ReadInput().Kind == InputKind.ReleaseAll, "reset reaches the TLS peer before the first image");
            surface.Tools.Run(GlassAction.Pixels);
            var full = ReadInput(includeViewport: true);
            Check(full.Kind == InputKind.Viewport && full.X == DesktopProtocol.MaxDimension &&
                full.Y == DesktopProtocol.MaxDimension, "100% requests all remote pixels");
            surface.Tools.Run(GlassAction.Pixels);
            var fit = ReadInput(includeViewport: true);
            Check(fit.Kind == InputKind.Viewport && fit.X == surface.ClientSize.Width &&
                fit.Y == surface.ClientSize.Height, "fit requests window-sized frames");
        }

        public void Dispose()
        {
            Wire.Dispose();
            Check(receiving.Wait(5000), "Viewer did not stop on host disconnect");
            viewer.Dispose();
            toHost.Dispose();
            toViewer.Dispose();
        }
    }

    private static IEnumerable<Dictionary<string, object>> Parts(Dictionary<string, object> result)
    {
        return ((System.Collections.IEnumerable)result["content"]).Cast<Dictionary<string, object>>();
    }

    private static bool Failed(Dictionary<string, object> result)
    {
        return result.ContainsKey("isError") && Object.Equals(result["isError"], true);
    }

    private static byte[] Picture(Color color, int width = 13)
    {
        using (var bitmap = new Bitmap(width, 9))
        using (var graphics = Graphics.FromImage(bitmap))
        using (var output = new MemoryStream())
        {
            graphics.Clear(color);
            bitmap.Save(output, ImageFormat.Jpeg);
            return output.ToArray();
        }
    }

    private static string Approve(McpTestClient client, Host host, string target, byte[] jpeg)
    {
        DesktopProtocol.WriteDecision(host.Wire, true);
        string id = null;
        Check(SpinWait.SpinUntil(() => (id = client.Find(target)) != null, 5000), "Approved target missing: " + target);
        Check(Failed(client.Call("desktop_screenshot", new { session = id })), "Screenshot before first frame");
        if (!host.Invitation)
        {
            Check(DesktopProtocol.ReadTag(host.Wire) == DesktopProtocol.EnableControlStatus,
                "control-code session requests status before other capabilities");
        }
        if (host.Presence)
            Check(DesktopProtocol.ReadTag(host.Wire) == DesktopProtocol.EnablePresence,
                "new viewer requests activity only after approval");
        if (!host.Invitation) host.SetControl(true, 1);
        host.CheckControlsBeforeFrame();
        Check(host.PointerEnabled, "viewer opted in to independent pointer updates");
        DesktopProtocol.WriteFrame(host.Wire, 13, 9, jpeg);
        Dictionary<string, object> image = null;
        Check(SpinWait.SpinUntil(delegate {
            var reply = client.Call("desktop_screenshot", new { session = id });
            if (Failed(reply)) return false;
            image = Parts(reply).Single(part => Object.Equals(part["type"], "image"));
            return true;
        }, 5000), "Missing remote frame");
        Check(Object.Equals(image["mimeType"], "image/jpeg") && Object.Equals(image["data"],
            Convert.ToBase64String(jpeg)), "Wrong desktop image");
        if (host.Presence) Check(DesktopProtocol.ReadTag(host.Wire) == DesktopProtocol.AgentActivity,
            "successful screenshot signals activity without injecting input");
        return id;
    }

    private static void ControlHandoff(McpTestClient client, Host host, string session)
    {
        host.CheckTerminalHandoff();
        var info = client.Sessions("desktop_sessions").Single(row => row["session"] == session);
        Check(info["summary"].Contains(host.SharedInput ? "共享操作 4/4" : "仅观看 4/4") && !Boolean.Parse(info["agent_files"]),
            "lower-priority session advertises its current permissions");
        Check(!Failed(client.Call("desktop_screenshot", new { session })), "shared desktop remains visible");
        Check(Failed(client.Call("desktop_click", new { session, x = 1, y = 1 })) != host.SharedInput &&
            Failed(client.Call("desktop_key", new { session, keys = new[] { 65 } })) != host.SharedInput,
            "MCP input follows negotiated host arbitration");
        if (host.SharedInput)
        {
            Check(info["summary"].Contains("同时操作时后加入者优先"), "MCP priority hint");
            foreach (var kind in new[] { InputKind.ButtonDown, InputKind.ButtonUp, InputKind.KeyDown, InputKind.KeyUp })
                Check(host.ReadInput().Kind == kind && host.LastAgentInput == host.Presence,
                    "shared input origin must follow negotiation");
            host.ResetSharedInput();
        }
        var files = client.Call("desktop_download_file", new { session, local_path = "test", remote_path = "test" });
        Check(Failed(files) && Parts(files).Single()["text"].ToString().Contains(host.SharedInput ? "仅最后加入" : "仅可观看"),
            "lower-priority file request was not rejected before transfer");
        host.SetControl(true, 2);
        Check(!Failed(client.Call("desktop_move", new { session, x = 2, y = 3 })) &&
            host.ReadInput().Kind == InputKind.Move, "control recovery or input replay");
        host.SetControl(true, 1);
    }

    private static string Cli(string executable, string command, bool success = true)
    {
        using (var process = Process.Start(new ProcessStartInfo(executable, "--desktop " + command) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        }))
        {
            if (!process.WaitForExit(12000)) { process.Kill(); throw new Exception("CLI stalled: " + command); }
            string error = process.StandardError.ReadToEnd();
            Check(process.ExitCode == (success ? 0 : 1), "CLI exit status: " + command + " " + error);
            return success ? process.StandardOutput.ReadToEnd() : error;
        }
    }

    private static Dictionary<string, object> Progress(Dictionary<string, object> reply, string expected)
    {
        Check(!Failed(reply), "File operation failed: " + Json.Serialize(reply));
        var result = (Dictionary<string, object>)reply["structuredContent"];
        Check(Object.Equals(result["status"], expected), Json.Serialize(reply));
        return result;
    }

    private static void Observe(McpTestClient client, Host host, string session)
    {
        var changed = Task.Run(delegate {
            return client.Call("desktop_click", new { session, x = 2, y = 3, wait_for_change = true });
        });
        Check(host.ReadInput().Kind == InputKind.ButtonDown && host.ReadInput().Kind == InputKind.ButtonUp, "one click");
        Thread.Sleep(60);
        var shape = new PointerShape(1, 1, 0, 0, new byte[] { 0, 255, 0, 255 });
        var pointer = new DesktopPointer(2, 3, 13, 9, shape);
        DesktopProtocol.WritePointer(host.Wire, pointer, null);
        DesktopProtocol.WritePointer(host.Wire, new DesktopPointer(8, 4, 13, 9, shape), pointer);
        DesktopProtocol.WriteFrame(host.Wire, 13, 9, Picture(Color.Red));
        Thread.Sleep(220);
        Check(!changed.IsCompleted, "pointer motion or an identical keepalive was considered a change");
        DesktopProtocol.WriteFrame(host.Wire, 13, 9, Picture(Color.Green));
        Check(Parts(changed.Result).Any(x => Object.Equals(x["type"], "image")) &&
            Object.Equals(((Dictionary<string, object>)changed.Result["structuredContent"])["status"], "changed"),
            "changed screenshot not returned");
        var idle = client.Call("desktop_click", new { session, x = 1, y = 1, wait_for_change = true, timeout_ms = 350 });
        Check(Parts(idle).Single()["text"].ToString().Contains("未观察到变化"), "timeout did not distinguish queueing");
        Check(host.ReadInput().Kind == InputKind.ButtonDown && host.ReadInput().Kind == InputKind.ButtonUp, "timeout click");
        DesktopProtocol.WriteFrame(host.Wire, 15, 9, Picture(Color.Green, 15));
        Thread.Sleep(180);
        var resized = client.Call("desktop_click", new { session, x = 3, y = 1, wait_for_change = true });
        var state = (Dictionary<string, object>)resized["structuredContent"];
        Check(Object.Equals(state["status"], "resized") && Object.Equals(state["width"], 15), "stale click not suppressed");
        client.Call("desktop_move", new { session, x = 0, y = 0 });
        Check(host.ReadInput().Kind == InputKind.Move, "click repeated on timeout or resize");
    }

    private static void Files(string executable, McpTestClient client, Host host, string session, string other)
    {
        string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "MCP files " + Guid.NewGuid().ToString("N"))).FullName;
        string root = Path.Combine(dir, "Host"), source = Path.Combine(dir, "原始 文件.bin");
        string local = Path.Combine(dir, "下载 文件.bin"), name = "远端 文件.bin";
        string remote = Path.Combine(root, name);
        const string summary = "修复导出结果缺页，替换上一版。";
        try
        {
            byte[] bytes = new byte[3 * FileTransfer.ChunkSize + 71];
            new Random(2026).NextBytes(bytes);
            File.WriteAllBytes(source, bytes);
            var sessions = Json.Deserialize<Dictionary<string, object>[]>(Cli(executable, "sessions"));
            Check(sessions.Any(row => Object.Equals(row["session"], session) && Object.Equals(row["agent_files"], true)),
                "CLI does not advertise file support");
            using (var files = new FileTransfer(host.Wire, new object(), delegate { host.Wire.Close(); }, agentRoot: root))
            {
                // The Host reads file packets until the final cursor movement.
                Task<DesktopInput> loop = Task.Run(() => host.ReadInput(files));
                var sent = Progress(client.Call("desktop_upload_file", new {
                    session, local_path = source, remote_path = name, summary, verify_sha256 = true }), "saved");
                Check((bool)sent["verified"] && ((string)sent["sha256"]).Length == 64, "missing SHA-256");
                Check(File.ReadAllBytes(remote).SequenceEqual(bytes) && Object.Equals(sent["bytes"], bytes.Length),
                    "MCP upload did not save exact bytes");
                Check(Failed(client.Call("desktop_transfer_status", new { session = other, transfer_id = sent["transfer_id"] })),
                    "receipt accessible from another session");
                Check(Failed(client.Call("desktop_upload_file", new {
                    session, local_path = source, remote_path = name, summary, overwrite = true })), "overwrite argument allowed");
                Check(Failed(client.Call("desktop_download_file", new {
                    session, local_path = local, remote_path = "../bad", summary })), "traversal allowed");
                var cli = Json.Deserialize<Dictionary<string, object>>(Cli(executable, "download " + session +
                    " \"" + name + "\" \"" + local + "\" --summary \"" + summary + "\" --expected-sha256 " + sent["sha256"]));
                Check((bool)cli["verified"] && Object.Equals(cli["sha256"], sent["sha256"]), "CLI verified download");
                Check(Object.Equals(cli["status"], "saved") && Object.Equals(cli["local_path"], local) &&
                    File.ReadAllBytes(local).SequenceEqual(bytes), "CLI download did not save exact bytes");
                Check(Cli(executable, "download " + session + " missing.bin \"" + local + "\"", false).Contains("不存在"),
                    "CLI error/exit code");
                File.WriteAllText(source, "已补全缺失的页面。");
                var pending = Progress(client.Call("desktop_upload_file", new {
                    session, local_path = source, remote_path = name, summary }), "awaiting_confirmation");
                Check(files.PendingOverwrite != null && files.PendingOverwrite.Summary == summary &&
                    File.ReadAllBytes(remote).SequenceEqual(bytes), "summary missing or target changed before approval");
                Check(!Failed(client.Call("desktop_screenshot", new { session })), "prompt blocked the session");
                files.ResolveOverwrite(files.PendingOverwrite, true);
                Progress(client.Call("desktop_transfer_status", new { session, transfer_id = pending["transfer_id"] }), "saved");
                Check(File.ReadAllText(remote) == File.ReadAllText(source), "MCP overwrite result");
                var upload = Json.Deserialize<Dictionary<string, object>>(Cli(executable,
                    "upload " + session + " \"" + source + "\" new.txt --summary \"" + summary + "\""));
                Check(Object.Equals(upload["status"], "saved"), "CLI upload");
                var receipt = Json.Deserialize<Dictionary<string, object>>(Cli(executable,
                    "status " + session + " " + upload["transfer_id"]));
                Check(Object.Equals(receipt["status"], "saved"), "CLI status");
                Task<string> retry = Task.Run(() => Cli(executable,
                    "upload " + session + " \"" + source + "\" new.txt --summary \"" + summary + "\"", false));
                Check(SpinWait.SpinUntil(() => files.PendingOverwrite != null, 5000) &&
                    files.PendingOverwrite.Summary == summary, "CLI overwrite summary");
                Thread.Sleep(2200); // Let the command receive awaiting_confirmation and poll once.
                Check(!retry.IsCompleted, "CLI did not wait for the receiver");
                files.ResolveOverwrite(files.PendingOverwrite, false);
                Check(retry.Wait(5000) && retry.Result.Contains("等待确认覆盖") && retry.Result.Contains("保留原文件"),
                    "CLI reported a declined overwrite as saved");
                string copy = Path.Combine(dir, "final.txt");
                Progress(client.Call("desktop_download_file", new {
                    session, local_path = copy, remote_path = "new.txt", summary }), "saved");
                Check(File.ReadAllText(copy) == File.ReadAllText(source), "MCP download");
                Check(!Failed(client.Call("desktop_move", new { session, x = 3, y = 2 })) &&
                    loop.Wait(5000) && loop.Result.Kind == InputKind.Move, "desktop input after file transfer");
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--fixture")
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            if (args[1] == "builtin" || args[1] == "direct")
            {
                Console.InputEncoding = new UTF8Encoding(false);
                var request = Json.Deserialize<Dictionary<string, string>>(Console.In.ReadToEnd());
                if (args[1] == "direct")
                {
                    string fingerprint = "SHA256:" + new string('x', 43);
                    if (request["Code"] != "" || Convert.FromBase64String(request["Identity"]).Length != 32) return 3;
                    if (request["HostPin"] == null && request["Command"] == "hostname")
                    {
                        Console.WriteLine(fingerprint);
                        Console.WriteLine(Environment.MachineName);
                        return 0;
                    }
                    if (request["HostPin"] != fingerprint) return 4;
                    Console.Write(request["Command"]);
                    return 0;
                }
                if (request["Code"] != "测试用终端密码") return 2;
                if (request["Command"] == "large-output")
                {
                    Console.Write(new string('文', 8191) + "🚀结束");
                    Console.Error.Write(new string('\u0001', 8193));
                    return 7;
                }
                Console.Write(request["Command"] == "hostname" ? Environment.MachineName : request["Command"]);
                return 0;
            }
            if (args[1] == "hostname") { Console.WriteLine(Environment.MachineName); return 0; }
            if (args[1] == "slow")
            {
                Console.Write("开始");
                Console.Out.Flush();
                Thread.Sleep(2700);
                Console.Write("结束");
                return 0;
            }
            Console.Write("stdout");
            Console.Error.Write("stderr");
            return 7;
        }
        try { Exercise(args[0]); return 0; }
        catch (Exception ex)
        {
            for (; ex != null; ex = ex.InnerException)
                Console.Error.WriteLine(ex.GetType().Name + ": " + ex.Message);
            return 1;
        }
    }

    private static void Ssh(McpTestClient client, string target, string desktop)
    {
        string id;
        Check(Failed(client.Call("terminal_run", new { session = desktop, command = "hostname" })),
            "desktop alone exposed command execution");
        using (var ssh = new SshAgentSession(target, "fixture", command =>
            new ProcessStartInfo(typeof(DesktopMcpTests).Assembly.Location, "--fixture " + command)))
        {
            string summary = ssh.VerifyAndPublish();
            var sessions = client.Sessions("desktop_sessions");
            var terminal = sessions.Single(s => s["mode"] == "terminal");
            id = terminal["session"];
            Check(summary == terminal["summary"] && terminal["hostname"] == Environment.MachineName &&
                sessions.Single(s => s["session"] == desktop)["summary"].Contains("终端已授权"), "SSH session summary");
            Check(Failed(client.Call("desktop_screenshot", new { session = id })), "terminal exposed desktop");
            var result = Progress(client.Call("terminal_run", new { session = id, command = "fail" }), "exited");
            Check((int)result["exit_code"] == 7 && (string)result["stdout"] == "stdout" && (string)result["stderr"] == "stderr",
                "separate process outputs and nonzero exit code");
            var slow = Progress(client.Call("terminal_run", new { session = id, command = "slow" }), "running");
            string combined = (string)slow["stdout"];
            for (int i = 0; i < 24 && slow["exit_code"] == null; i++)
            {
                var reply = client.Call("terminal_output", new { session = id, task_id = slow["task_id"],
                    stdout_offset = slow["stdout_offset"], stderr_offset = slow["stderr_offset"] });
                slow = (Dictionary<string, object>)reply["structuredContent"];
                combined += (string)slow["stdout"];
            }
            Check(combined == "开始结束" && Object.Equals(slow["exit_code"], 0), "SSH continuation offsets");
        }
        Check(Failed(client.Call("terminal_run", new { session = id, command = "hostname" })) &&
            client.Sessions("desktop_sessions").Single(s => s["session"] == desktop)["summary"].Contains("终端未授权"),
            "SSH authorization outlived its window");
        using (var builtIn = new SshAgentSession(target, "Thixis", command =>
            new ProcessStartInfo(typeof(DesktopMcpTests).Assembly.Location, "--fixture builtin"), "测试用终端密码"))
        {
            builtIn.VerifyAndPublish();
            var sessions = client.Sessions("desktop_sessions");
            var terminal = sessions.Single(s => s["mode"] == "terminal" && s["terminal_type"] == "thixis");
            Check(!Json.Serialize(sessions).Contains("测试用终端密码"), "pairing code leaked through session listing");
            var result = Progress(client.Call("terminal_run", new { session = terminal["session"], command = "测试输出" }), "exited");
            Check((string)result["stdout"] == "测试输出", "built-in terminal pipe input and output");
        }
        using (var direct = new SshAgentSession(target, "Thixis", command =>
            new ProcessStartInfo(typeof(DesktopMcpTests).Assembly.Location, "--fixture direct"), ""))
        {
            direct.VerifyAndPublish();
            var sessions = client.Sessions("desktop_sessions");
            var terminal = sessions.Single(s => s["mode"] == "terminal" && s["terminal_type"] == "thixis");
            Check(terminal["hostname"] == Environment.MachineName && !Json.Serialize(sessions).Contains("SHA256:"),
                "direct terminal probe retains the host pin outside of session metadata");
            var result = Progress(client.Call("terminal_run", new { session = terminal["session"], command = "定向任务" }), "exited");
            Check((string)result["stdout"] == "定向任务", "direct terminal uses the pinned host for subsequent jobs");
            var log = new StringBuilder();
            var typed = Task.Run(() => direct.RunInWindow("标签命令", text => log.Append(text)));
            Check(typed.Wait(5000) && typed.Result == 0 && log.ToString() == "标签命令", "tab command uses its own output");
        }
    }

    private static Dictionary<string, object>[] Dispatch(McpTestClient client, params object[] jobs)
    {
        var reply = client.Call("terminal_run_many", new { jobs });
        Check(!Failed(reply), Json.Serialize(reply));
        var payload = (Dictionary<string, object>)reply["structuredContent"];
        return ((System.Collections.IEnumerable)payload["results"]).Cast<Dictionary<string, object>>().ToArray();
    }

    private static DesktopPipeServer ProjectFixture(SessionInfo info)
    {
        var pipe = new DesktopPipeServer(delegate(string name, Dictionary<string, object> args) {
            if (name == "desktop_info") return info.Describe();
            if (name != "project_context") throw new InvalidOperationException("project only");
            return new { structuredContent = new { project = info.Describe()["project"] } };
        });
        pipe.Start();
        return pipe;
    }

    private static void TagentTools(string executable, McpTestClient desktop, string target)
    {
        int forwarded = 0;
        using (var projects = new McpTestClient(executable, "--projects"))
        using (var info = new SessionInfo(target, Environment.MachineName, "project"))
        using (var pipe = new DesktopPipeServer(delegate(string name, Dictionary<string, object> args) {
            if (name == "desktop_info") return info.Describe();
            Interlocked.Increment(ref forwarded);
            if (name == "project_purpose" && Object.Equals(args["purpose"], "补充测试"))
                return new { structuredContent = new { tagent = new { state = "waiting" } } };
            if (name == "project_tagent") return new { structuredContent = new { tagent = new { state = "ready" } } };
            throw new InvalidOperationException("Unknown request");
        }))
        {
            var choice = new Dictionary<string, object> {
                { "project_id", Guid.NewGuid().ToString("N") }, { "name", "TagentFixture" }, { "read_only", true } };
            info.UpdateProject(new ProjectOption(choice), true);
            pipe.Start();
            string schema = Json.Serialize(projects.Request("tools/list", new { }));
            Check(schema.Contains("project_purpose") && schema.Contains("project_tagent") && schema.Contains("\"maxLength\":800"),
                "Tagent tools unavailable in project-only mode");
            var published = projects.Sessions("project_sessions").SingleOrDefault(s => s["target"] == target);
            Check(published != null, "MCP project pipe not visible for Tagent tests");
            Check(!Boolean.Parse(published["tagent_enabled"]) && published["agent_id"] == null &&
                !published["summary"].Contains("Tagent "), "disabled project gained Tagent metadata");
            string session = published["session"];
            Check(Failed(projects.Call("project_purpose", new { session, purpose = "补充测试" })), "purpose sent to disabled project");
            info.UpdateProject(null, true, "purpose_required");
            var pending = projects.Sessions("project_sessions").Single(s => s["session"] == session);
            Check(pending["project_status"] == "pending" && pending["agent_id"] == null &&
                pending["next_step"].Contains("project_select"), "pending selection gained an agent ID");
            Check(Failed(projects.Call("project_purpose", new { session, purpose = "补充测试" })), "purpose sent before selection");
            info.UpdateProject(new ProjectOption(choice, "A12"), true, "purpose_required");
            var entry = desktop.Sessions("desktop_sessions").SingleOrDefault(s => s["session"] == session);
            Check(entry != null && Boolean.Parse(entry["tagent_enabled"]) && entry["tagent_state"] == "purpose_required" &&
                entry["agent_id"] == "A12" && entry["summary"].Contains("A12") && entry["next_step"].Contains("project_purpose"),
                "selected project did not identify its agent or ask for purpose");
            Check(Failed(projects.Call("project_purpose", new { session, purpose = " " })) &&
                Failed(projects.Call("project_purpose", new { session, purpose = new string('x', 801) })) &&
                Failed(projects.Call("project_purpose", new { session, purpose = "补充测试", extra = true })) &&
                Failed(projects.Call("project_tagent", new { session, extra = true })) && forwarded == 0,
                "malformed, unselected or disabled Tagent request forwarded");
            Check(Json.Serialize(projects.Call("project_purpose", new { session, purpose = "补充测试" })).Contains("waiting") &&
                Json.Serialize(desktop.Call("project_tagent", new { session })).Contains("ready") && forwarded == 2,
                "Tagent tools did not preserve the selected session across MCP modes");
        }
    }

    private static void MultipleDevices(string executable, McpTestClient client, string first, string second)
    {
        // The two devices deliberately report the same hostname. Match the
        // target and mode, then use the independent ID for every operation.
        int started = 0;
        using (var together = new CountdownEvent(2))
        using (var projects = new McpTestClient(executable, "--projects"))
        using (var left = new SessionInfo(first, Environment.MachineName, "project"))
        using (var right = new SessionInfo(second, Environment.MachineName, "project"))
        using (ProjectFixture(left))
        using (ProjectFixture(right))
        {
            left.UpdateProject(new ProjectOption(new Dictionary<string, object> {
                { "project_id", Guid.NewGuid().ToString("N") }, { "name", "A" }, { "read_only", false } }), true);
            right.UpdateProject(new ProjectOption(new Dictionary<string, object> {
                { "project_id", Guid.NewGuid().ToString("N") }, { "name", "B" }, { "read_only", true } }), true);
            Func<string, ProcessStartInfo> start = delegate(string command) {
                if (command != "hostname") Interlocked.Increment(ref started);
                if (command == "左" || command == "右")
                {
                    together.Signal();
                    if (!together.Wait(5000)) throw new IOException("Terminal calls were serialized.");
                }
                return new ProcessStartInfo(typeof(DesktopMcpTests).Assembly.Location, "--fixture builtin");
            };
            using (var a = new SshAgentSession(first, "Thixis", start, "测试用终端密码"))
            using (var b = new SshAgentSession(second, "Thixis", start, "测试用终端密码"))
            {
                a.VerifyAndPublish();
                b.VerifyAndPublish();
                var all = client.Sessions("desktop_sessions");
                string one = all.Single(s => s["target"] == first && s["mode"] == "terminal")["session"];
                string two = all.Single(s => s["target"] == second && s["mode"] == "terminal")["session"];
                Check(one != two && !Json.Serialize(projects.Request("tools/list", new { })).Contains("terminal_run"),
                    "terminal sessions or project-only tools not isolated");
                foreach (string target in new[] { first, second })
                {
                    var matches = Json.Deserialize<Dictionary<string, string>[]>((string)Parts(
                        client.Call("desktop_sessions", new { target })).Single()["text"]);
                    Check(matches.Length == 3 && matches.All(s => s["target"] == target), "target filter mixed devices");
                    var item = Json.Deserialize<Dictionary<string, string>[]>((string)Parts(
                        projects.Call("project_sessions", new { target })).Single()["text"]).Single();
                    var context = client.Call("project_context", new { session = item["session"] });
                    Check(item["mode"] == "project" && item["target"] == target &&
                        Object.Equals(((Dictionary<string, object>)context["structuredContent"])["project"],
                            target == first ? "A" : "B"), "project call routed to the wrong device");
                }
                var job = new { session = one, command = "must not run" };
                Check(Failed(client.Call("terminal_run_many", new { jobs = new[] { job, job } })) &&
                    Failed(client.Call("terminal_run_many", new { jobs = new[] { job, new { session = two, command = "" } } })) &&
                    Failed(client.Call("terminal_run_many", new { jobs = new[] { new { session = one, command = "x", all = true } } })) &&
                    Failed(client.Call("terminal_run_many", new { jobs = new[] { new { session = one, command = new string('x', 8193) } } })) &&
                    Failed(client.Call("terminal_run_many", new { jobs = Enumerable.Range(0, 9).Select(i =>
                        new { session = i == 0 ? one : Guid.NewGuid().ToString("N"), command = "x" }).ToArray() })) &&
                    Failed(client.Call("terminal_run_many", new { jobs = new object[0] })) && started == 0,
                    "malformed batch had side effects");
                var results = Dispatch(client, new { session = two, target = second, command = "右" },
                    new { session = one, command = "左" });
                Check(results.Length == 2 && started == 2 && Object.Equals(results[0]["session"], two) &&
                    Object.Equals(results[0]["target"], second) && Object.Equals(results[0]["stdout"], "右") &&
                    Object.Equals(results[1]["session"], one) && Object.Equals(results[1]["target"], first) &&
                    Object.Equals(results[1]["stdout"], "左"), "parallel terminal routing or order");
                Check(Failed(client.Call("terminal_output", new { session = two, task_id = results[1]["task_id"] })) &&
                    !Failed(client.Call("terminal_output", new { session = one, task_id = results[1]["task_id"] })),
                    "batch task crossed terminal sessions");
                string project = all.Single(s => s["target"] == first && s["mode"] == "project")["session"];
                string desktop = all.Single(s => s["target"] == second && s["mode"] == "desktop")["session"];
                var denied = Dispatch(client, new { session = project, command = "blocked" },
                    new { session = desktop, command = "blocked" }, new { session = one, target = second, command = "blocked" });
                Check(denied.All(item => item.ContainsKey("error")) && started == 2, "terminal mode or address not checked");
                a.Dispose();
                var partial = Dispatch(client, job, new { session = two, command = "继续" });
                Check(partial[0].ContainsKey("error") && Object.Equals(partial[1]["stdout"], "继续") && started == 3,
                    "revoked terminal disrupted the other device");
                var page = Dispatch(client, new { session = two, command = "large-output" }).Single();
                Check((bool)page["more"] && !(bool)page["truncated"] && (int)page["exit_code"] == 7 &&
                    (int)page["stdout_offset"] == 8191 && (int)page["stderr_offset"] == 8192 &&
                    !Json.Serialize(page).Contains("测试用终端密码"), "terminal batch paging or secret exposure");
                var tail = Progress(client.Call("terminal_output", new { session = two, task_id = page["task_id"],
                    stdout_offset = page["stdout_offset"], stderr_offset = page["stderr_offset"] }), "exited");
                Check(!(bool)tail["more"] && (string)tail["stdout"] == "🚀结束" && (string)tail["stderr"] == "\u0001",
                    "batch offsets lost log data or split a surrogate pair");
            }
        }
    }

    private static X509Certificate2 LegacyTerminalHost(X509Certificate2 current, bool sharedInput)
    {
        using (var key = new RSACng(2048))
        {
            var request = new CertificateRequest("CN=LanDesktop", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            foreach (var ext in current.Extensions)
                if (ext.Oid.Value != "1.3.6.1.4.1.32473.45831.8" && ext.Oid.Value != "1.3.6.1.4.1.32473.45831.10" &&
                    (sharedInput || ext.Oid.Value != "1.3.6.1.4.1.32473.45831.7"))
                    request.CertificateExtensions.Add(ext);
            using (var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1)))
            {
                string password = Guid.NewGuid().ToString("N");
                byte[] pfx = cert.Export(X509ContentType.Pfx, password);
                try { return new X509Certificate2(pfx, password, X509KeyStorageFlags.UserKeySet); }
                finally { Array.Clear(pfx, 0, pfx.Length); }
            }
        }
    }

    private static void Exercise(string executable)
    {
        string target = "MCP-check-" + Guid.NewGuid().ToString("N");
        using (var client = new McpTestClient(executable))
        using (var cert = DesktopProtocol.CreateCertificate())
        {
            var list = client.Request("tools/list", new object());
            Check(((System.Collections.IList)list["tools"]).Count >= 9, "MCP tool discovery before pairing");
            TagentTools(executable, client, target);
            using (var declined = new Host(cert, target, true))
            {
                Check(client.Find(target) == null, "Pending consent exposed a desktop");
                DesktopProtocol.WriteDecision(declined.Wire, false);
            }
            Check(client.Find(target) == null, "Declined desktop visible");

            foreach (bool sharedInput in new[] { false, true })
            using (var legacy = LegacyTerminalHost(cert, sharedInput))
            using (var oldHost = new Host(legacy, target, false))
            {
                Check(!oldHost.SharedTerminal && oldHost.SharedInput == sharedInput,
                    "legacy terminals are independent of shared mouse and keyboard support");
                ControlHandoff(client, oldHost, Approve(client, oldHost, target, Picture(Color.Blue)));
            }

            using (var second = new Host(cert, target + "-B", false))
            {
                string b = Approve(client, second, target + "-B", Picture(Color.Blue));
                ControlHandoff(client, second, b);
                Ssh(client, target + "-B", b);
                string a;
                using (var first = new Host(cert, target, true))
                {
                    a = Approve(client, first, target, Picture(Color.Red));
                    Check(a != b, "Two desktops received the same ID");
                    MultipleDevices(executable, client, target, target + "-B");
                    Check(Failed(client.Call("desktop_click", new { session = a, x = 13, y = 8 })), "Off-screen click");
                    Check(!Failed(client.Call("desktop_click", new { session = a, x = 12, y = 8, button = "right" })), "Click failed");
                    var down = first.ReadInput();
                    var up = first.ReadInput();
                    Check(down.Kind == InputKind.ButtonDown && up.Kind == InputKind.ButtonUp && down.Value == 2 &&
                        down.X == 65535 && down.Y == 65535, "Click did not reach the selected TLS peer");
                    Observe(client, first, a);
                    Files(executable, client, first, a, b);
                }
                Check(client.Find(target) == null && Failed(client.Call("desktop_key", new { session = a, keys = new[] { 65 } })),
                    "Disconnected ID still accepted input");
                Check(Failed(client.Call("desktop_download_file", new { session = a, local_path = "x", remote_path = "x" })),
                    "Disconnected ID still accepted file requests");
                Check(!Failed(client.Call("desktop_key", new { session = b, keys = new[] { 17, 65 } })), "Second session lost");
                foreach (int key in new[] { 17, 65, -65, -17 })
                {
                    var packet = second.ReadInput();
                    Check(packet.Kind == (key > 0 ? InputKind.KeyDown : InputKind.KeyUp) && packet.Value == Math.Abs(key),
                        "Keyboard chord routed incorrectly");
                }
            }
        }
        Console.WriteLine("Passed paired desktop MCP/CLI, TLS files, overwrite consent, input, screenshot and session isolation checks.");
    }
}
