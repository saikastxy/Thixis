using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

namespace LanDesktop.Direct
{
    internal enum TagentMode { Off, Local, Online, Gguf }

    // Presets use the vendors' own Chat Completions endpoints. A custom
    // endpoint never inherits another provider's credential variable.
    internal sealed class TagentProvider
    {
        internal static readonly TagentProvider OpenAI = new TagentProvider("OpenAI",
            "https://api.openai.com/v1", "gpt-5-mini", "OPENAI_API_KEY");
        internal static readonly TagentProvider DeepSeek = new TagentProvider("DeepSeek",
            "https://api.deepseek.com", "deepseek-flash", "DEEPSEEK_API_KEY");
        internal static readonly TagentProvider Qwen = new TagentProvider("Qwen · 通义千问（北京）",
            "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-plus", "DASHSCOPE_API_KEY");
        internal static readonly TagentProvider Kimi = new TagentProvider("Kimi · 月之暗面",
            "https://api.moonshot.cn/v1", "kimi-k3.1-pro", "MOONSHOT_API_KEY");
        internal static readonly TagentProvider Glm = new TagentProvider("GLM · 智谱",
            "https://open.bigmodel.cn/api/paas/v4", "glm-5.4", "ZAI_API_KEY");
        internal static readonly TagentProvider Custom = new TagentProvider("自定义接口", "", "", "");

        internal readonly string Name, Endpoint, Model, KeyVariable;

        private TagentProvider(string name, string endpoint, string model, string keyVariable)
        {
            Name = name;
            Endpoint = endpoint;
            Model = model;
            KeyVariable = keyVariable;
        }

        public override string ToString() { return Name; }

        internal void SetReasoning(Dictionary<string, object> body, string model, bool high)
        {
            if (this == Qwen)
            {
                body.Add("enable_thinking", high);
                return;
            }
            if (this == DeepSeek) body.Add("thinking", new { type = high ? "enabled" : "disabled" });
            if (high) body.Add("reasoning_effort", "high");
            else if ((this == Kimi || this == Glm) && model == Model)
                body.Add("reasoning_effort", "low");
        }
    }

    internal sealed class TagentSettings
    {
        public TagentMode Mode;
        public TagentProvider Provider = TagentProvider.Custom;
        public string Endpoint, Model, KeyVariable, ServerPath, WeightsPath;
        public bool HighReasoning;

        public TagentSettings Copy() { return (TagentSettings)MemberwiseClone(); }

