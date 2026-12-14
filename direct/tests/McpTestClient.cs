using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal sealed class McpTestClient : IDisposable
{
    private readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
    private static void Check(bool condition, string diagnostic)
    {
        if (!condition) throw new Exception(diagnostic);
    }

    private readonly Process process;
    private readonly StreamWriter input;
    private int id;

    public McpTestClient(string executable, string mode = "--desktop")
    {
        process = Process.Start(new ProcessStartInfo(executable, mode) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8
        });
        input = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
        Request("initialize", new { protocolVersion = "2025-06-18", capabilities = new object(),
            clientInfo = new { name = "desktop-check", version = "1" } });
        input.WriteLine(Json.Serialize(new { jsonrpc = "2.0", method = "notifications/initialized" }));
    }

    public Dictionary<string, object> Request(string method, object parameters)
    {
        input.WriteLine(Json.Serialize(new { jsonrpc = "2.0", id = ++id, method, @params = parameters }));
        Task<string> reply = process.StandardOutput.ReadLineAsync();
        Check(reply.Wait(15000) && reply.Result != null, "No stdio reply to " + method);
        var message = Json.Deserialize<Dictionary<string, object>>(reply.Result);
        Check(Object.Equals(message["id"], id) && message.ContainsKey("result"), reply.Result);
        return (Dictionary<string, object>)message["result"];
    }

    public Dictionary<string, object> Call(string name, object arguments)
    {
        return Request("tools/call", new { name, arguments });
    }

    public Dictionary<string, string>[] Sessions(string tool)
    {
        var parts = (System.Collections.IEnumerable)Call(tool, new object())["content"];
        var part = parts.Cast<Dictionary<string, object>>().Single();
        return Json.Deserialize<Dictionary<string, string>[]>((string)part["text"]);
    }

    public string Find(string target)
    {
        var sessions = Sessions("desktop_sessions");
        var session = sessions.SingleOrDefault(row => row["target"] == target);
        return session == null ? null : session["session"];
    }

    public void Dispose()
    {
        input.Close();
        if (!process.WaitForExit(3000)) process.Kill();
        process.Dispose();
    }
}
