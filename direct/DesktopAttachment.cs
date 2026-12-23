using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LanDesktop.Direct
{
    // One authenticated desktop can lend its terminal to multiple interactive
    // windows and an Agent. Only the last borrower stops the host helper.
    internal sealed class DesktopAttachment
    {
        internal sealed class Lease : IDisposable
        {
            private DesktopAttachment owner;
            private readonly int generation;
            public string Key { get; private set; }
            public bool Active
            {
                get
                {
                    var current = Volatile.Read(ref owner);
                    if (current == null) return false;
                    lock (current.gate) return !current.closed && generation == current.generation && owner != null;
                }
            }

            public Lease(DesktopAttachment attachment, string key)
            {
                owner = attachment;
                generation = attachment.generation;
                Key = key;
            }

            public void Dispose()
            {
                var current = Interlocked.Exchange(ref owner, null);
                Key = null;
                if (current != null) Task.Run(() => current.Release(generation));
            }
        }

        private readonly object transition = new object(), gate = new object();
        private readonly Action<byte> send;
        private readonly byte start, stop;
        private readonly string unavailable;
        private TaskCompletionSource<string> pending;
        private string key;
        private int users, generation;
        private bool closed, viewOnly;

        public DesktopAttachment(bool clipboard, Action<byte> send)
        {
            this.send = send;
            start = clipboard ? DesktopProtocol.StartClipboard : DesktopProtocol.StartAgentTerminal;
            stop = clipboard ? DesktopProtocol.StopClipboard : DesktopProtocol.StopAgentTerminal;
            unavailable = clipboard ? "无法开启剪贴板，请检查 TCP 45835 是否被占用。" :
                "无法开启终端，请检查 TCP 45834，或选择连接已开启的独立终端。";
        }

        // Run on a worker. The reader can complete a pending request even
        // while another window is waiting for the same service to start.
        public Lease Acquire()
        {
            lock (transition)
            {
                var reply = new TaskCompletionSource<string>();
                int requested;
                lock (gate)
                {
                    if (closed) throw new IOException("桌面连接已结束。");
                    if (viewOnly) throw new IOException("仅最后加入的控制端可开启关联服务。");
                    if (key != null)
                    {
                        if (start == DesktopProtocol.StartClipboard) throw new IOException("剪贴板仍在使用或正在关闭，请稍后重试。");
                        users++;
                        return new Lease(this, key);
                    }
                    if (pending != null) throw new IOException("仍在等待被控端响应。");
                    requested = generation;
                    pending = reply;
                }
                send(start);
                if (!reply.Task.Wait(10000))
                {
                    // Keep the old reply slot until its packet arrives, so it
                    // can never be mistaken for a later request's credential.
                    send(stop);
                    throw new IOException("被控端未及时响应。");
                }
                lock (gate)
                {
                    if (closed) throw new IOException("桌面连接已结束。");
                    if (requested != generation) throw new IOException("桌面关联服务已停止，请重新连接。");
                    if (reply.Task.Result == null) throw new IOException(unavailable);
                    key = reply.Task.Result;
                    users = 1;
                    return new Lease(this, key);
                }
            }
        }

        // Called immediately before writing the start packet. A handoff may
        // have cancelled the request while the socket was busy writing a file.
        public bool ShouldStart()
        {
            lock (gate)
            {
                if (pending == null) return false;
                if (!pending.Task.IsCompleted) return true;
                pending = null;
                return false;
            }
        }

        public void Ready(string value)
        {
            lock (gate)
            {
                if (closed) return;
                if (pending == null) throw new InvalidDataException("收到未请求的桌面授权。");
                pending.TrySetResult(value);
                pending = null;
            }
        }

        // An old process may finish after the listener has been replaced.
        private void Invalidate()
        {
            generation++;
            key = null;
            users = 0;
        }

        public bool ServiceEnded()
        {
            lock (gate)
            {
                // TLS orders a previous exit before the next Ready. Do not
                // cancel a replacement still waiting for its own credential.
                if (closed || viewOnly || pending != null) return false;
                bool active = key != null;
                Invalidate();
                return active;
            }
        }

        public void SetControl(bool canControl)
        {
            lock (gate)
            {
                viewOnly = !canControl;
                if (canControl) return;
                Invalidate();
                // Keep the reply slot until the reader consumes any late Ready.
                if (pending != null) pending.TrySetResult(null);
            }
        }

        private void Release(int granted)
        {
            lock (transition)
            {
                lock (gate)
                {
                    if (closed || generation != granted || --users != 0) return;
                    key = null;
                }
                try { send(stop); }
                catch (IOException) { Close(); }
            }
        }

        public void Close()
        {
            lock (gate)
            {
                closed = true;
                key = null;
                if (pending != null) pending.TrySetResult(null);
                pending = null;
            }
        }
    }
}
