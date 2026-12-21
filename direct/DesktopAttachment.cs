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
            public string Key { get; private set; }

            public Lease(DesktopAttachment attachment, string key)
            {
                owner = attachment;
                Key = key;
            }

            public void Dispose()
            {
                var current = Interlocked.Exchange(ref owner, null);
                Key = null;
                if (current != null) Task.Run((Action)current.Release);
            }
        }

        private readonly object transition = new object(), gate = new object();
        private readonly Action<byte> send;
        private readonly byte start, stop;
        private readonly string unavailable;
        private TaskCompletionSource<string> pending;
        private string key;
        private int users;
        private bool closed;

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
                lock (gate)
                {
                    if (closed) throw new IOException("桌面连接已结束。");
                    if (key != null)
                    {
                        if (start == DesktopProtocol.StartClipboard) throw new IOException("剪贴板仍在使用或正在关闭，请稍后重试。");
                        users++;
                        return new Lease(this, key);
                    }
                    if (pending != null) throw new IOException("仍在等待被控端响应。");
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
                    if (reply.Task.Result == null) throw new IOException(unavailable);
                    key = reply.Task.Result;
                    users = 1;
                    return new Lease(this, key);
                }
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

        private void Release()
        {
            lock (transition)
            {
                lock (gate)
                {
                    if (closed || --users != 0) return;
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
