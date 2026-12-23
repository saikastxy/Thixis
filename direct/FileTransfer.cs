using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace LanDesktop.Direct
{
    internal sealed class FileOffer
    {
        // A receive action is bound to this local ID, even if a peer reuses a wire ID.
        public readonly Guid Id = Guid.NewGuid();
        internal readonly Guid WireId;
        public readonly string Name;
        public readonly long Length;
        internal bool Verify;
        internal string Digest;

        public FileOffer(string name, long length, Guid? wireId = null)
        {
            WireId = wireId ?? Id;
            Name = name;
            Length = length;
        }
    }

    internal sealed class FileTransferEntry
    {
        public readonly FileOffer File;
        public readonly bool Outgoing, Finished, CanCancel;
        public readonly bool Saved;
        public readonly string Status, LocalPath;

        public FileTransferEntry(FileOffer file, bool outgoing, string status, string path,
            bool finished, bool canCancel, bool saved = false)
        {
            File = file;
            Outgoing = outgoing;
            Status = status;
            LocalPath = path;
            Finished = finished;
            Saved = saved;
            CanCancel = canCancel;
        }
    }

    // One reader (the desktop session), one background file writer and one offer per direction.
    // Integers are little-endian. Every file record carries the originating offer's 16-byte ID.
    internal sealed partial class FileTransfer : IDisposable
    {
        private enum Kind : byte
        {
            Offer = 0x80, Accept, Decline, Data, End, Saved, SenderCancelled, ReceiverCancelled,
            AgentUpload, AgentDownload, AgentReady, AgentError, AgentConfirm,
            UploadV2, DownloadVerified, EndVerified, SavedVerified, HashMismatch,
            ConfirmOnViewer, ViewerReplace, ViewerKeep
        }

        private sealed class Record
        {
            public readonly Kind Type;
            public readonly FileOffer File;
            public readonly int Count;
            public readonly string Path, Summary;
            public readonly AgentFailure Failure;
            public readonly OverwriteRequest Prompt;

            public Record(Kind type, FileOffer file, int count = 0, string path = null,
                AgentFailure failure = AgentFailure.None, string summary = null, OverwriteRequest prompt = null)
            {
                Type = type;
                File = file;
                Count = count;
                Path = path;
                Summary = summary;
                Failure = failure;
                Prompt = prompt;
            }
        }

        internal const int ChunkSize = 64 * 1024;
        private const int DataHeader = 1 + 16 + 4;
        private const int MaxNameBytes = 255 * 4;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly object gate = new object();
        private readonly Stream transport;
        private readonly object writeGate;
        private readonly Action<Stream> beforePacket;
        private readonly Func<bool> canStartTransfer;
        private readonly Action<Exception> onTransportError;
        private readonly Queue<Record> control = new Queue<Record>();
        private readonly byte[] sendBuffer = new byte[DataHeader + ChunkSize], receiveBuffer = new byte[ChunkSize];
        private bool disposed;

        private FileOffer outgoing, incoming;
        private FileStream source, destination;
        private volatile FileStream checking;
        private SHA256 senderHash;
        private bool accepted, awaitingReceipt;
        private long sent, received;
        private string sourcePath, tempPath, savePath;
        private string lastSend = "", lastReceive = "";
        private readonly List<FileTransferEntry> history = new List<FileTransferEntry>();

        public FileTransfer(Stream stream, object writeGate, Action<Exception> onTransportError,
            bool agentClient = false, string agentRoot = null, Action<Stream> beforePacket = null,
            bool agentV2 = false, bool trustedController = false, Func<bool> canStartTransfer = null)
        {
            if (stream == null || writeGate == null || onTransportError == null)
                throw new ArgumentNullException();
            if (agentClient && agentRoot != null) throw new ArgumentException("文件传输角色冲突。");
            AgentClient = agentClient;
            AgentV2 = agentV2;
            this.trustedController = trustedController;
            this.canStartTransfer = canStartTransfer;
            this.agentRoot = agentRoot;
            transport = stream;
            this.writeGate = writeGate;
            this.beforePacket = beforePacket;
            this.onTransportError = onTransportError;
            new Thread(WriteLoop) { IsBackground = true, Name = "LanDesktop file transfer" }.Start();
        }

        public static bool IsPacket(int tag)
        {
            return tag >= (int)Kind.Offer && tag <= (int)Kind.ViewerKeep;
        }

        public bool CanSend { get { lock (gate) return !disposed && outgoing == null; } }
        public bool CanCancelSend { get { lock (gate) return outgoing != null && !awaitingReceipt; } }
        public bool CanCancelReceive { get { lock (gate) return destination != null || overwrite != null; } }
        public FileOffer IncomingOffer { get { lock (gate) return destination == null && overwrite == null ? incoming : null; } }

        public string SendStatus
        {
            get
            {
                lock (gate)
                {
                    return outgoing == null ? lastSend : OutgoingState() + " " + outgoing.Name;
                }
            }
        }

        public string ReceiveStatus
        {
            get
            {
                lock (gate)
                {
                    return incoming == null ? lastReceive : IncomingState() + " " + incoming.Name;
                }
            }
        }

        private string OutgoingState()
        {
            if (upload != null && upload.Waiting) return "等待对方确认覆盖";
            if (awaitingReceipt) return "等待对方保存";
            return accepted ? Progress("正在发送", outgoing, sent) : "等待对方接收";
        }

        private string IncomingState()
        {
            if (checking != null) return "正在校验 SHA-256";
            if (destination == null && overwrite != null) return "等待确认覆盖";
            return destination == null ? "待接收" : Progress("正在接收", incoming, received);
        }

        public FileTransferEntry[] Entries()
        {
            lock (gate)
            {
                var rows = new List<FileTransferEntry>(history.Count + 2);
                if (incoming != null) rows.Add(new FileTransferEntry(incoming, false, IncomingState(), savePath, false, true));
                if (outgoing != null) rows.Add(new FileTransferEntry(outgoing, true, OutgoingState(), sourcePath, false, !awaitingReceipt));
                rows.AddRange(history);
                return rows.ToArray();
            }
        }

        public void ClearHistory() { lock (gate) history.Clear(); }

        private void Remember(FileOffer file, bool sending, string status, string path, bool saved)
        {
            history.Insert(0, new FileTransferEntry(file, sending, status, path, true, false, saved));
            if (history.Count > 100) history.RemoveAt(history.Count - 1);
        }

        private static string Progress(string action, FileOffer file, long done)
        {
            int percent = file.Length == 0 ? 100 : (int)(100.0 * done / file.Length);
            return action + " " + percent + "%";
        }

        internal static void ValidateName(string name)
        {
            if (String.IsNullOrWhiteSpace(name) || name.Length > 255 ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                name.EndsWith(".", StringComparison.Ordinal) || name.EndsWith(" ", StringComparison.Ordinal))
                throw new InvalidDataException("文件名无效。");
            foreach (char c in name)
                if (Char.IsControl(c) || (c >= '\u202a' && c <= '\u202e') ||
                    (c >= '\u2066' && c <= '\u2069') || c == '\u061c' || c == '\u200e' || c == '\u200f')
                    throw new InvalidDataException("文件名含有控制字符。");
            string device = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (device == "CON" || device == "AUX" || device == "NUL" || device == "PRN" ||
                device == "CONIN$" || device == "CONOUT$" || device == "CLOCK$" ||
                (device.Length == 4 && (device.StartsWith("COM", StringComparison.Ordinal) ||
                    device.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".IndexOf(device[3]) >= 0))
                throw new InvalidDataException("不能使用设备名称作为文件名。");
            Utf8.GetByteCount(name);
        }

        public void Send(string localFile)
        {
            if (canStartTransfer != null && !canStartTransfer()) throw new IOException("请通过最后加入的控制端传输文件。");
            lock (gate) BeginSend(localFile, Kind.Offer);
        }

        private void BeginSend(string localFile, Kind kind, Guid? wireId = null, string remotePath = null,
            string summary = null, bool verify = false, string expected = null)
        {
            if (disposed) throw new InvalidOperationException("文件传输会话已结束。");
            if (outgoing != null) throw new InvalidOperationException("已有文件正在发送。");
            string name = Path.GetFileName(localFile);
            ValidateName(name);
            FileStream opened = File.OpenRead(localFile);
            try
            {
                if (kind != Kind.Offer) AgentFileVersion.Read(opened);
                if (verify && expected == null) senderHash = SHA256.Create();
                outgoing = new FileOffer(name, opened.Length, wireId) { Verify = verify, Digest = expected };
            }
            catch { opened.Dispose(); throw; }
            source = opened;
            sourcePath = opened.Name;
            sent = 0;
            accepted = awaitingReceipt = false;
            Enqueue(kind, outgoing, remotePath, summary: summary);
        }

        public void Accept(Guid offerId, string newLocalDestination)
        {
            if (canStartTransfer != null && !canStartTransfer()) throw new IOException("请通过最后加入的控制端传输文件。");
            lock (gate)
            {
                if (incoming == null || incoming.Id != offerId || destination != null || overwrite != null) return;
                BeginReceive(incoming, newLocalDestination);
            }
        }

        private void BeginReceive(FileOffer offer, string newLocalDestination, bool agent = false)
        {
            string target = Path.GetFullPath(newLocalDestination);
            ValidateName(Path.GetFileName(target));
            if (overwrite == null && (File.Exists(target) || Directory.Exists(target)))
                throw new IOException("目标已存在，请选择其他文件名。");
            string temp = Path.Combine(Path.GetDirectoryName(target), ".landesktop-" +
                Guid.NewGuid().ToString("N") + ".part");
            destination = new FileStream(temp, FileMode.CreateNew, offer.Verify ? FileAccess.ReadWrite : FileAccess.Write, FileShare.None);
            if (agent)
            {
                try { AgentFileVersion.Read(destination); }
                catch
                {
                    destination.Dispose();
                    destination = null;
                    File.Delete(temp);
                    throw;
                }
            }
            incoming = offer;
            tempPath = temp;
            savePath = target;
            received = 0;
            Enqueue(Kind.Accept, incoming);
        }

        public void Decline(Guid offerId)
        {
            lock (gate)
            {
                if (incoming == null || incoming.Id != offerId || destination != null || overwrite != null) return;
                Enqueue(Kind.Decline, incoming);
                ClearIncoming("已拒收");
            }
        }

        public void CancelSend(Guid? id = null)
        {
            lock (gate)
            {
                if (outgoing == null || (id.HasValue && outgoing.Id != id.Value) || awaitingReceipt) return;
                Enqueue(Kind.SenderCancelled, outgoing);
                ClearOutgoing("已取消发送");
            }
        }

        public void CancelReceive(Guid? id = null)
        {
            lock (gate)
            {
                if ((destination == null && overwrite == null) || (id.HasValue && incoming.Id != id.Value)) return;
                Enqueue(Kind.ReceiverCancelled, incoming);
                ClearIncoming("已取消接收");
            }
        }

        private void Enqueue(Kind kind, FileOffer file, string path = null, AgentFailure failure = AgentFailure.None,
            string summary = null, OverwriteRequest prompt = null)
        {
            control.Enqueue(new Record(kind, file, path: path, failure: failure, summary: summary, prompt: prompt));
            Monitor.PulseAll(gate);
        }

        private static bool FileError(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException;
        }

        private void ClearOutgoing(string status, bool saved = false)
        {
            remoteOverwrite = null;
            if (senderHash != null) { senderHash.Dispose(); senderHash = null; }
            if (upload != null && upload.File == outgoing) FinishAgent(ref upload, saved ? null : status);
            Remember(outgoing, true, status, sourcePath, saved);
            lastSend = status + " " + outgoing.Name;
            if (source != null) source.Dispose();
            source = null;
            sourcePath = null;
            outgoing = null;
            accepted = awaitingReceipt = false;
        }

        private void ClearIncoming(string status, bool saved = false)
        {
            ClearOverwrite();
            if (download != null && download.File == incoming) FinishAgent(ref download, saved ? null : status);
            Remember(incoming, false, status, savePath, saved);
            lastReceive = status + " " + (savePath ?? incoming.Name);
            if (checking != null)
            {
                // A cancelled verifier owns its handle and unique .part file.
                // Never dispose the stream from underneath a concurrent read.
                checking = destination = null;
                tempPath = null;
            }
            try { if (destination != null) destination.Dispose(); }
            catch (Exception ex) { if (!FileError(ex)) throw; }
            destination = null;
            try { if (tempPath != null) File.Delete(tempPath); }
            catch (Exception ex) { if (!FileError(ex)) throw; }
            incoming = null;
            tempPath = savePath = null;
        }

        // Called with gate held. Socket writes are always outside this lock.
        private Record NextRecord()
        {
            while (!disposed)
            {
                if (control.Count != 0) return control.Dequeue();
                if (source == null || !accepted || awaitingReceipt)
                {
                    Monitor.Wait(gate);
                    continue;
                }
                try
                {
                    if (sent == outgoing.Length)
                    {
                        awaitingReceipt = true;
                        source.Dispose();
                        source = null;
                        if (senderHash != null)
                        {
                            senderHash.TransformFinalBlock(new byte[0], 0, 0);
                            outgoing.Digest = Hex(senderHash.Hash);
                        }
                        return new Record(outgoing.Verify ? Kind.EndVerified : Kind.End, outgoing);
                    }
                    int count = source.Read(sendBuffer, DataHeader, (int)Math.Min(ChunkSize, outgoing.Length - sent));
                    if (count == 0) throw new EndOfStreamException("源文件长度已改变。");
                    if (senderHash != null) senderHash.TransformBlock(sendBuffer, DataHeader, count, null, 0);
                    sent += count;
                    return new Record(Kind.Data, outgoing, count);
                }
                catch (Exception ex)
                {
                    if (!FileError(ex)) throw;
                    Enqueue(Kind.SenderCancelled, outgoing);
                    ClearOutgoing("读取文件失败。" + ex.Message);
                }
            }
            return null;
        }

        private void WriteLoop()
        {
            try
            {
                using (MemoryStream packet = new MemoryStream(sendBuffer, true))
                using (BinaryWriter writer = new BinaryWriter(packet, Utf8, true))
                {
                    while (true)
                    {
                        Record record;
                        lock (gate) record = NextRecord();
                        if (record == null) return;
                        packet.Position = 0;
                        writer.Write((byte)record.Type);
                        writer.Write(record.File.WireId.ToByteArray());
                        if (record.Type == Kind.Offer)
                        {
                            byte[] name = Utf8.GetBytes(record.File.Name);
                            writer.Write(record.File.Length);
                            writer.Write((ushort)name.Length);
                            writer.Write(name);
                        }
                        else if (record.Type == Kind.Data) writer.Write(record.Count);
                        else if (record.Type == Kind.EndVerified || record.Type == Kind.SavedVerified)
                            writer.Write(Utf8.GetBytes(record.File.Digest));
                        else if (record.Type >= Kind.ConfirmOnViewer) WritePrompt(writer, record);
                        else if (record.Type >= Kind.AgentUpload) WriteAgentRecord(writer, record);
                        // File bytes were read directly into the space after the header.
                        int length = (int)packet.Position + record.Count;
                        lock (writeGate)
                        {
                            if (IsDisposed()) return;
                            // Give the viewer a chance to send input between complete file packets.
                            if (beforePacket != null) beforePacket(transport);
                            transport.Write(sendBuffer, 0, length);
                            transport.Flush();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (!IsDisposed())
                {
                    Dispose();
                    onTransportError(ex);
                }
            }
        }

        private bool IsDisposed() { lock (gate) return disposed; }

        private static byte[] Exact(BinaryReader reader, int length)
        {
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length) throw new EndOfStreamException();
            return bytes;
        }

        // Called on the session's only network reader, with the type byte already consumed.
        public void ReadPacket(int tag)
        {
            if (!IsPacket(tag)) throw new InvalidDataException("未知的文件传输消息。");
            Kind kind = (Kind)tag;
            using (BinaryReader reader = new BinaryReader(transport, Utf8, true))
            {
                Guid id = new Guid(Exact(reader, 16));
                if (id == Guid.Empty) throw new InvalidDataException("无效的文件传输编号。");
                if (kind >= Kind.ConfirmOnViewer)
                {
                    ReadPrompt(reader, kind, id);
                    return;
                }
                if (kind >= Kind.AgentUpload && kind < Kind.EndVerified)
                {
                    ReadAgentRecord(reader, kind, id);
                    return;
                }
                FileOffer offer = null;
                string digest = kind == Kind.EndVerified || kind == Kind.SavedVerified ?
                    CheckDigest(Utf8.GetString(Exact(reader, 64))) : null;
                int count = 0;
                if (kind == Kind.Offer)
                {
                    long length = reader.ReadInt64();
                    int size = reader.ReadUInt16();
                    if (length < 0 || size == 0 || size > MaxNameBytes)
                        throw new InvalidDataException("文件传输请求格式错误。");
                    string name = Utf8.GetString(Exact(reader, size));
                    ValidateName(name);
                    offer = new FileOffer(name, length, id);
                }
                else if (kind == Kind.Data)
                {
                    count = reader.ReadInt32();
                    if (count < 1 || count > ChunkSize) throw new InvalidDataException("文件数据块大小无效。");
                    int position = 0;
                    while (position < count)
                    {
                        int read = reader.Read(receiveBuffer, position, count - position);
                        if (read == 0) throw new EndOfStreamException();
                        position += read;
                    }
                }
                lock (gate)
                {
                    if (disposed) return;
                    if (control.Count >= 64) throw new InvalidDataException("文件传输消息过于频繁。");
                    Handle(kind, id, offer, count, digest);
                }
            }
        }

        private void Handle(Kind kind, Guid id, FileOffer offer, int count, string digest)
        {
            if (kind == Kind.Offer)
            {
                if (canStartTransfer != null && !canStartTransfer()) { Enqueue(Kind.Decline, offer); return; }
                if (incoming != null) throw new InvalidDataException("同一发送方向已有文件传输。");
                incoming = offer;
                return;
            }
            // Each response belongs only to its original direction, even if both UUIDs match.
            if (kind == Kind.Accept || kind == Kind.Decline || kind == Kind.Saved || kind == Kind.ReceiverCancelled ||
                kind == Kind.SavedVerified || kind == Kind.HashMismatch)
            {
                if (outgoing == null || outgoing.WireId != id) return; // Response to a cancelled offer.
                switch (kind)
                {
                    case Kind.Accept:
                        if (accepted) throw new InvalidDataException("重复的接收确认。");
                        accepted = true;
                        if (upload != null) { upload.Waiting = false; upload.Idle.Restart(); }
                        Monitor.PulseAll(gate);
                        break;
                    case Kind.Saved:
                    case Kind.SavedVerified:
                        if (!awaitingReceipt) throw new InvalidDataException("文件保存确认过早。");
                        if (outgoing.Verify != (digest != null) || digest != outgoing.Digest)
                        { ClearOutgoing("接收端 SHA-256 回执与发送端不符，无法确认保存结果。"); break; }
                        ClearOutgoing("对方已保存", true);
                        break;
                    case Kind.HashMismatch: ClearOutgoing(HashError); break;
                    case Kind.Decline: ClearOutgoing("对方已拒收"); break;
                    case Kind.ReceiverCancelled: ClearOutgoing("对方已取消接收或未能保存"); break;
                }
                return;
            }
            if (incoming == null || incoming.WireId != id) return; // A chunk in flight at cancellation.
            if (kind == Kind.SenderCancelled)
            {
                ClearIncoming("对方已取消发送");
                return;
            }
            if (destination == null) throw new InvalidDataException("未经接收确认的文件数据。");
            if (checking != null) throw new InvalidDataException("文件已经结束传输。");
            try
            {
                if (kind == Kind.Data)
                {
                    if (count > incoming.Length - received)
                        throw new IOException("实际数据超过声明的文件大小。");
                    destination.Write(receiveBuffer, 0, count);
                    received += count;
                }
                else if (kind == Kind.End || kind == Kind.EndVerified)
                {
                    if (received != incoming.Length) throw new IOException("文件数据不完整。");
                    if (incoming.Verify != (digest != null)) throw new IOException("文件校验模式不符。");
                    if (incoming.Verify)
                    {
                        FileStream pending = checking = destination;
                        string path = tempPath;
                        if (!ThreadPool.QueueUserWorkItem(delegate { VerifyFile(pending, path, digest); }))
                        {
                            checking = null;
                            throw new IOException("无法启动文件校验。");
                        }
                    }
                    else SaveIncoming();
                }
            }
            catch (Exception ex)
            {
                if (!FileError(ex)) throw;
                Enqueue(Kind.ReceiverCancelled, incoming);
                ClearIncoming("接收文件失败。" + ex.Message);
            }
        }

        // Read the staged file outside the session lock and network reader so
        // keyboard input and opposite-direction traffic continue during hashing.
        private void VerifyFile(FileStream file, string path, string digest)
        {
            string actual = null, error = null;
            try
            {
                file.Flush();
                file.Position = 0;
                using (var sha = SHA256.Create())
                {
                    var buffer = new byte[128 * 1024];
                    int count;
                    while (checking == file && (count = file.Read(buffer, 0, buffer.Length)) != 0)
                        sha.TransformBlock(buffer, 0, count, null, 0);
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    actual = Hex(sha.Hash);
                }
            }
            catch (Exception ex) { error = ex.Message; }
            lock (gate)
            {
                if (checking == file)
                {
                    checking = null;
                    try
                    {
                        if (error != null) throw new IOException(error);
                        if (digest != actual || (incoming.Digest != null && incoming.Digest != actual))
                        {
                            Enqueue(Kind.HashMismatch, incoming);
                            ClearIncoming(HashError);
                            return;
                        }
                        incoming.Digest = actual;
                        SaveIncoming();
                    }
                    catch (Exception ex)
                    {
                        Enqueue(Kind.ReceiverCancelled, incoming);
                        ClearIncoming("文件校验或保存失败。" + ex.Message);
                    }
                    return;
                }
            }
            try { file.Dispose(); }
            catch (IOException) { }
            try { File.Delete(path); }
            catch (Exception ex) { if (!FileError(ex)) throw; }
        }

        private void SaveIncoming()
        {
            destination.Dispose();
            destination = null;
            // Never turn a racing file creation into permission to overwrite.
            if (overwrite == null) File.Move(tempPath, savePath);
            else
            {
                overwrite.CheckUnchanged();
                File.Replace(tempPath, savePath, null);
            }
            tempPath = null;
            Enqueue(incoming.Verify ? Kind.SavedVerified : Kind.Saved, incoming);
            ClearIncoming("已保存", true);
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                control.Clear();
                if (outgoing != null) ClearOutgoing("连接已结束，未收到保存确认。");
                if (incoming != null) ClearIncoming("连接已结束，文件接收已中止。");
                if (download != null) FinishAgent(ref download, "连接已结束，未能请求文件。");
                Monitor.PulseAll(gate);
            }
        }
    }
}
