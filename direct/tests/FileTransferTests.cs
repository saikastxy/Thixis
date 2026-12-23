using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using LanDesktop.Direct;

internal static class FileTransferTests
{
    private static int checks;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string link, string target, IntPtr security);

    private static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
        checks++;
    }

    private sealed class Pair : IDisposable
    {
        private readonly BlockingCollection<byte[]> toA = new BlockingCollection<byte[]>(),
            toB = new BlockingCollection<byte[]>();
        private readonly Stream wireA, wireB;
        public readonly FileTransfer A, B;
        private volatile Exception writeError;

        public Pair(string agentRoot = null, bool trusted = false, Func<bool> canStartTransfer = null)
        {
            wireA = new ProtocolTests.TestPipe(toA, toB);
            wireB = new ProtocolTests.TestPipe(toB, toA);
            A = new FileTransfer(wireA, new object(), ex => writeError = ex, agentClient: agentRoot != null,
                agentV2: trusted, trustedController: trusted);
            B = new FileTransfer(wireB, new object(), ex => writeError = ex, agentRoot: agentRoot,
                trustedController: trusted, canStartTransfer: canStartTransfer);
        }

        public void ReadA() { A.ReadPacket(DesktopProtocol.ReadTag(wireA)); }
        public void ReadB() { B.ReadPacket(DesktopProtocol.ReadTag(wireB)); }

        public void Until(Func<bool> done)
        {
            Stopwatch timer = Stopwatch.StartNew();
            while (!done())
            {
                if (writeError != null) throw new IOException("File writer failed", writeError);
                if (timer.ElapsedMilliseconds > 5000) throw new TimeoutException("File exchange stalled");
                if (toA.Count != 0) ReadA();
                if (toB.Count != 0) ReadB();
                if (toA.Count == 0 && toB.Count == 0) Thread.Sleep(1);
            }
        }

        public void Dispose()
        {
            A.Dispose();
            B.Dispose();
            wireA.Dispose();
            wireB.Dispose();
            toA.Dispose();
            toB.Dispose();
        }
    }

    private static void Exchange(string dir, string large, byte[] data)
    {
        string empty = Path.Combine(dir, "空 文件.dat"), savedA = Path.Combine(dir, "空副本.dat");
        string savedB = Path.Combine(dir, "收到的数据.bin");
        File.WriteAllBytes(empty, new byte[0]);
        using (Pair p = new Pair())
        {
            p.A.Send(large);
            p.B.Send(empty);
            p.Until(() => p.A.IncomingOffer != null && p.B.IncomingOffer != null);
            FileOffer a = p.A.IncomingOffer, b = p.B.IncomingOffer;
            Check(a.Name == Path.GetFileName(empty) && a.Length == 0, "empty Unicode offer");
            Check(b.Name == Path.GetFileName(large) && b.Length == data.Length, "binary offer metadata");
            p.A.Accept(a.Id, savedA);
            p.B.Accept(b.Id, savedB);
            Check(!File.Exists(savedA) && !File.Exists(savedB), "pending files are private staging files");
            p.Until(() => p.A.CanSend && p.B.CanSend);
            Check(new FileInfo(savedA).Length == 0 && File.ReadAllBytes(savedB).SequenceEqual(data),
                "opposite directions transfer intact binary and empty files");
            Check(p.A.SendStatus.Contains("已保存") && p.B.SendStatus.Contains("已保存"), "both senders get receipts");
            FileTransferEntry[] history = p.B.Entries();
            Check(history.Length == 2 && history.All(row => row.Finished && !row.CanCancel) &&
                history.Single(row => !row.Outgoing).LocalPath == savedB &&
                history.Single(row => row.Outgoing).LocalPath == empty, "history records both local paths and terminal states");
            p.B.ClearHistory();
            Check(p.B.Entries().Length == 0 && File.Exists(savedB), "clearing history preserves saved files");
        }
    }

    private static void Conflict(string dir, string source)
    {
        string target = Path.Combine(dir, "occupied");
        File.WriteAllText(target, "original");
        using (Pair p = new Pair())
        {
            p.A.Send(source);
            p.ReadB();
            Guid declined = p.B.IncomingOffer.Id;
            bool refused = false;
            try { p.B.Accept(declined, target); } catch (IOException) { refused = true; }
            Check(refused && p.B.IncomingOffer.Id == declined, "existing file leaves offer open");
            p.B.Decline(declined);
            p.ReadA();
            Check(p.A.CanSend && p.A.SendStatus.Contains("拒收"), "decline wakes sender");

            p.A.Send(source);
            p.ReadB();
            p.B.Decline(declined);
            Check(p.B.IncomingOffer != null && p.B.IncomingOffer.Id != declined, "stale dialog cannot decline a new offer");
            target = Path.Combine(dir, "created-while-transferring");
            p.B.Accept(p.B.IncomingOffer.Id, target);
            p.B.CancelReceive(declined);
            p.B.ClearHistory();
            Check(p.B.CanCancelReceive && p.B.Entries().Length == 1 && !p.B.Entries()[0].Finished,
                "a stale selected task and clearing history cannot cancel the next receive");
            File.WriteAllText(target, "original");
            p.Until(() => p.A.CanSend);
            Check(File.ReadAllText(target) == "original" && !p.A.SendStatus.Contains("已保存"),
                "file created during transfer survives commit");
            Check(Directory.GetFiles(dir, "*.part").Length == 0, "failed commit cleans up staged copy");
        }
    }

    private static void Interrupted(string dir, string source)
    {
        string target = Path.Combine(dir, "interrupted");
        using (Pair p = new Pair())
        {
            p.A.Send(source);
            p.ReadB();
            p.A.CancelSend();
            p.ReadB();
            Check(p.B.IncomingOffer == null && p.A.CanSend, "withdraw outstanding offer");
            p.A.Send(source);
            p.ReadB();
            p.B.Accept(p.B.IncomingOffer.Id, target);
            p.ReadA(); // Accept
            p.ReadB(); // First data chunk
            p.B.CancelReceive();
            p.ReadA();
            Check(!File.Exists(target) && Directory.GetFiles(dir, "*.part").Length == 0 && p.A.CanSend,
                "cancel partial receive");
            p.A.Send(source);
            p.Until(() => p.B.IncomingOffer != null);
            p.B.Accept(p.B.IncomingOffer.Id, target);
            p.ReadA();
            p.ReadB();
            p.B.Dispose();
            Check(!File.Exists(target) && Directory.GetFiles(dir, "*.part").Length == 0,
                "disconnect during retried transfer cleans partial data");
        }
    }

    private static void Invalid(Action<BinaryWriter> content)
    {
        using (MemoryStream wire = new MemoryStream())
        using (BinaryWriter writer = new BinaryWriter(wire, Encoding.UTF8, true))
        using (FileTransfer files = new FileTransfer(wire, new object(), delegate { }))
        {
            content(writer);
            wire.Position = 0;
            try { files.ReadPacket(DesktopProtocol.ReadTag(wire)); }
            catch (InvalidDataException) { checks++; return; }
            catch (EndOfStreamException) { checks++; return; }
            throw new Exception("Accepted malformed file record");
        }
    }

    private static void ExpectFailure(Action action, string message, string contains = null)
    {
        try { action(); }
        catch (Exception ex)
        {
            if (!(ex is IOException || ex is ArgumentException || ex is InvalidDataException ||
                ex is InvalidOperationException) || (contains != null && !ex.Message.Contains(contains))) throw;
            checks++;
            return;
        }
        throw new Exception(message);
    }

    private static void TrustedExchange(string dir, string source, byte[] data)
    {
        string root = Directory.CreateDirectory(Path.Combine(dir, "trusted")).FullName;
        const string name = "same.bin", reason = "比对文件并更新。";
        string path = Path.Combine(root, name);
        File.WriteAllText(path, "original");
        using (var old = new Pair(root))
            ExpectFailure(() => old.A.StartAgentFile(true, source, name, reason, true), "legacy digest downgrade");
        using (var p = new Pair(root, true))
        {
            ExpectFailure(() => p.A.StartAgentFile(true, source, name, reason, expected: "bad"), "malformed digest");
            Guid first = p.A.StartAgentFile(true, source, name, reason, true);
            p.Until(() => p.A.PendingOverwrite != null);
            var prompt = p.A.PendingOverwrite;
            Check(prompt.OnViewer && prompt.Target == name && prompt.Summary == reason && p.B.PendingOverwrite == null,
                "only the trusted controller sees the upload prompt");
            p.A.ResolveOverwrite(prompt, false);
            p.Until(() => p.A.CanSend);
            ExpectFailure(() => p.A.AgentStatus(first, 0), "declined upload", "保留");
            Guid bad = p.A.StartAgentFile(true, source, name, reason, expected: new string('0', 64));
            p.Until(() => p.A.PendingOverwrite != null);
            p.A.ResolveOverwrite(prompt, true);
            Check(p.A.PendingOverwrite != null, "stale confirmation cannot approve the next upload");
            p.A.ResolveOverwrite(p.A.PendingOverwrite, true);
            p.Until(() => p.A.CanSend);
            ExpectFailure(() => p.A.AgentStatus(bad, 0), "wrong hash accepted", "SHA-256");
            Check(File.ReadAllText(path) == "original" && Directory.GetFiles(root).Length == 1,
                "wrong digest preserves original and removes temporary file");
            Guid ok = p.A.StartAgentFile(true, source, name, reason, true);
            p.Until(() => p.A.PendingOverwrite != null);
            p.A.ResolveOverwrite(p.A.PendingOverwrite, true);
            p.Until(() => p.A.CanSend);
            Check(p.A.AgentStatus(ok, 0) != null && File.ReadAllBytes(path).SequenceEqual(data), "trusted verified replacement");
            string copy = Path.Combine(dir, "bad-copy.bin");
            Guid badDownload = p.A.StartAgentFile(false, copy, name, "", expected: new string('f', 64));
            p.ReadB();
            p.Until(() => p.B.CanSend);
            ExpectFailure(() => p.A.AgentStatus(badDownload, 0), "bad download accepted", "SHA-256");
            Check(!File.Exists(copy), "failed download was published");
        }
    }

    private static void AgentExchange(string dir, string source, byte[] data)
    {
        string root = Path.Combine(dir, "Host 文件");
        string original = "修复上一版导出时遗漏的末尾数据，请用完整文件替换旧版。";
        string name = "项目 新版.bin", atHost = Path.Combine(root, name);
        string saved = Path.Combine(dir, "回传文件.bin");
        using (Pair legacy = new Pair())
            ExpectFailure(() => legacy.A.StartAgentFile(true, source, name, original), "legacy host offered an agent file");
        using (Pair p = new Pair(root))
        {
            foreach (string invalid in new[] { "../other", "a/../b", "/root", @"\\host\share\x", "f:ads",
                @"C:\outside", "bad./x", "NUL", "sub//file" })
                ExpectFailure(() => p.A.StartAgentFile(true, source, invalid, original), "bad remote path " + invalid);
            ExpectFailure(() => p.A.StartAgentFile(true, "local", name, original), "relative controller path");
            ExpectFailure(() => p.A.StartAgentFile(true, source, name, new string('a', 501)), "oversized summary");
            ExpectFailure(() => p.A.StartAgentFile(true, source, name, "bad\u202e"), "unsafe summary");
            ExpectFailure(() => p.B.StartAgentFile(false, saved, name, original), "host initiated a controller file read");
            Guid send = p.A.StartAgentFile(true, source, name, "");
            p.ReadB();
            Check(p.B.IncomingOffer == null && p.B.PendingOverwrite == null && p.B.CanCancelReceive,
                "new upload starts without a dialog");
            p.Until(() => p.A.CanSend);
            Check(File.ReadAllBytes(atHost).SequenceEqual(data), "agent upload created the exchange directory and file");
            p.A.ClearHistory();
            Check(p.A.AgentStatus(send, 0) != null, "receipt survives clearing the human UI history");
            Guid missing = p.A.StartAgentFile(false, saved, "missing.bin", "");
            p.ReadB();
            p.ReadA();
            ExpectFailure(() => p.A.AgentStatus(missing, 0), "missing file succeeded", "不存在");
            Check(!File.Exists(saved), "no download created on missing file");
            string link = Path.Combine(root, "alias.bin");
            if (CreateHardLink(link, source, IntPtr.Zero))
            {
                try
                {
                    Guid linked = p.A.StartAgentFile(false, saved, "alias.bin", original);
                    p.ReadB(); p.ReadA();
                    ExpectFailure(() => p.A.AgentStatus(linked, 0), "a hard link exposed a file outside the Host root");
                    Check(!File.Exists(saved), "rejected link produced a file");
                }
                finally { File.Delete(link); }
            }
            else Console.WriteLine("Hard-link check unavailable in this test directory ({0}).", Marshal.GetLastWin32Error());

            File.WriteAllText(Path.Combine(root, "空.txt"), "");
            p.A.StartAgentFile(true, source, "second.bin", original);
            Guid pull = p.A.StartAgentFile(false, saved, "空.txt", original);
            p.Until(() => p.A.CanSend && p.B.CanSend && File.Exists(saved));
            Check(new FileInfo(saved).Length == 0 && p.A.AgentStatus(pull, 0) != null &&
                File.ReadAllBytes(Path.Combine(root, "second.bin")).SequenceEqual(data), "simultaneous agent upload/download");

            File.WriteAllText(atHost, "old");
            Guid noSummary = p.A.StartAgentFile(true, source, name, "");
            p.ReadB(); p.ReadA();
            ExpectFailure(() => p.A.AgentStatus(noSummary, 0), "blank reason allowed", "summary");
            Check(p.B.PendingOverwrite == null && File.ReadAllText(atHost) == "old", "missing summary keeps original");
            Guid refused = p.A.StartAgentFile(true, source, name, original);
            p.ReadB(); p.ReadA();
            OverwriteRequest first = p.B.PendingOverwrite;
            Check(first != null && first.Target == atHost && first.Summary == original && first.NewBytes == data.Length &&
                p.B.IncomingOffer == null && Directory.GetFiles(root, "*.part").Length == 0, "correct conflict details before data");
            p.B.Accept(p.B.Entries()[0].File.Id, Path.Combine(root, "manual.bin"));
            Check(first == p.B.PendingOverwrite, "the manual accept path cannot approve an agent overwrite");
            p.B.ResolveOverwrite(first, false);
            p.ReadA();
            ExpectFailure(() => p.A.AgentStatus(refused, 0), "refused upload succeeded", "保留");

            Guid expired = p.A.StartAgentFile(true, source, name, original);
            p.ReadB(); p.ReadA();
            p.B.ResolveOverwrite(first, true);
            Check(p.B.PendingOverwrite != null && p.B.PendingOverwrite != first, "stale decision does not approve new upload");
            p.B.ResolveOverwrite(p.B.PendingOverwrite, false, true);
            p.ReadA();
            ExpectFailure(() => p.A.AgentStatus(expired, 0), "expired prompt succeeded", "超时");
            Check(File.ReadAllText(atHost) == "old", "refusal and timeout preserve existing file");

            Guid replaced = p.A.StartAgentFile(true, source, name, original);
            p.ReadB(); p.ReadA();
            var earlier = p.B.PendingOverwrite;
            string prior = Path.Combine(root, "prior.bin");
            File.Move(atHost, prior);
            File.WriteAllText(atHost, "new");
            File.SetCreationTimeUtc(atHost, File.GetCreationTimeUtc(prior));
            File.SetLastWriteTimeUtc(atHost, earlier.Modified);
            p.B.ResolveOverwrite(earlier, true);
            p.ReadA();
            ExpectFailure(() => p.A.AgentStatus(replaced, 0), "approved a different file with matching size and dates");
            Check(File.ReadAllText(atHost) == "new", "file identity rechecked when user confirmed");
            File.WriteAllText(atHost, "old");

            Guid changed = p.A.StartAgentFile(true, source, name, original);
            p.ReadB(); p.ReadA();
            p.B.ResolveOverwrite(p.B.PendingOverwrite, true);
            p.ReadA(); p.ReadB();
            Check(File.ReadAllText(atHost) == "old", "approved transfer keeps original while receiving");
            File.WriteAllText(atHost, "edited during transfer");
            p.Until(() => p.A.CanSend);
            ExpectFailure(() => p.A.AgentStatus(changed, 0), "overwrote a newer version");
            Check(File.ReadAllText(atHost) == "edited during transfer" && Directory.GetFiles(root, "*.part").Length == 0,
                "changed target protected at publish");

            Guid approved = p.A.StartAgentFile(true, source, name, original);
            p.ReadB(); p.ReadA();
            p.B.ResolveOverwrite(p.B.PendingOverwrite, true);
            p.Until(() => p.A.CanSend);
            Check(File.ReadAllBytes(atHost).SequenceEqual(data) && p.A.AgentStatus(approved, 0) != null,
                "approved upload replaced the original");
            Guid received = p.A.StartAgentFile(false, saved, name, original);
            p.ReadB(); p.ReadA();
            Check(p.A.PendingOverwrite.Target == saved && p.A.PendingOverwrite.Summary == original && p.B.PendingOverwrite == null,
                "download asks only the controller");
            p.A.ResolveOverwrite(p.A.PendingOverwrite, true);
            p.Until(() => p.B.CanSend);
            Check(File.ReadAllBytes(saved).SequenceEqual(data) && p.A.AgentStatus(received, 0) != null,
                "approved download replaced the original");

            p.B.Send(source);
            Guid busy = p.A.StartAgentFile(false, saved, name, original);
            p.ReadB(); p.ReadA(); p.ReadA();
            ExpectFailure(() => p.A.AgentStatus(busy, 0), "manual transfer was stolen");
            Check(p.A.IncomingOffer != null && p.A.PendingOverwrite == null, "manual offer still requires human selection");
            p.A.Decline(p.A.IncomingOffer.Id);
            p.ReadB();
            File.WriteAllText(atHost, "keep");
            p.A.StartAgentFile(true, source, name, original);
            p.ReadB(); p.ReadA();
            var stale = p.B.PendingOverwrite;
            p.B.Dispose();
            p.B.ResolveOverwrite(stale, true);
            Check(p.B.PendingOverwrite == null && File.ReadAllText(atHost) == "keep", "disconnect invalidates confirmation");
        }
    }

    private static void Handoff(string dir, string source)
    {
        bool controlling = false;
        string path = Path.Combine(dir, "handoff.bin");
        File.WriteAllText(path, "keep");
        using (var p = new Pair(dir, true, () => controlling))
        {
            p.A.Send(source);
            p.Until(() => p.A.CanSend);
            Check(p.B.IncomingOffer == null && p.A.SendStatus.Contains("拒收"), "watcher cannot offer a file");
            ExpectFailure(() => p.B.Send(source), "host cannot accidentally send to former controller");
            Guid denied = p.A.StartAgentFile(false, Path.Combine(dir, "copy.bin"), "handoff.bin", "");
            p.ReadB(); p.ReadA();
            ExpectFailure(() => p.A.AgentStatus(denied, 0), "watcher cannot download a file");
            controlling = true;
            Guid replace = p.A.StartAgentFile(true, source, "handoff.bin", "new version");
            p.ReadB(); p.ReadA();
            Check(p.A.PendingOverwrite != null, "control recovery permits a new upload");
            controlling = false;
            p.A.ResolveOverwrite(p.A.PendingOverwrite, true);
            p.ReadB(); p.ReadA();
            ExpectFailure(() => p.A.AgentStatus(replace, 0), "stale overwrite confirmation accepted");
            Check(File.ReadAllText(path) == "keep", "lost control before upload confirmation");
        }
    }

    private static void RejectBadPackets()
    {
        foreach (string name in new[] { "../a", @"C:\a", "NUL.txt", "a:stream", "a\u202eb", "name. " })
            Invalid(writer => {
                byte[] bytes = Encoding.UTF8.GetBytes(name);
                writer.Write((byte)0x80);
                writer.Write(Guid.NewGuid().ToByteArray());
                writer.Write(0L);
                writer.Write((ushort)bytes.Length);
                writer.Write(bytes);
            });
        foreach (int count in new[] { -1, 0, FileTransfer.ChunkSize + 1, 2 })
            Invalid(writer => {
                writer.Write((byte)0x83);
                writer.Write(Guid.NewGuid().ToByteArray());
                writer.Write(count);
                writer.Write((byte)1);
            });
        Invalid(writer => writer.Write((byte)0x80)); // Truncated GUID
        Invalid(writer => { writer.Write((byte)0x88); writer.Write(Guid.NewGuid().ToByteArray()); }); // No agent role
    }

    public static void Main()
    {
        string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),
            "LanDesktop-TransferTest-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            byte[] data = new byte[3 * FileTransfer.ChunkSize + 17];
            new Random(4401).NextBytes(data);
            string source = Path.Combine(dir, "项目 资料.bin");
            File.WriteAllBytes(source, data);
            Exchange(dir, source, data);
            Conflict(dir, source);
            Interrupted(dir, source);
            TrustedExchange(dir, source, data);
            AgentExchange(dir, source, data);
            Handoff(dir, source);
            RejectBadPackets();
            Console.WriteLine("Passed {0} file transfer checks.", checks);
        }
        finally { Directory.Delete(dir, true); }
    }
}
