using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace LanDesktop.Direct
{
    // Match the open handle to the literal path, including its parent directories.
    // A link under the exchange folder must not expose an unrelated file.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct AgentFileVersion
    {
        private FileAttributes attributes;
        private long created, accessed, written;
        private uint volume, sizeHigh, sizeLow, links, indexHigh, indexLow;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out AgentFileVersion info);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint size, uint flags);

        public long Length { get { return ((long)sizeHigh << 32) | sizeLow; } }
        public DateTime Modified { get { return DateTime.FromFileTimeUtc(written); } }

        public static AgentFileVersion Read(FileStream file)
        {
            return Inspect(file.SafeFileHandle, file.Name, false);
        }

        internal static AgentFileVersion Inspect(SafeFileHandle handle, string name, bool directory)
        {
            AgentFileVersion version;
            var path = new StringBuilder(name.Length + 5);
            uint count = GetFinalPathNameByHandle(handle, path, (uint)path.Capacity, 0);
            if (count == 0 || count >= path.Capacity ||
                !String.Equals(path.ToString(), @"\\?\" + name, StringComparison.OrdinalIgnoreCase) ||
                !GetFileInformationByHandle(handle, out version) || (!directory && version.links != 1) ||
                (version.attributes & FileAttributes.ReparsePoint) != 0 ||
                ((version.attributes & FileAttributes.Directory) != 0) != directory)
                throw new IOException("请使用本机普通文件，不支持链接、目录联接或路径别名。");
            return version;
        }

        internal bool Hidden { get { return (attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0; } }

        internal bool SameEntry(AgentFileVersion other)
        {
            return volume == other.volume && indexHigh == other.indexHigh && indexLow == other.indexLow &&
                created == other.created;
        }

        public static AgentFileVersion Read(string path)
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                return Read(file);
        }

        public bool Matches(AgentFileVersion other)
        {
            return SameEntry(other) && written == other.written && Length == other.Length;
        }
    }

    internal sealed class OverwriteRequest
    {
        public readonly string Target, Summary;
        public readonly long ExistingBytes, NewBytes;
        public readonly DateTime Modified;
        public readonly Guid Challenge = Guid.NewGuid();
        public readonly bool OnViewer;
        private readonly AgentFileVersion original;
        private readonly Stopwatch elapsed = Stopwatch.StartNew();
        public const int TimeoutSeconds = 120;
        public int SecondsLeft { get { return Math.Max(0, TimeoutSeconds - (int)elapsed.Elapsed.TotalSeconds); } }

        public OverwriteRequest(string target, long newBytes, string summary, bool onViewer = false)
        {
            original = AgentFileVersion.Read(target);
            Target = target;
            Summary = summary;
            ExistingBytes = original.Length;
            Modified = original.Modified;
            NewBytes = newBytes;
            OnViewer = onViewer;
        }

        // Metadata for the controller's prompt. Never open a local path supplied by the peer.
        public OverwriteRequest(Guid challenge, string remote, long length, DateTime modified, long newBytes, string summary)
        {
            Challenge = challenge;
            Target = remote;
            ExistingBytes = length;
            Modified = modified;
            NewBytes = newBytes;
            Summary = summary;
            OnViewer = true;
        }

        public void CheckUnchanged()
        {
            if (!original.Matches(AgentFileVersion.Read(Target)))
                throw new IOException("目标文件已更改，请重新传输并确认。");
        }
    }

    // Only an approved viewer initiates these requests. The host can resolve a path
    // under its own exchange directory, but never supplies a path on the viewer.
    internal sealed partial class FileTransfer
    {
        internal static readonly string HostAgentRoot = Environment.GetEnvironmentVariable("LANDESKTOP_AGENT_ROOT") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "LanDesktop");
        public readonly bool AgentClient;
        public readonly bool AgentV2;
        private readonly bool trustedController;
        private const string HashError = "SHA-256 校验失败，未保存新文件，原目标保持不变。";
        private readonly string agentRoot;
        private const int MaxPathBytes = 4096;
        private enum AgentFailure : byte { None, Busy, InvalidPath, Missing, NeedSummary, Denied, IO, Kept, Timeout, Changed }
        private const int MaxSummary = 500;
        private OverwriteRequest overwrite, remoteOverwrite;
        private Timer overwriteTimeout;

        public OverwriteRequest PendingOverwrite
        {
            get { lock (gate) return remoteOverwrite ??
                (destination == null && overwrite != null && !overwrite.OnViewer ? overwrite : null); }
        }

        private sealed class AgentJob
        {
            public FileOffer File;
            public readonly string Local, Remote, Summary;
            public readonly bool Upload;
            public readonly Stopwatch Idle = Stopwatch.StartNew();
            public long Bytes;
            public string Error;
            public bool Finished, Waiting;

            public AgentJob(FileOffer file, string local, string remote, bool upload, string summary)
            {
                File = file;
                Local = local;
                Remote = remote;
                Upload = upload;
                Summary = summary;
            }
        }

        private AgentJob upload, download;
        // Keep receipts separate from the human-readable history, which the UI can clear.
        private readonly Queue<AgentJob> receipts = new Queue<AgentJob>();

        private static string CheckPath(string path, bool absolute)
        {
            if (String.IsNullOrWhiteSpace(path) || Utf8.GetByteCount(path) > MaxPathBytes)
                throw new ArgumentException("请填写文件路径。");
            path = path.Replace('/', '\\');
            if (absolute && (path.Length < 4 || path[1] != ':' || path[2] != '\\' ||
                !((path[0] >= 'A' && path[0] <= 'Z') || (path[0] >= 'a' && path[0] <= 'z'))))
                throw new ArgumentException("本机文件须使用带盘符的绝对路径。");
            foreach (string part in path.Substring(absolute ? 3 : 0).Split('\\'))
                ValidateName(part); // Also rejects empty components, . and .., devices and ADS.
            return path;
        }

        private static void CheckDisk(string path)
        {
            DriveType type = new DriveInfo(path.Substring(0, 3)).DriveType;
            if (type != DriveType.Fixed && type != DriveType.Removable)
                throw new ArgumentException("请选择本机磁盘上的文件。");
        }

        private static void CheckItem(string path, bool directory)
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                ((attributes & FileAttributes.Directory) != 0) != directory)
                throw new ArgumentException("请选择普通文件和目录，不支持链接或联接点。");
        }

        private string HostPath(string relative, bool receiving)
        {
            relative = CheckPath(relative, false);
            string root = CheckPath(agentRoot.TrimEnd('\\', '/'), true);
            CheckDisk(root);
            string path = root.Substring(0, 3);
            foreach (string part in root.Substring(3).Split('\\'))
            {
                path = Path.Combine(path, part);
                if (receiving && !Directory.Exists(path)) Directory.CreateDirectory(path);
                CheckItem(path, true);
            }
            string[] parts = relative.Split('\\');
            for (int i = 0; i < parts.Length - 1; i++)
            {
                path = Path.Combine(path, parts[i]);
                CheckItem(path, true);
            }
            path = Path.Combine(path, parts[parts.Length - 1]);
            if (!receiving) CheckItem(path, false);
            return path;
        }

        private static string CheckSummary(string value)
        {
            string summary = (value ?? "").Trim();
            if (summary.Length > MaxSummary)
                throw new ArgumentException("Agent 更新说明最多 500 个字符。");
            foreach (char c in summary)
                if ((Char.IsControl(c) && c != '\n' && c != '\r') ||
                    Char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)
                    throw new ArgumentException("Agent 更新说明含有控制字符。");
            Utf8.GetByteCount(summary);
            return summary;
        }

        private static string Hex(byte[] digest)
        {
            return BitConverter.ToString(digest).Replace("-", "").ToLowerInvariant();
        }

        private static string CheckDigest(string value)
        {
            if (value.Length != 64 || !System.Text.RegularExpressions.Regex.IsMatch(value, @"\A[0-9a-fA-F]{64}\z"))
                throw new ArgumentException("expected_sha256 必须是 64 位十六进制 SHA-256 摘要。");
            return value.ToLowerInvariant();
        }

        public Guid StartAgentFile(bool sending, string local, string remote, string summary,
            bool verify = false, string expected = null)
        {
            if (!AgentClient) throw new InvalidOperationException("对端不支持自动收发，请更新两端程序并重新连接。");
            if (expected != null) { expected = CheckDigest(expected); verify = true; }
            if (verify && !AgentV2) throw new InvalidOperationException("对端不支持 SHA-256 校验，请更新被控端后重新连接。");
            summary = CheckSummary(summary);
            remote = CheckPath(remote, false);
            local = CheckPath(local, true);
            CheckDisk(local);
            if (sending) CheckItem(local, false);
            else
            {
                CheckItem(Path.GetDirectoryName(local), true);
                if (Directory.Exists(local)) throw new IOException("本机目标是目录，请指定文件名。");
            }
            lock (gate)
            {
                if (disposed) throw new InvalidOperationException("文件传输会话已结束。");
                if (sending)
                {
                    BeginSend(local, AgentV2 ? Kind.UploadV2 : Kind.AgentUpload, remotePath: remote,
                        summary: summary, verify: verify, expected: expected);
                    upload = new AgentJob(outgoing, local, remote, true, summary);
                    return outgoing.WireId;
                }
                if (incoming != null || download != null) throw new InvalidOperationException("已有文件正在接收或等待接收。");
                var request = new FileOffer(Path.GetFileName(remote), 0) { Verify = verify, Digest = expected };
                download = new AgentJob(request, local, remote, false, summary);
                Enqueue(verify ? Kind.DownloadVerified : Kind.AgentDownload, request, remote);
                return request.WireId;
            }
        }

        private void ReceiveAgentFile(FileOffer offer, string target, string summary, bool onViewer = false)
        {
            if (!File.Exists(target))
            {
                BeginReceive(offer, target, true);
                return;
            }
            CheckItem(target, false);
            if (summary.Length == 0) throw new ArgumentException(Reason(AgentFailure.NeedSummary));
            var request = new OverwriteRequest(target, offer.Length, summary, onViewer);
            incoming = offer;
            savePath = target;
            received = 0;
            overwrite = request;
            overwriteTimeout = new Timer(delegate { ResolveOverwrite(request, false, true); }, null,
                OverwriteRequest.TimeoutSeconds * 1000, Timeout.Infinite);
            if (AgentClient) download.Waiting = true;
            else if (onViewer) Enqueue(Kind.ConfirmOnViewer, offer, prompt: request);
            else Enqueue(Kind.AgentConfirm, offer);
        }

        private static void WritePrompt(BinaryWriter writer, Record record)
        {
            writer.Write(record.Prompt.Challenge.ToByteArray());
            if (record.Type != Kind.ConfirmOnViewer) return;
            writer.Write(record.Prompt.ExistingBytes);
            writer.Write(record.Prompt.Modified.ToFileTimeUtc());
        }

        private void ReadPrompt(BinaryReader reader, Kind kind, Guid id)
        {
            if (!trustedController || (kind == Kind.ConfirmOnViewer ? !AgentClient || !AgentV2 : agentRoot == null))
                throw new InvalidDataException("此会话不允许控制端代为确认覆盖。");
            Guid challenge = new Guid(Exact(reader, 16));
            long bytes = kind == Kind.ConfirmOnViewer ? reader.ReadInt64() : 0;
            long modified = kind == Kind.ConfirmOnViewer ? reader.ReadInt64() : 0;
            lock (gate)
            {
                if (disposed) return;
                if (kind == Kind.ConfirmOnViewer)
                {
                    if (upload == null || upload.File.WireId != id || upload.Waiting || accepted) return;
                    if (bytes < 0 || upload.Summary.Length == 0) throw new InvalidDataException("无效的覆盖请求。");
                    remoteOverwrite = new OverwriteRequest(challenge, upload.Remote, bytes,
                        DateTime.FromFileTimeUtc(modified), upload.File.Length, upload.Summary);
                    upload.Waiting = true;
                    upload.Idle.Restart();
                }
                else if (overwrite != null && overwrite.OnViewer && incoming.WireId == id && overwrite.Challenge == challenge)
                    ResolveOverwrite(overwrite, kind == Kind.ViewerReplace);
            }
        }

        private void ClearOverwrite()
        {
            if (overwriteTimeout != null) overwriteTimeout.Dispose();
            overwriteTimeout = null;
            overwrite = null;
        }

        // Bind the decision to this specific dialog and (for delegated uploads) challenge.
        public void ResolveOverwrite(OverwriteRequest request, bool replace, bool timeout = false)
        {
            lock (gate)
            {
                if (disposed || request == null) return;
                if (replace && canStartTransfer != null && !canStartTransfer()) replace = false;
                if (request == remoteOverwrite)
                {
                    remoteOverwrite = null;
                    Enqueue(replace && request.SecondsLeft > 0 ? Kind.ViewerReplace : Kind.ViewerKeep,
                        upload.File, prompt: request);
                    return;
                }
                if (request != overwrite || destination != null) return;
                timeout = timeout || request.SecondsLeft == 0;
                AgentFailure failure = timeout ? AgentFailure.Timeout : AgentFailure.Kept;
                if (replace && !timeout)
                {
                    try
                    {
                        request.CheckUnchanged();
                        BeginReceive(incoming, request.Target, true);
                        overwriteTimeout.Dispose();
                        overwriteTimeout = null;
                        if (download != null) { download.Waiting = false; download.Idle.Restart(); }
                        return;
                    }
                    catch (Exception ex)
                    {
                        if (!PathError(ex)) throw;
                        failure = AgentFailure.Changed;
                    }
                }
                if (AgentClient) Enqueue(Kind.Decline, incoming);
                else Enqueue(Kind.AgentError, incoming, failure: failure);
                ClearIncoming(Reason(failure));
            }
        }

        private void FinishAgent(ref AgentJob active, string error)
        {
            active.Error = error;
            active.Finished = true;
            if (error == null) active.Bytes = active.File.Length;
            receipts.Enqueue(active);
            if (receipts.Count > 100) receipts.Dequeue();
            active = null;
            Monitor.PulseAll(gate);
        }

        // Return a receipt immediately for small files. A bounded wait keeps every
        // pipe call below its timeout even if the transfer takes many minutes.
        public object AgentStatus(Guid id, int waitMs)
        {
            lock (gate)
            {
                AgentJob job = upload != null && upload.File.WireId == id ? upload :
                    download != null && download.File.WireId == id ? download : null;
                if (job == null)
                    foreach (AgentJob done in receipts)
                        if (done.File.WireId == id) { job = done; break; }
                if (job == null) throw new ArgumentException("此会话中找不到该传输编号。");
                Stopwatch wait = Stopwatch.StartNew();
                while (!job.Finished)
                {
                    int remaining = waitMs - (int)wait.ElapsedMilliseconds;
                    if (remaining <= 0) break;
                    Monitor.Wait(gate, remaining);
                }
                if (!job.Finished)
                {
                    long progress = job.Upload ? sent : (incoming == job.File ? received : 0);
                    if (job.Bytes != progress) { job.Bytes = progress; job.Idle.Restart(); }
                    else if (job.Idle.Elapsed >= TimeSpan.FromSeconds(job.Waiting ? OverwriteRequest.TimeoutSeconds + 10 : 60))
                    {
                        if (job.Upload)
                        {
                            if (!awaitingReceipt) Enqueue(Kind.SenderCancelled, outgoing);
                            ClearOutgoing("传输超时，未收到保存确认。");
                        }
                        else
                        {
                            Enqueue(Kind.ReceiverCancelled, job.File);
                            if (incoming == job.File) ClearIncoming("接收文件超时。");
                            else FinishAgent(ref download, "请求文件超时。");
                        }
                    }
                }
                if (job.Error != null) throw new IOException(job.Error);
                return new { transfer_id = id.ToString("N"), status = job.Finished ? "saved" :
                        job.Waiting ? "awaiting_confirmation" : "in_progress",
                    direction = job.Upload ? "upload" : "download", local_path = job.Local, remote_path = job.Remote,
                    confirmation_on = !job.Waiting ? null : job.Upload && !(trustedController && AgentV2) ? "host" : "controller",
                    sha256 = job.Finished ? job.File.Digest : null, verified = job.Finished && job.File.Verify,
                    bytes = job.Bytes, total_bytes = !job.Upload && !job.Finished && incoming != job.File ?
                        (long?)null : job.File.Length };
            }
        }

        private static void WriteAgentRecord(BinaryWriter writer, Record record)
        {
            bool sending = record.Type == Kind.AgentUpload || record.Type == Kind.UploadV2;
            if (record.Type == Kind.UploadV2) writer.Write(record.File.Verify);
            if (sending || record.Type == Kind.AgentReady) writer.Write(record.File.Length);
            if (sending || record.Type == Kind.AgentDownload || record.Type == Kind.DownloadVerified)
            {
                byte[] path = Utf8.GetBytes(record.Path);
                writer.Write((ushort)path.Length);
                writer.Write(path);
                if (sending)
                {
                    byte[] summary = Utf8.GetBytes(record.Summary);
                    writer.Write((ushort)summary.Length);
                    writer.Write(summary);
                }
            }
            if (record.Type == Kind.AgentError) writer.Write((byte)record.Failure);
        }

        private void ReadAgentRecord(BinaryReader reader, Kind kind, Guid id)
        {
            bool sending = kind == Kind.AgentUpload || kind == Kind.UploadV2;
            bool request = sending || kind == Kind.AgentDownload || kind == Kind.DownloadVerified;
            if (request ? agentRoot == null : !AgentClient)
                throw new InvalidDataException("此端不接受该自动传输消息。");
            bool verify = kind == Kind.DownloadVerified || (kind == Kind.UploadV2 && reader.ReadBoolean());
            long length = sending || kind == Kind.AgentReady ? reader.ReadInt64() : 0;
            if (length < 0) throw new InvalidDataException("文件长度无效。");
            string path = null, summary = "";
            if (request)
            {
                int size = reader.ReadUInt16();
                if (size < 1 || size > MaxPathBytes) throw new InvalidDataException("文件路径长度无效。");
                path = Utf8.GetString(Exact(reader, size));
                if (sending)
                {
                    int bytes = reader.ReadUInt16();
                    if (bytes > MaxSummary * 4) throw new InvalidDataException("更新说明过长。");
                    summary = Utf8.GetString(Exact(reader, bytes));
                }
            }
            AgentFailure error = kind == Kind.AgentError ? (AgentFailure)reader.ReadByte() : AgentFailure.None;
            lock (gate)
            {
                if (disposed) return;
                if (control.Count >= 64) throw new InvalidDataException("文件传输消息过于频繁。");
                if (request) HandleRequest(kind, id, length, path, summary, verify);
                else if (kind == Kind.AgentConfirm)
                {
                    if (upload != null && upload.File.WireId == id && !accepted && !upload.Waiting)
                    {
                        upload.Waiting = true;
                        upload.Idle.Restart();
                    }
                }
                else if (kind == Kind.AgentError)
                {
                    if (upload != null && upload.File.WireId == id && !accepted) ClearOutgoing(Reason(error));
                    else if (download != null && download.File.WireId == id && incoming != download.File)
                        FinishAgent(ref download, Reason(error));
                }
                else if (download != null && download.File.WireId == id && incoming != download.File)
                {
                    // A normal offer, even one with the same wire ID, can never select this destination.
                    try
                    {
                        if (incoming != null) throw new IOException("已有文件正在接收或等待接收。");
                        var offer = new FileOffer(download.File.Name, length, id)
                            { Verify = download.File.Verify, Digest = download.File.Digest };
                        ReceiveAgentFile(offer, download.Local, download.Summary);
                        download.File = offer;
                    }
                    catch (Exception ex)
                    {
                        if (!PathError(ex)) throw;
                        Enqueue(Kind.ReceiverCancelled, download.File);
                        FinishAgent(ref download, ex.Message);
                    }
                }
            }
        }

        private static bool PathError(Exception ex)
        {
            return FileError(ex) || ex is ArgumentException || ex is InvalidDataException || ex is NotSupportedException;
        }

        private void HandleRequest(Kind kind, Guid id, long length, string path, string summary, bool verify)
        {
            bool receiving = kind == Kind.AgentUpload || kind == Kind.UploadV2;
            AgentFailure failure;
            try
            {
                if (canStartTransfer != null && !canStartTransfer()) failure = AgentFailure.Denied;
                else if (receiving ? incoming != null : outgoing != null) failure = AgentFailure.Busy;
                else
                {
                    string target = HostPath(path, receiving);
                    summary = CheckSummary(summary);
                    if (receiving && File.Exists(target) && summary.Length == 0) failure = AgentFailure.NeedSummary;
                    else
                    {
                        if (receiving) ReceiveAgentFile(new FileOffer(Path.GetFileName(target), length, id) { Verify = verify },
                            target, summary, trustedController && kind == Kind.UploadV2);
                        else BeginSend(target, Kind.AgentReady, id, verify: verify);
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                if (!PathError(ex)) throw;
                if (ex is FileNotFoundException || ex is DirectoryNotFoundException) failure = AgentFailure.Missing;
                else if (ex is UnauthorizedAccessException || ex is System.Security.SecurityException) failure = AgentFailure.Denied;
                else if (ex is IOException) failure = AgentFailure.IO;
                else failure = AgentFailure.InvalidPath;
            }
            Enqueue(Kind.AgentError, new FileOffer("", 0, id), failure: failure);
        }

        private static string Reason(AgentFailure failure)
        {
            switch (failure)
            {
                case AgentFailure.Busy: return "被控端已有同方向文件传输，请稍后重试。";
                case AgentFailure.InvalidPath: return "被控端路径无效，请使用传输目录内的普通文件。";
                case AgentFailure.Missing: return "被控端文件或目录不存在。";
                case AgentFailure.NeedSummary: return "目标已存在，请提供 summary（命令行 --summary）说明新版本的改动与覆盖原因。";
                case AgentFailure.Kept: return "接收方选择保留原文件，未覆盖。";
                case AgentFailure.Timeout: return "覆盖确认已超时，已保留原文件。";
                case AgentFailure.Changed: return "目标已更改或无法写入，已中止覆盖。";
                case AgentFailure.Denied: return "被控端无权访问该文件或目录。";
                default: return "被控端无法打开文件，请检查路径、占用情况和磁盘空间。";
            }
        }
    }
}
