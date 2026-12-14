using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace LanDesktop.Controller
{
    // One local pipe name per approved viewer. A reconnect always gets a new ID.
    internal static class DesktopPipe
    {
        internal const int RequestLimit = JsonPacket.RequestLimit;
        internal const int ResponseLimit = 12 * 1024 * 1024; // An 8 MiB JPEG carried in base64.
        internal const int TimeoutMs = 10000;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        internal static readonly SecurityIdentifier User = CurrentUser();
        internal static readonly uint SessionNumber = CurrentSession();
#if THIXIS_CHECKS
        // The build's MCP clients must never enumerate the user's live sessions.
        internal static readonly string Prefix = ViewerPrefix() + "Checks.";
#else
        internal static readonly string Prefix = ViewerPrefix();
#endif

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint session);

        private static SecurityIdentifier CurrentUser()
        {
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent()) return identity.User;
        }

        private static uint CurrentSession()
        {
            using (Process process = Process.GetCurrentProcess()) return (uint)process.SessionId;
        }

        private static string ViewerPrefix()
        {
            // Keep the name short even inside Windows' application-specific pipe namespace.
            using (SHA256 hash = SHA256.Create())
            {
                byte[] digest = hash.ComputeHash(Utf8.GetBytes(User.Value));
                return "LanDesktop." + BitConverter.ToString(digest, 0, 8).Replace("-", "") + "." +
                    SessionNumber.ToString(CultureInfo.InvariantCulture) + ".";
            }
        }

        private static bool ValidId(string value)
        {
            Guid guid;
            return value != null && value.Length == 32 && Guid.TryParseExact(value, "N", out guid);
        }

        public static string[] Sessions()
        {
            var ids = new List<string>();
            foreach (string path in Directory.GetFiles(@"\\.\pipe\", Prefix + "*"))
            {
                string name = Path.GetFileName(path);
                if (!name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) continue;
                string id = name.Substring(Prefix.Length);
                if (ValidId(id)) ids.Add(id);
            }
            ids.Sort(StringComparer.Ordinal);
            return ids.ToArray();
        }

        public static object Call(string session, string name, Dictionary<string, object> arguments)
        {
            if (!ValidId(session)) throw new ArgumentException("桌面会话 ID 无效。");
            using (var pipe = new NamedPipeClientStream(".", Prefix + session,
                PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification, HandleInheritability.None))
            {
                try
                {
                    pipe.Connect(750);
                    using (var timeout = new Timer(delegate { pipe.Dispose(); }, null, TimeoutMs, Timeout.Infinite))
                    {
                        uint serverSession;
                        if (!GetNamedPipeServerSessionId(pipe.SafePipeHandle, out serverSession) ||
                            serverSession != SessionNumber || !User.Equals(pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier))))
                            throw new IOException("无法核验该桌面会话所属的控制端用户。");
                        JsonPacket.Write(pipe, new { name = name, arguments = arguments }, RequestLimit);
                        return JsonPacket.Read(pipe, ResponseLimit);
                    }
                }
                catch (TimeoutException ex) { throw new IOException("桌面会话已关闭或暂时繁忙。", ex); }
                catch (ObjectDisposedException ex) { throw new IOException("桌面会话调用超时。", ex); }
                catch (UnauthorizedAccessException ex) { throw new IOException("当前用户无法访问此桌面会话。", ex); }
                catch (SecurityException ex) { throw new IOException("当前用户无法访问此桌面会话。", ex); }
                catch (Win32Exception ex) { throw new IOException("无法打开桌面会话通道。", ex); }
                catch (InvalidDataException ex) { throw new IOException("桌面 MCP 返回了无效的消息。", ex); }
            }
        }
    }

    internal sealed class DesktopPipeServer : IDisposable
    {
        private const int MaxCalls = 8;
        private readonly Func<string, Dictionary<string, object>, object> handler;
        private readonly string pipeName = DesktopPipe.Prefix + Guid.NewGuid().ToString("N");
        private readonly object gate = new object();
        private readonly HashSet<NamedPipeServerStream> pipes = new HashSet<NamedPipeServerStream>();
        private bool started, closed;

        public DesktopPipeServer(Func<string, Dictionary<string, object>, object> handler)
        {
            this.handler = handler;
        }

        // Called under gate. Keep a listener available while earlier clients read a frame.
        private NamedPipeServerStream NewListener()
        {
            var security = new PipeSecurity();
            security.SetOwner(DesktopPipe.User);
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            security.AddAccessRule(new PipeAccessRule(DesktopPipe.User, PipeAccessRights.FullControl, AccessControlType.Allow));
            var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 65536, security);
            pipes.Add(pipe);
            return pipe;
        }

        public void Start()
        {
            lock (gate)
            {
                if (closed) throw new ObjectDisposedException("DesktopPipeServer");
                if (started) throw new InvalidOperationException("桌面 MCP 通道已经开启。");
                NamedPipeServerStream listener = NewListener();
                try { listener.BeginWaitForConnection(Accept, listener); }
                catch { Release(listener); throw; }
                started = true;
            }
        }

        private void Accept(IAsyncResult result)
        {
            var client = (NamedPipeServerStream)result.AsyncState;
            try
            {
                client.EndWaitForConnection(result);
                lock (gate)
                {
                    if (closed) return;
                    NamedPipeServerStream listener = NewListener();
                    try { listener.BeginWaitForConnection(Accept, listener); }
                    catch { Release(listener); throw; }
                    if (pipes.Count > MaxCalls + 1) return;
                }
                using (var timeout = new Timer(delegate { client.Dispose(); }, null, DesktopPipe.TimeoutMs, Timeout.Infinite))
                {
                    uint clientSession;
                    if (!DesktopPipe.GetNamedPipeClientSessionId(client.SafePipeHandle, out clientSession) ||
                        clientSession != DesktopPipe.SessionNumber) return;
                    var request = JsonPacket.Read(client, DesktopPipe.RequestLimit);
                    object name, args;
                    if (request.Count != 2 || !request.TryGetValue("name", out name) || !(name is string) ||
                        !request.TryGetValue("arguments", out args) || !(args is Dictionary<string, object>))
                        return;
                    object response;
                    try { response = handler((string)name, (Dictionary<string, object>)args); }
                    catch (Exception ex)
                    {
                        if (!(ex is ArgumentException || ex is InvalidOperationException || ex is IOException ||
                            ex is InvalidDataException || ex is UnauthorizedAccessException || ex is SecurityException ||
                            ex is NotSupportedException)) throw;
                        response = new { isError = true, content = new[] { new { type = "text", text = ex.Message } } };
                    }
                    JsonPacket.Write(client, response, DesktopPipe.ResponseLimit);
                }
            }
            catch (Exception ex)
            {
                // A malformed local request, shutdown or broken client only drops this connection.
                if (ex is OutOfMemoryException || ex is AccessViolationException) throw;
                Debug.WriteLine("Desktop MCP connection closed: " + ex.GetType().Name);
            }
            finally { Release(client); }
        }

        private void Release(NamedPipeServerStream pipe)
        {
            lock (gate) pipes.Remove(pipe);
            pipe.Dispose();
        }

        public void Dispose()
        {
            NamedPipeServerStream[] open;
            lock (gate)
            {
                if (closed) return;
                closed = true;
                open = new NamedPipeServerStream[pipes.Count];
                pipes.CopyTo(open);
                pipes.Clear();
            }
            foreach (NamedPipeServerStream pipe in open) pipe.Dispose();
        }
    }
}