        public void Validate()
        {
            if (Mode == TagentMode.Off) return;
            if (Mode == TagentMode.Gguf)
            {
                if (!LocalFile(ServerPath, true) || !LocalFile(WeightsPath, false))
                    throw new ArgumentException("请选择本机固定磁盘上可信的 llama-server.exe 和 .gguf 权重文件。");
                return;
            }
            if (Mode == TagentMode.Online && Provider != TagentProvider.Custom && Endpoint != Provider.Endpoint)
                throw new ArgumentException("接口地址与所选服务商不符。其他地址请选择「自定义接口」。");
            Uri address;
            if ((Mode != TagentMode.Local && Mode != TagentMode.Online) ||
                String.IsNullOrWhiteSpace(Endpoint) || Endpoint.Length > 2048 ||
                Endpoint.IndexOfAny(new[] { '\\', '@', '?', '#', '\n', '\r', '\t' }) >= 0 ||
                !Uri.TryCreate(Endpoint, UriKind.Absolute, out address) ||
                !(address.Scheme == "https" || (Mode == TagentMode.Local && address.Scheme == "http")) ||
                address.Port == 0 || address.Host == "" || address.UserInfo != "")
                throw new ArgumentException("请填写有效的 API 基础地址，不能包含凭据、参数或片段。");
            if (address.AbsolutePath.TrimEnd('/').EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请填写基础地址，去掉末尾的 /chat/completions。");
            IPAddress ip;
            if (Mode == TagentMode.Local && address.Host != "localhost" &&
                (!IPAddress.TryParse(address.DnsSafeHost, out ip) ||
                !(ip.Equals(IPAddress.Loopback) || ip.Equals(IPAddress.IPv6Loopback))))
                throw new ArgumentException("本地模型地址仅允许 127.0.0.1、localhost 或 [::1]。");
            if (String.IsNullOrWhiteSpace(Model) || Model.Length > 256 || Array.Exists(Model.ToCharArray(), Char.IsControl))
                throw new ArgumentException("请填写模型服务中的模型名，最多 256 个字符。");
            ReadKey();
        }

        internal string ReadKey()
        {
            if (Mode == TagentMode.Local && String.IsNullOrEmpty(KeyVariable)) return null;
            if (!Regex.IsMatch(KeyVariable ?? "", @"\A[A-Za-z_][A-Za-z0-9_]{0,127}\z"))
                throw new ArgumentException("请填写保存 API 密钥的环境变量名，例如 OPENAI_API_KEY。");
            string key = Environment.GetEnvironmentVariable(KeyVariable);
            if (String.IsNullOrEmpty(key) || key.Length > 4096 || !Regex.IsMatch(key, @"\A[!-~]+\z"))
                throw new ArgumentException("密钥环境变量未设置或格式无效。请设置后重新打开 Host。");
            return key;
        }

        private static bool LocalFile(string path, bool server)
        {
            try
            {
                if (String.IsNullOrEmpty(path) || !Regex.IsMatch(path, @"\A[A-Za-z]:\\[^:""\r\n]+\z") ||
                    !String.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase) ||
                    !String.Equals(server ? Path.GetFileName(path) : Path.GetExtension(path),
                        server ? "llama-server.exe" : ".gguf", StringComparison.OrdinalIgnoreCase) ||
                    new DriveInfo(path.Substring(0, 3)).DriveType != DriveType.Fixed) return false;
                // Check the ancestors before touching a potentially redirected file.
                string current = path.Substring(0, 3);
                foreach (string part in path.Substring(3).Split('\\'))
                {
                    current = Path.Combine(current, part);
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
                }
                return File.Exists(path);
            }
            catch (ArgumentException) { return false; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (NotSupportedException) { return false; }
        }
    }

    internal interface ITagentModel : IDisposable
    {
        string Complete(string system, string input, bool highReasoning, CancellationToken cancellation);
    }

    // The provider has no tools, file handles or conversation history. The host
    // supplies a separate pair of messages for each project planning revision.
    internal sealed class TagentModel : ITagentModel
    {
        private const int TimeoutMs = 120000, ReasoningTimeoutMs = 180000, MaxBytes = 256 * 1024;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly TagentSettings settings;
        private readonly object gate = new object();
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private readonly HttpClient client = Client(ReasoningTimeoutMs);
        private GgufServer server;
        private bool disposed;

        public TagentModel(TagentSettings settings)
        {
            this.settings = settings.Copy();
        }

