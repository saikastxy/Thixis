using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net.Security;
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

        public Host(X509Certificate2 cert, string target, bool invitation)
        {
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
                if (tag == DesktopProtocol.EnableFileTransfer || tag == DesktopProtocol.EnableTerminalShortcut) continue;
                if (files != null && FileTransfer.IsPacket(tag)) { files.ReadPacket(tag); continue; }
                var input = DesktopProtocol.ReadInput(Wire, tag);
                if (includeViewport || input.Kind != InputKind.Viewport) return input;
            }
        }

        public void CheckControlsBeforeFrame()
        {
            var surface = (ViewerSurface)viewer.Controls[0];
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

    private static byte[] Picture(Color color)
    {
        using (var bitmap = new Bitmap(13, 9))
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
        host.CheckControlsBeforeFrame();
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
        return id;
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
                    session, local_path = source, remote_path = name, summary }), "saved");
                Check(File.ReadAllBytes(remote).SequenceEqual(bytes) && Object.Equals(sent["bytes"], bytes.Length),
                    "MCP upload did not save exact bytes");
                Check(Failed(client.Call("desktop_transfer_status", new { session = other, transfer_id = sent["transfer_id"] })),
                    "receipt accessible from another session");
                Check(Failed(client.Call("desktop_upload_file", new {
                    session, local_path = source, remote_path = name, summary, overwrite = true })), "overwrite argument allowed");
                Check(Failed(client.Call("desktop_download_file", new {
                    session, local_path = local, remote_path = "../bad", summary })), "traversal allowed");
                var cli = Json.Deserialize<Dictionary<string, object>>(Cli(executable, "download " + session +
                    " \"" + name + "\" \"" + local + "\" --summary \"" + summary + "\""));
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
                Check(retry.Wait(5000) && retry.Result.Contains("等待接收方") && retry.Result.Contains("保留原文件"),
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
        try { Exercise(args[0]); return 0; }
        catch (Exception ex)
        {
            for (; ex != null; ex = ex.InnerException)
                Console.Error.WriteLine(ex.GetType().Name + ": " + ex.Message);
            return 1;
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
            using (var declined = new Host(cert, target, true))
            {
                Check(client.Find(target) == null, "Pending consent exposed a desktop");
                DesktopProtocol.WriteDecision(declined.Wire, false);
            }
            Check(client.Find(target) == null, "Declined desktop visible");

            using (var second = new Host(cert, target + "-B", false))
            {
                string b = Approve(client, second, target + "-B", Picture(Color.Blue));
                string a;
                using (var first = new Host(cert, target, true))
                {
                    a = Approve(client, first, target, Picture(Color.Red));
                    Check(a != b, "Two desktops received the same ID");
                    Check(Failed(client.Call("desktop_click", new { session = a, x = 13, y = 8 })), "Off-screen click");
                    Check(!Failed(client.Call("desktop_click", new { session = a, x = 12, y = 8, button = "right" })), "Click failed");
                    var down = first.ReadInput();
                    var up = first.ReadInput();
                    Check(down.Kind == InputKind.ButtonDown && up.Kind == InputKind.ButtonUp && down.Value == 2 &&
                        down.X == 65535 && down.Y == 65535, "Click did not reach the selected TLS peer");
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
