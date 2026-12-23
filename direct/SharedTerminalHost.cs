using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LanDesktop.Direct
{
    // One listener per local IPv4 address. Only the small control exchanges
    // use this lock. SSH connections and shell I/O stay in the helper.
    internal sealed class SharedTerminalHost
    {
        private static readonly object Gate = new object();
        private static readonly Dictionary<string, SharedTerminalHost> Hosts =
            new Dictionary<string, SharedTerminalHost>();
        private readonly string address;
        private readonly HashSet<Lease> active = new HashSet<Lease>();
        private Process helper;

        internal sealed class Lease : IDisposable
        {
            internal readonly string Id = Guid.NewGuid().ToString("N");
            private readonly SharedTerminalHost owner;
            private readonly TaskCompletionSource<bool> exited =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            internal Lease(SharedTerminalHost host) { owner = host; }
            // Only an unexpected loss requires a notification to the viewer.
            public Task Exited { get { return exited.Task; } }
            internal void Lost() { exited.TrySetResult(true); }
            public void Dispose() { owner.Release(this); }
        }

        public static Lease Open(string local, string peer, string key)
        {
            return Attach(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "LanTerminal.exe"), local, peer, key);
        }

        private static bool IsAddress(string value)
        {
            IPAddress ip;
            return IPAddress.TryParse(value, out ip) && ip.AddressFamily == AddressFamily.InterNetwork &&
                ip.ToString() == value;
        }

        internal static Lease Attach(string executable, string local, string peer, string key)
        {
            // The control pipe is line-oriented. Never accept extra fields or
            // commands, even if a caller accidentally passes a raw pairing code.
            if (!IsAddress(local) || !IsAddress(peer) || key == null || key.Length != 44)
                throw new ArgumentException("桌面终端授权参数无效。");
            byte[] secret = Convert.FromBase64String(key);
            Array.Clear(secret, 0, secret.Length);
            if (secret.Length != 32) throw new ArgumentException("桌面终端授权长度无效。");

            lock (Gate)
            {
                SharedTerminalHost host;
                if (!Hosts.TryGetValue(local, out host) || host.helper.HasExited)
                {
                    if (host != null) host.Shutdown();
                    host = new SharedTerminalHost(executable, local);
                    Hosts.Add(local, host);
                }
                var lease = new Lease(host);
                string reply;
                try { reply = host.Exchange("ADD " + lease.Id + " " + peer + " " + key); }
                catch { host.Shutdown(); throw; }
                if (reply != "READY " + lease.Id)
                {
                    // An explicit rejection left no new grant. An ambiguous
                    // response could have installed one, so fail closed.
                    if (reply != "ERROR " + lease.Id || host.active.Count == 0) host.Shutdown();
                    throw new IOException("被控端未能授权此终端，请稍后重试。");
                }
                host.active.Add(lease);
                return lease;
            }
        }

        private SharedTerminalHost(string executable, string local)
        {
            address = local;
            helper = Process.Start(new ProcessStartInfo(executable, "host-shared " + local) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            });
            try
            {
                helper.BeginErrorReadLine();
                // Process can raise Exited synchronously inside HasExited or
                // WaitForExit. Do not re-enter a pending control exchange.
                helper.Exited += delegate { ThreadPool.QueueUserWorkItem(delegate { lock (Gate) Shutdown(); }); };
                helper.EnableRaisingEvents = true;
                if (Exchange(null) != "LISTENING")
                    throw new IOException("内置终端启动失败，请检查 TCP 45834 和程序版本。");
            }
            catch { Shutdown(); throw; }
        }

        private string Exchange(string command)
        {
            if (command != null)
            {
                // Send credentials only over the inherited anonymous pipe.
                byte[] line = Encoding.UTF8.GetBytes(command + "\n");
                try
                {
                    Stream pipe = helper.StandardInput.BaseStream;
                    pipe.Write(line, 0, line.Length);
                    pipe.Flush();
                }
                finally { Array.Clear(line, 0, line.Length); }
            }
            Task<string> reply = helper.StandardOutput.ReadLineAsync();
            try
            {
                if (!reply.Wait(5000)) throw new IOException("内置终端响应超时。");
                return reply.Result;
            }
            catch (AggregateException ex) { throw new IOException("内置终端已停止。", ex.GetBaseException()); }
        }

        private void Release(Lease lease)
        {
            lock (Gate)
            {
                if (!active.Remove(lease)) return;
                // EOF revokes every remaining grant and stops the listener.
                if (active.Count == 0) { Shutdown(); return; }
                try
                {
                    if (Exchange("REMOVE " + lease.Id) == "REMOVED " + lease.Id) return;
                }
                catch (IOException) { }
                catch (InvalidOperationException) { }
                // Never keep a listener with an unconfirmed revocation.
                Shutdown();
            }
        }

        private void Shutdown()
        {
            if (helper == null) return;
            Hosts.Remove(address);
            try
            {
                try { helper.StandardInput.Close(); }
                catch (IOException) { }
                if (!helper.WaitForExit(2000))
                {
                    helper.Kill();
                    helper.WaitForExit(2000);
                }
                // The caller owns the stream once StandardOutput is accessed.
                helper.StandardOutput.Close();
            }
            catch (IOException) { }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            finally
            {
                helper.Dispose();
                helper = null;
                foreach (Lease lease in active) lease.Lost();
                active.Clear();
            }
        }
    }
}