        public string Complete(string system, string input, bool highReasoning, CancellationToken cancellation)
        {
            CancellationTokenSource deadline;
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException("TagentModel");
                if (settings.Mode == TagentMode.Off) throw new InvalidOperationException("Tagent 已关闭。");
                deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellation);
            }
            using (deadline)
            {
                deadline.CancelAfter(settings.Mode == TagentMode.Online && highReasoning ? ReasoningTimeoutMs : TimeoutMs);
                try
                {
                    var token = deadline.Token;
                    token.ThrowIfCancellationRequested();
                    // Keep grant rotation and revocation independent of stale
                    // providers, including a removed executable or changed key.
                    settings.Validate();
                    string endpoint, model, key;
                    if (settings.Mode == TagentMode.Gguf)
                    {
                        GgufServer instance;
                        lock (gate)
                        {
                            if (disposed) throw new OperationCanceledException();
                            token.ThrowIfCancellationRequested();
                            if (server == null || server.Exited)
                            {
                                if (server != null) { server.Dispose(); server = null; }
                                server = new GgufServer(settings);
                            }
                            instance = server;
                        }
                        instance.WaitReady(token);
                        endpoint = instance.Address + "/v1";
                        model = GgufServer.Alias;
                        key = instance.Key;
                    }
                    else
                    {
                        endpoint = settings.Endpoint.TrimEnd('/');
                        model = settings.Model;
                        key = settings.ReadKey();
                    }
                    var json = new JavaScriptSerializer { MaxJsonLength = MaxBytes, RecursionLimit = 24 };
                    var body = new Dictionary<string, object> {
                        { "model", model }, { "stream", false },
                        { "messages", new[] { new { role = "system", content = system }, new { role = "user", content = input } } }
                    };
                    var provider = settings.Mode == TagentMode.Online ? settings.Provider : TagentProvider.Custom;
                    provider.SetReasoning(body, model, highReasoning);
                    string payload = json.Serialize(body);
                    if (Utf8.GetByteCount(payload) > MaxBytes) throw new InvalidDataException();
                    using (var request = new HttpRequestMessage(HttpMethod.Post, endpoint + "/chat/completions"))
                    {
                        request.Content = new StringContent(payload, Utf8, "application/json");
                        if (key != null) request.Headers.Add("Authorization", "Bearer " + key);
                        using (var response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                            .GetAwaiter().GetResult())
                        using (token.Register(response.Dispose))
                        {
                            string result = Answer(response, json);
                            token.ThrowIfCancellationRequested();
                            return result;
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (ex is OutOfMemoryException || ex is AccessViolationException) throw;
                    // Never propagate provider body, local path, URL or credentials.
                    cancellation.ThrowIfCancellationRequested();
                    if (deadline.IsCancellationRequested || ex is OperationCanceledException)
                        throw new TimeoutException("Tagent 模型请求已取消或超时。");
                    throw new InvalidOperationException("Tagent 无法获得有效答复。请检查模型、地址、密钥与推理等级支持。");
                }
            }
        }

        private static HttpClient Client(int timeout)
        {
            return new HttpClient(new HttpClientHandler {
                AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
                MaxResponseHeadersLength = 16, SslProtocols = SslProtocols.Tls12
            }) { Timeout = TimeSpan.FromMilliseconds(timeout) };
        }

        private static string Answer(HttpResponseMessage response, JavaScriptSerializer json)
        {
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > MaxBytes)
                throw new InvalidDataException();
            using (var input = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
            using (var data = new MemoryStream())
            {
                var block = new byte[8192];
                int count;
                while ((count = input.Read(block, 0, block.Length)) > 0)
                {
                    if (data.Length + count > MaxBytes) throw new InvalidDataException();
                    data.Write(block, 0, count);
                }
                var result = json.Deserialize<Dictionary<string, object>>(Utf8.GetString(data.ToArray()));
                var choice = (Dictionary<string, object>)((IList)result["choices"])[0];
                object reason;
                if (choice.TryGetValue("finish_reason", out reason) && reason != null && !Object.Equals(reason, "stop"))
                    throw new InvalidDataException();
                var message = (Dictionary<string, object>)choice["message"];
                var answer = message["content"] as string;
                if (String.IsNullOrWhiteSpace(answer) || answer.Length > 16384) throw new InvalidDataException();
                return answer.Trim();
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
            }
            lifetime.Cancel();
            client.Dispose();
            if (server != null) server.Dispose();
            lifetime.Dispose();
        }

        // One local llama.cpp process for the lifetime of the enabled share.
        // The listener uses only loopback and a fresh, process-specific bearer.
        private sealed class GgufServer : IDisposable
        {
            public const string Alias = "thixis-gguf";
            public readonly string Address, Key;
            private readonly Process process;
            private readonly SafeFileHandle job;
            private readonly int port;
            public bool Exited { get { return process.HasExited; } }

            public GgufServer(TagentSettings settings)
            {
                var nonce = new byte[32];
                using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(nonce);
                Key = BitConverter.ToString(nonce).Replace("-", "");
                var listener = new TcpListener(IPAddress.Loopback, 0);
                try { listener.Start(); port = ((IPEndPoint)listener.LocalEndpoint).Port; }
                finally { listener.Stop(); }
                Address = "http://127.0.0.1:" + port;
                var info = new ProcessStartInfo(settings.ServerPath,
                    "--host 127.0.0.1 --port " + port + " --alias " + Alias + " --api-key " + Key +
                    " --model \"" + settings.WeightsPath + "\"") {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(settings.ServerPath)
                };
                // In particular, do not transfer online credentials, model
                // paths, launch arguments or network overrides from the host.
                info.EnvironmentVariables.Clear();
                foreach (string name in new[] { "SystemRoot", "WINDIR", "PATH", "TEMP", "TMP", "LOCALAPPDATA",
                    "USERPROFILE", "ProgramData", "ProgramFiles", "NUMBER_OF_PROCESSORS", "CUDA_PATH" })
                {
                    string value = Environment.GetEnvironmentVariable(name);
                    if (value != null) info.EnvironmentVariables[name] = value;
                }
                job = CreateJobObject(IntPtr.Zero, null);
                try
                {
                    var limits = new JobLimits { LimitFlags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                    if (job.IsInvalid || !SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf(limits)))
                        throw new IOException();
                    process = Process.Start(info);
                    if (!AssignProcessToJobObject(job, process.Handle))
                    {
                        process.Kill();
                        throw new IOException();
                    }
                }
                catch { Dispose(); throw; }
            }

            public void WaitReady(CancellationToken token)
            {
                using (var client = Client(1500))
                while (!Exited)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        using (var response = client.GetAsync(Address + "/health", HttpCompletionOption.ResponseHeadersRead,
                            token).GetAwaiter().GetResult())
                            if (response.StatusCode == HttpStatusCode.OK && OwnsListener() && !Exited) return;
                    }
                    catch (HttpRequestException) { } // socket not bound yet
                    catch (OperationCanceledException) { token.ThrowIfCancellationRequested(); }
                    if (token.WaitHandle.WaitOne(250)) token.ThrowIfCancellationRequested();
                }
                throw new IOException();
            }

