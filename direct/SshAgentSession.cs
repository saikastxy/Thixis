using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace LanDesktop.Controller
{
    // Controller-side delegation of a Thixis terminal or public-key SSH login.
    // No password, identity file, SSH options or target are supplied by MCP.
    internal sealed class SshAgentSession : IDisposable
    {
        private sealed class Job
        {
            private const int Limit = 512 * 1024;
            public readonly string Id = Guid.NewGuid().ToString("N");
            private readonly StringBuilder stdout = new StringBuilder(), stderr = new StringBuilder();
            private readonly object sync = new object();
            private Process process;
            private bool cancelled, truncated;
            private int? exitCode;
            private string failure;
            public bool Finished { get { lock (sync) return exitCode.HasValue || failure != null; } }

            private async Task Drain(StreamReader reader, StringBuilder log)
            {
                var buffer = new char[4096];
                int length;
                while ((length = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) != 0)
                    lock (sync)
                    {
                        int keep = Math.Min(length, Limit - log.Length);
                        log.Append(buffer, 0, keep);
                        if (keep != length) truncated = true;
                    }
            }

            public void Run(ProcessStartInfo start, string pairing, string command, string identity, string hostPin)
            {
                try
                {
                    start.UseShellExecute = false;
                    start.CreateNoWindow = true;
                    start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
                    start.StandardOutputEncoding = start.StandardErrorEncoding = Encoding.UTF8;
                    using (var running = new Process { StartInfo = start })
                    {
                        lock (sync)
                        {
                            if (cancelled) throw new IOException("终端授权已撤销。");
                            if (!running.Start()) throw new IOException("无法启动 SSH。");
                            process = running;
                        }
                        var output = Drain(running.StandardOutput, stdout);
                        var error = Drain(running.StandardError, stderr);
                        try
                        {
                            if (pairing != null)
                            {
                                byte[] input = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(
                                    new { Code = pairing, Command = command, Identity = identity, HostPin = hostPin }));
                                try { running.StandardInput.BaseStream.Write(input, 0, input.Length); }
                                finally { Array.Clear(input, 0, input.Length); }
                            }
                        }
                        finally { running.StandardInput.Close(); }
                        running.WaitForExit();
                        Task.WaitAll(output, error);
                        lock (sync) { process = null; exitCode = running.ExitCode; Monitor.PulseAll(sync); }
                    }
                }
                catch (Exception ex)
                {
                    lock (sync) { process = null; failure = ex.GetBaseException().Message; Monitor.PulseAll(sync); }
                }
            }

            public void Cancel()
            {
                lock (sync)
                {
                    cancelled = true;
                    if (process != null)
                        try { if (!process.HasExited) process.Kill(); }
                        catch (InvalidOperationException) { }
                        catch (System.ComponentModel.Win32Exception) { }
                    Monitor.PulseAll(sync);
                }
            }

            public string Hostname(bool direct, out string pin)
            {
                lock (sync)
                {
                    string name = stdout.ToString().Trim();
                    pin = null;
                    if (direct && exitCode == 0)
                    {
                        int end = name.IndexOf('\n');
                        if (end < 0) throw new IOException("终端未返回主机指纹，请更新两端程序。");
                        pin = name.Substring(0, end).TrimEnd('\r');
                        if (!System.Text.RegularExpressions.Regex.IsMatch(pin, @"\ASHA256:[A-Za-z0-9+/]{43}\z"))
                            throw new IOException("被控端主机指纹无效。");
                        name = name.Substring(end + 1).Trim();
                    }
                    if (cancelled || exitCode != 0 || name.Length == 0 || name.Length > 255 || truncated)
                    {
                        string detail = failure ?? stderr.ToString().Trim();
                        throw new IOException("终端验证失败。" +
                            detail.Substring(0, Math.Min(180, detail.Length)));
                    }
                    foreach (char c in name)
                        if (Char.IsControl(c) || Char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)
                            throw new IOException("SSH 未返回有效主机名。");
                    return name;
                }
            }

            public Output Read(int outOffset, int errOffset, int wait)
            {
                lock (sync)
                {
                    if (outOffset < 0 || outOffset > stdout.Length || errOffset < 0 || errOffset > stderr.Length)
                        throw new ArgumentException("日志偏移量超出已保留的范围。");
                    if (!Finished && !cancelled && wait > 0) Monitor.Wait(sync, wait);
                    if (cancelled) throw new IOException("终端授权已撤销。");
                    if (failure != null) throw new IOException(failure);
                    int outCount = Math.Min(65536, stdout.Length - outOffset);
                    int errCount = Math.Min(65536, stderr.Length - errOffset);
                    return new Output {
                        task_id = Id, status = Finished ? "exited" : "running", exit_code = exitCode,
                        stdout = stdout.ToString(outOffset, outCount), stderr = stderr.ToString(errOffset, errCount),
                        stdout_offset = outOffset + outCount, stderr_offset = errOffset + errCount,
                        more = outOffset + outCount < stdout.Length || errOffset + errCount < stderr.Length,
                        truncated = truncated
                    };
                }
            }
        }

        private sealed class Output
        {
            public string task_id, status, stdout, stderr;
            public int? exit_code;
            public int stdout_offset, stderr_offset;
            public bool more, truncated;
        }

        private readonly object gate = new object();
        private readonly List<Job> jobs = new List<Job>();
        private readonly string address, user;
        private string pairing, identity, hostPin;
        private readonly Func<string, ProcessStartInfo> start;
        private readonly Job probe = new Job();
        private Job windowJob;
        private DesktopPipeServer pipe;
        private SessionInfo info;
        private bool closed;

        public SshAgentSession(string address, string user, Func<string, ProcessStartInfo> start, string pairing = null)
        {
            this.address = address;
            this.user = user;
            this.start = start;
            this.pairing = pairing;
            // null = system SSH, empty = standalone device approval, nonempty = paired helper.
            if (pairing == String.Empty)
            {
                var seed = new byte[32];
                try
                {
                    using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create()) rng.GetBytes(seed);
                    identity = Convert.ToBase64String(seed);
                }
                finally { Array.Clear(seed, 0, seed.Length); }
            }
        }

        public string VerifyAndPublish()
        {
            string secret = pairing, seed = identity;
            Task verification = Task.Run(() => probe.Run(start("hostname"), secret, "hostname", seed, null));
            if (!verification.Wait(seed == null ? 15000 : 90000)) { probe.Cancel(); throw new IOException("终端验证超时。"); }
            string pin;
            string host = probe.Hostname(seed != null, out pin);
            lock (gate)
            {
                if (closed) throw new IOException("终端授权已撤销。");
                hostPin = pin;
                info = new SessionInfo(address, host, "terminal", account: user, builtin: pairing != null);
                pipe = new DesktopPipeServer(Call);
                pipe.Start();
                return info.Summary;
            }
        }

        private static int Offset(Dictionary<string, object> args, string key)
        {
            object value;
            if (!args.TryGetValue(key, out value)) return 0;
            if (!(value is int)) throw new ArgumentException("日志偏移量必须是整数。");
            return (int)value;
        }

        private Job StartJob(string command, bool fromWindow)
        {
            lock (gate)
            {
                if (closed || pipe == null) throw new IOException("终端未授权或已关闭。");
                if (String.IsNullOrWhiteSpace(command) || command.Length > 8192 || command.IndexOf('\0') != -1)
                    throw new ArgumentException("请提供不超过 8192 个字符的终端命令。");
                if (fromWindow && windowJob != null) throw new InvalidOperationException("当前标签已有命令在运行。");
                int active = windowJob != null && !windowJob.Finished ? 1 : 0;
                if (active + jobs.FindAll(j => !j.Finished).Count >= 4)
                    throw new InvalidOperationException("已有 4 个终端任务在运行。");
                ProcessStartInfo launch;
                try { launch = start(command); }
                catch (Exception ex) { throw new IOException(ex.Message, ex); }
                var job = new Job();
                if (fromWindow) windowJob = job;
                else
                {
                    if (jobs.Count >= 12) jobs.RemoveAt(jobs.FindIndex(j => j.Finished));
                    jobs.Add(job);
                }
                string secret = pairing, seed = identity, pin = hostPin;
                Task.Run(() => job.Run(launch, secret, command, seed, pin));
                return job;
            }
        }

        // A command typed in a tab shares the connection budget but is never
        // added to the task IDs or retained output available to MCP clients.
        public async Task<int> RunInWindow(string command, Action<string> append)
        {
            var job = StartJob(command, true);
            int o = 0, e = 0;
            try
            {
                while (true)
                {
                    var page = await Task.Run(() => job.Read(o, e, 250));
                    o = page.stdout_offset;
                    e = page.stderr_offset;
                    if (page.stdout.Length != 0) append(page.stdout);
                    if (page.stderr.Length != 0) append(page.stderr);
                    if (page.more || !page.exit_code.HasValue) continue;
                    if (page.truncated) append("\r\n输出超过保留上限，后续内容已截断。");
                    return page.exit_code.Value;
                }
            }
            finally
            {
                lock (gate)
                {
                    if (!job.Finished) job.Cancel();
                    windowJob = null;
                }
            }
        }

        private object Call(string name, Dictionary<string, object> args)
        {
            Job job;
            lock (gate)
            {
                if (closed) throw new IOException("终端授权已撤销。");
                if (name == "desktop_info") return info.Describe();
                object value;
                if (name == "terminal_run")
                {
                    string command = args.TryGetValue("command", out value) ? value as string : null;
                    if (args.Count != 1) throw new ArgumentException("无法识别的任务参数。");
                    job = StartJob(command, false);
                }
                else if (name == "terminal_output")
                {
                    foreach (var key in args.Keys)
                        if (key != "task_id" && key != "stdout_offset" && key != "stderr_offset")
                            throw new ArgumentException("无法识别的任务参数。");
                    string id = args.TryGetValue("task_id", out value) ? value as string : null;
                    job = jobs.Find(j => j.Id == id);
                    if (job == null) throw new ArgumentException("当前 SSH 会话中找不到这个任务。");
                }
                else throw new InvalidOperationException("此连接仅提供已授权的 SSH 终端。");
            }
            var result = job.Read(Offset(args, "stdout_offset"), Offset(args, "stderr_offset"),
                name == "terminal_run" ? 1800 : 250);
            return new { structuredContent = result, content = new[] {
                new { type = "text", text = new JavaScriptSerializer().Serialize(result) } } };
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (closed) return;
                closed = true;
                pairing = identity = hostPin = null;
                if (pipe != null) pipe.Dispose();
                if (info != null) info.Dispose();
                probe.Cancel();
                if (windowJob != null) windowJob.Cancel();
                foreach (var job in jobs) job.Cancel();
                jobs.Clear();
            }
        }
    }
}
