using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using LanDesktop.Direct;

// Local fixtures only. No real API credentials, model weights or network service required.
internal static class TagentModelTests
{
    private const string KeyName = "THIXIS_TEST_PROVIDER_KEY", TestKey = "local-test-value";

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception("Tagent model: " + message);
    }

    private static void Invalid(TagentSettings settings)
    {
        try { settings.Validate(); }
        catch (ArgumentException) { return; }
        throw new Exception("Unsafe Tagent configuration accepted.");
    }

    private static void Validation()
    {
        var config = new TagentSettings();
        config.Validate();
        config.Mode = TagentMode.Local;
        config.Model = "test-model";
        foreach (var url in new[] { "http://127.0.0.1:11434/v1", "https://localhost/v1", "http://[::1]:8080/v1" })
        {
            config.Endpoint = url;
            config.Validate();
        }
        foreach (var url in new[] { "http://localhost.example.org/v1", "https://192.168.1.9/v1",
            "https://127.0.0.1@evil.example/v1", "file:///C:/x", "http://localhost/v1?key=x", "http://localhost/#x" })
        {
            config.Endpoint = url;
            Invalid(config);
        }
        config.Mode = TagentMode.Online;
        config.Endpoint = "https://provider.example/v1";
        Invalid(config);
        config.KeyVariable = "invalid env";
        Invalid(config);
        config.KeyVariable = KeyName;
        config.Validate();
        config.Endpoint = "https://provider.example/v1/chat/completions/";
        Invalid(config);
        config.Endpoint = "http://provider.example/v1";
        Invalid(config);
        config.Mode = TagentMode.Gguf;
        config.ServerPath = @"\\remote\share\llama-server.exe";
        Invalid(config);
    }

    private static void Providers()
    {
        var json = new JavaScriptSerializer();
        foreach (var provider in new[] { TagentProvider.DeepSeek, TagentProvider.Qwen, TagentProvider.Kimi,
            TagentProvider.Glm, TagentProvider.OpenAI })
        {
            var config = new TagentSettings { Mode = TagentMode.Online, Provider = provider,
                Endpoint = provider.Endpoint, Model = provider.Model, KeyVariable = KeyName };
            config.Validate();
            config.Endpoint = "https://wrong.example/v1";
            Invalid(config);
            foreach (bool high in new[] { false, true })
            {
                var body = new Dictionary<string, object>();
                provider.SetReasoning(body, provider.Model, high);
                string actual = json.Serialize(body);
                if (provider == TagentProvider.Qwen)
                    Check(actual == json.Serialize(new { enable_thinking = high }), "Qwen thinking");
                else if (provider == TagentProvider.DeepSeek)
                    Check(actual == (high ? json.Serialize(new { thinking = new { type = "enabled" }, reasoning_effort = "high" }) :
                        json.Serialize(new { thinking = new { type = "disabled" } })), "DeepSeek thinking");
                else if (!high && provider == TagentProvider.OpenAI)
                    Check(body.Count == 0, "OpenAI standard");
                else Check(actual == json.Serialize(new { reasoning_effort = high ? "high" : "low" }), "effort");
            }
        }
    }

    private static void Send(Stream stream, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        stream.Write(bytes, 0, bytes.Length);
    }

    internal static string Request(Stream stream, string route, string key)
    {
        string headers = "";
        while (!headers.EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            int value = stream.ReadByte();
            Check(value >= 0 && headers.Length < 4096, "incomplete headers");
            headers += (char)value;
        }
        Check(headers.StartsWith(route + " HTTP/1.1"), "route");
        if (key == null) return "";
        Check(headers.Contains("Authorization: Bearer " + key + "\r\n"), "bearer");
        if (headers.Contains("100-continue")) Send(stream, "HTTP/1.1 100 Continue\r\n\r\n");
        int size = Int32.Parse(Regex.Match(headers, @"Content-Length: (\d+)", RegexOptions.IgnoreCase).Groups[1].Value);
        Check(size >= 0 && size <= 256 * 1024, "request length");
        var body = new byte[size];
        for (int i = 0; i < size; )
        {
            int count = stream.Read(body, i, size - i);
            Check(count > 0, "incomplete body");
            i += count;
        }
        string text = Encoding.UTF8.GetString(body);
        Check(!text.Contains(key), "bearer in request body");
        return text;
    }

    internal static void Reply(Stream stream, string status, string body)
    {
        Send(stream, "HTTP/1.1 " + status + "\r\nContent-Type: application/json\r\nConnection: close\r\nContent-Length: " +
            Encoding.UTF8.GetByteCount(body) + "\r\n\r\n" + body);
    }

    private static string Answer(string text)
    {
        return "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"" + text + "\"}}]}";
    }

    private static void Api()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        string address = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
        using (var deadline = new CancellationTokenSource(15000))
        using (var stop = new CancellationTokenSource())
        {
            var fixture = Task.Run(delegate
            {
                for (int i = 0; i < 7; i++)
                using (var client = listener.AcceptTcpClient())
                using (var stream = client.GetStream())
                {
                    string text = Request(stream, "POST /v1/chat/completions", TestKey);
                    Check(!text.Contains("tools") && text.Contains("\"stream\":false") &&
                        text.Contains("\"role\":\"system\"") && text.Contains("\"role\":\"user\"") && text.Contains("项目"), "payload");
                    Check(text.Contains("test-model") && (i == 1 ? text.Contains("\"reasoning_effort\":\"high\"") :
                        !text.Contains("reasoning_effort")), "reasoning opt-in");
                    switch (i)
                    {
                        case 0: case 1: Reply(stream, "200 OK", Answer("已完成")); break;
                        case 2: Reply(stream, "307 Temporary Redirect\r\nLocation: " + address + "/forbidden", ""); break;
                        case 3: Reply(stream, "401 Unauthorized", TestKey); break;
                        case 4: Reply(stream, "200 OK", "{\"choices\":[]}"); break;
                        case 5: Send(stream, "HTTP/1.1 200 OK\r\nContent-Length: 300000\r\n\r\n"); break;
                        case 6:
                            Send(stream, "HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\n{");
                            stop.CancelAfter(100);
                            stream.ReadTimeout = 5000;
                            try { stream.ReadByte(); } catch (IOException) { }
                            break;
                    }
                }
            });
            try
            {
                var config = new TagentSettings { Mode = TagentMode.Local, Model = "test-model",
                    Endpoint = address + "/v1/", KeyVariable = KeyName, HighReasoning = true };
                using (var model = new TagentModel(config))
                {
                    config.Model = "changed";
                    for (int i = 0; i < 6; i++)
                    {
                        try
                        {
                            string answer = model.Complete("system", "项目", i == 1, deadline.Token);
                            Check(i < 2 && answer == "已完成", "unexpected response");
                        }
                        catch (InvalidOperationException ex)
                        {
                            Check(i >= 2 && !ex.Message.Contains(TestKey) && ex.InnerException == null, "unsafe error");
                        }
                    }
                    stop.CancelAfter(5000);
                    var elapsed = Stopwatch.StartNew();
                    try { model.Complete("system", "项目", false, stop.Token); throw new Exception("Expected cancellation"); }
                    catch (OperationCanceledException) { Check(elapsed.ElapsedMilliseconds < 3500, "cancel stalled body"); }
                }
                Check(fixture.Wait(6000), "HTTP fixture stalled");
            }
            finally { listener.Stop(); }
        }
    }

    // The test executable doubles as a local llama.cpp stand-in. Exercise the
    // actual argument quoting, environment, authentication and job lifetime.
    public static bool Fixture(string[] args)
    {
        if (args.Length != 10 || args[0] != "--host") return false;
        Check(args[1] == "127.0.0.1" && args[2] == "--port" && args[4] == "--alias" && args[5] == "thixis-gguf" &&
            args[6] == "--api-key" && args[7].Length == 64 && args[8] == "--model" && File.Exists(args[9]) &&
            Environment.GetEnvironmentVariable(KeyName) == null, "GGUF launch");
        var listener = new TcpListener(IPAddress.Loopback, Int32.Parse(args[3]));
        listener.Start();
        for (int i = 0; i < 5; i++)
        using (var client = listener.AcceptTcpClient())
        using (var stream = client.GetStream())
        {
            if (i == 2 || i == 4)
            {
                Check(Request(stream, "POST /v1/chat/completions", args[7]).Contains(args[5]), "GGUF alias");
                Reply(stream, "200 OK", Answer(Process.GetCurrentProcess().Id.ToString()));
            }
            else
            {
                Request(stream, "GET /health", null);
                Reply(stream, i == 0 ? "503 Loading" : "200 OK", "{}");
            }
        }
        Thread.Sleep(15000);
        return true;
    }

    private static void Gguf()
    {
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "Tagent " + Guid.NewGuid().ToString("N"))).FullName;
        var settings = new TagentSettings { Mode = TagentMode.Gguf, ServerPath = Path.Combine(folder, "llama-server.exe"),
            WeightsPath = Path.Combine(folder, "测试 权重.gguf") };
        try
        {
            File.Copy(typeof(TagentModelTests).Assembly.Location, settings.ServerPath);
            File.WriteAllText(settings.WeightsPath, "GGUF");
            using (var deadline = new CancellationTokenSource(12000))
            using (var model = new TagentModel(settings))
            {
                string id = model.Complete("system", "项目", false, deadline.Token);
                using (var child = Process.GetProcessById(Int32.Parse(id)))
                {
                    Check(model.Complete("system", "项目", false, deadline.Token) == id, "server reuse");
                    model.Dispose();
                    Check(child.WaitForExit(3000), "server not stopped on dispose");
                }
            }
        }
        finally
        {
            File.Delete(settings.ServerPath);
            File.Delete(settings.WeightsPath);
            Directory.Delete(folder);
        }
    }

    public static void Run()
    {
        string previous = Environment.GetEnvironmentVariable(KeyName);
        Environment.SetEnvironmentVariable(KeyName, TestKey);
        try { Validation(); Providers(); Api(); Gguf(); }
        finally { Environment.SetEnvironmentVariable(KeyName, previous); }
        Console.WriteLine("Passed Tagent provider, loopback and GGUF lifecycle checks.");
    }

#if TAGENT_STANDALONE
    public static int Main(string[] args)
    {
        try { if (!Fixture(args)) Run(); return 0; }
        catch (Exception ex) { Console.WriteLine(ex.GetType().Name + " " + ex.Message); Console.WriteLine(ex.StackTrace); return 1; }
    }
#endif
}