            // The OS-chosen port is released before llama.cpp can bind it.
            // A healthy response from an unrelated listener must never be
            // sufficient to receive project content or the local bearer.
            private bool OwnsListener()
            {
                const int ipv4 = 2, ownerPidListeners = 3, insufficientBuffer = 122;
                int size = 0;
                if (GetExtendedTcpTable(null, ref size, false, ipv4, ownerPidListeners, 0) != insufficientBuffer ||
                    size < 4 || size > 4 * 1024 * 1024) return false;
                var table = new byte[size];
                if (GetExtendedTcpTable(table, ref size, false, ipv4, ownerPidListeners, 0) != 0) return false;
                // MIB_TCPTABLE_OWNER_PID has a DWORD count followed by
                // 24-byte rows. Address and port are in network byte order.
                int rows = BitConverter.ToInt32(table, 0);
                for (int offset = 4; rows-- > 0 && offset <= table.Length - 24; offset += 24)
                    if (BitConverter.ToUInt32(table, offset + 4) == 0x0100007f &&
                        (table[offset + 8] << 8 | table[offset + 9]) == port &&
                        BitConverter.ToInt32(table, offset + 20) == process.Id) return true;
                return false;
            }

            [DllImport("iphlpapi.dll")]
            private static extern int GetExtendedTcpTable([Out] byte[] table, ref int size, bool sort,
                int family, int kind, int reserved);

            public void Dispose()
            {
                job.Dispose();
                if (process != null) process.Dispose();
            }

            // JOBOBJECT_EXTENDED_LIMIT_INFORMATION on the x64 Host.
            [StructLayout(LayoutKind.Explicit, Size = 144)]
            private struct JobLimits { [FieldOffset(16)] public uint LimitFlags; }

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
            private static extern SafeFileHandle CreateJobObject(IntPtr security, string name);
            [DllImport("kernel32.dll")]
            private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref JobLimits limits, int size);
            [DllImport("kernel32.dll")]
            private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
        }
    }
}
