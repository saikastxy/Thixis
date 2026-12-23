using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LanDesktop.Direct
{
    // A host grant is a directory identity, not a client-supplied path. Keep the
    // selected directory and each traversed parent pinned for the entire operation.
    internal sealed class ProjectFiles
    {
        internal const int TextLimit = 256 * 1024, CheckpointLimit = 16 * 1024;
        private const int PageSize = 100;
        private const string State = ".lan-desktop-agent";
        private const string Checkpoint = "checkpoint.txt";
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        public readonly string Id = Guid.NewGuid().ToString("N");
        public readonly string Root, Name;
        public readonly bool ReadOnly;
        private readonly AgentFileVersion identity;
        private readonly object writes = new object();

        public ProjectFiles(string root, bool readOnly)
        {
            root = (root ?? "").TrimEnd('\\');
            if (root.Length < 4 || root[1] != ':' || root[2] != '\\' ||
                !String.Equals(root, Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase) ||
                String.Equals(root, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase) ||
                new DriveInfo(root.Substring(0, 3)).DriveType != DriveType.Fixed)
                throw new ArgumentException("请选择本机固定磁盘上的独立项目文件夹，不能共享盘符根目录或用户主目录。");
            Root = root;
            Name = Path.GetFileName(root);
            CheckName(Name);
            ReadOnly = readOnly;
            using (var scope = new Scope()) identity = scope.PinRoot(root);
        }

        public object Description { get { return new { project_id = Id, name = Name, read_only = ReadOnly }; } }

        public static void CheckGrant(List<ProjectFiles> existing, ProjectFiles grant)
        {
            CheckGrantPath(existing, grant.Root);
        }

        internal static void CheckGrantPath(IList<ProjectFiles> existing, string root)
        {
            string name = Path.GetFileName(root);
            CheckName(name);
            if (existing.Count >= 32) throw new ArgumentException("每次最多共享 32 个项目。");
            foreach (var other in existing)
                if (String.Equals(other.Name, name, StringComparison.OrdinalIgnoreCase) ||
                    (root + "\\").StartsWith(other.Root + "\\", StringComparison.OrdinalIgnoreCase) ||
                    (other.Root + "\\").StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("项目不能同名或相互包含。请分别选择独立目录。");
        }

        private static void CheckName(string name)
        {
            FileTransfer.ValidateName(name);
            if (name[0] == '.') throw new ArgumentException("不能访问隐藏项。");
            foreach (char c in name)
                if (Char.GetUnicodeCategory(c) == UnicodeCategory.Format)
                    throw new ArgumentException("文件名含有不可见字符。");
        }

        private static string[] Parts(string path, bool listing)
        {
            if (path == "" && listing) return new string[0];
            if (path == null || path.Length > 4096) throw new ArgumentException("请提供项目内的相对路径。");
            string[] parts = path.Split('/');
            if (parts.Length > 32) throw new ArgumentException("路径层级超过限制。");
            foreach (string part in parts) CheckName(part);
            return parts;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
            FileMode mode, uint flags, IntPtr template);

        private static SafeFileHandle Open(string path, bool directory, bool write, bool create, bool visible,
            out AgentFileVersion info)
        {
            // OPEN_REPARSE_POINT prevents following a substituted link. BACKUP_SEMANTICS
            // permits opening a directory. Deny delete sharing while a parent is in use.
            uint access = directory ? 0x80u : (write ? 0xc0000000u : 0x80000000u);
            FileShare share = directory || create ? FileShare.ReadWrite :
                (write ? FileShare.Read : FileShare.ReadWrite | FileShare.Delete);
            SafeFileHandle handle = CreateFile(path, access, share,
                IntPtr.Zero, create ? FileMode.OpenOrCreate : FileMode.Open, directory ? 0x02200000u : 0x00200000u, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                if (error == 2 || error == 3) throw new FileNotFoundException();
                throw new IOException("项目条目不可用。");
            }
            try
            {
                info = AgentFileVersion.Inspect(handle, path, directory);
                if (visible && info.Hidden) throw new IOException("不能访问隐藏项。");
                return handle;
            }
            catch { handle.Dispose(); throw; }
        }

        internal sealed class Scope : IDisposable
        {
            private readonly Stack<SafeFileHandle> handles = new Stack<SafeFileHandle>();
            public string Folder { get; private set; }

            public AgentFileVersion PinRoot(string root)
            {
                Folder = root.Substring(0, 3);
                AgentFileVersion info = new AgentFileVersion();
                string[] parts = root.Substring(3).Split('\\');
                for (int i = 0; i < parts.Length; i++)
                {
                    FileTransfer.ValidateName(parts[i]);
                    info = Enter(parts[i], i == parts.Length - 1);
                }
                return info;
            }

            public AgentFileVersion Enter(string part, bool visible = true)
            {
                string next = Path.Combine(Folder, part);
                AgentFileVersion info;
                handles.Push(Open(next, true, false, false, visible, out info));
                Folder = next;
                return info;
            }

            public void Dispose()
            {
                while (handles.Count != 0) handles.Pop().Dispose();
            }
        }

        private void CheckRoot(Scope scope)
        {
            if (!identity.SameEntry(scope.PinRoot(Root)))
                throw new ArgumentException("项目目录已更换，请在被控端重新选择。");
        }

        private static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        private sealed class Document
        {
            public string text { get; set; }
            public string version { get; set; }
            internal AgentFileVersion Entry;
        }

        private static Document Read(string path, int limit, bool write = false)
        {
            AgentFileVersion info;
            using (var handle = Open(path, false, write, false, true, out info))
            using (var file = new FileStream(handle, write ? FileAccess.ReadWrite : FileAccess.Read))
            {
                if (info.Length < 0 || info.Length > limit)
                    throw new ArgumentException("文件超出大小限制。");
                var bytes = new byte[(int)info.Length];
                for (int offset = 0; offset < bytes.Length; )
                {
                    int read = file.Read(bytes, offset, bytes.Length - offset);
                    if (read == 0) throw new EndOfStreamException();
                    offset += read;
                }
                if (Array.IndexOf(bytes, (byte)0) >= 0) throw new ArgumentException("仅支持 UTF-8 文本。");
                return new Document { text = Utf8.GetString(bytes), version = Hash(bytes), Entry = info };
            }
        }

        public object ReadText(string path, bool checkpoint)
        {
            using (var scope = new Scope())
            {
                CheckRoot(scope);
                if (checkpoint)
                {
                    try
                    {
                        scope.Enter(State);
                        return Read(Path.Combine(scope.Folder, Checkpoint), CheckpointLimit);
                    }
                    catch (FileNotFoundException) { return new Document(); }
                }
                string[] parts = Parts(path, false);
                for (int i = 0; i < parts.Length - 1; i++) scope.Enter(parts[i]);
                return Read(Path.Combine(scope.Folder, parts[parts.Length - 1]), TextLimit);
            }
        }

        public object List(string path, string after, int pageSize = PageSize)
        {
            string[] parts = Parts(path, true);
            if (after != "") CheckName(after);
            using (var scope = new Scope())
            {
                CheckRoot(scope);
                foreach (string part in parts) scope.Enter(part);
                var page = new SortedList<string, string>(StringComparer.Ordinal);
                foreach (string item in Directory.EnumerateFileSystemEntries(scope.Folder))
                {
                    string name = Path.GetFileName(item);
                    if (String.CompareOrdinal(name, after) <= 0 || name.StartsWith(".", StringComparison.Ordinal)) continue;
                    if (page.Count > pageSize && String.CompareOrdinal(name, page.Keys[pageSize]) >= 0) continue;
                    try
                    {
                        CheckName(name);
                        bool directory = (File.GetAttributes(item) & FileAttributes.Directory) != 0;
                        AgentFileVersion info;
                        using (Open(item, directory, false, false, true, out info))
                            page.Add(name, directory ? "directory" : "file");
                    }
                    catch (Exception ex)
                    {
                        if (!EntryError(ex)) throw;
                        continue;
                    }
                    if (page.Count > pageSize + 1) page.RemoveAt(pageSize + 1);
                }
                var entries = new List<object>();
                string cursor = null;
                foreach (var item in page)
                {
                    if (entries.Count == pageSize) break;
                    entries.Add(new { name = item.Key, kind = item.Value });
                    cursor = item.Key;
                }
                return new { entries, next_after = page.Count > pageSize ? cursor : null };
            }
        }

        internal static bool EntryError(Exception ex)
        {
            return ex is ArgumentException || ex is IOException || ex is InvalidDataException ||
                ex is UnauthorizedAccessException || ex is NotSupportedException || ex is System.Security.SecurityException;
        }

        private List<object> Excerpts(int limit, bool withVersion)
        {
            var docs = new List<object>();
            foreach (string name in new[] { "AGENTS.md", "README.md", "CONTRIBUTING.md" })
            {
                try
                {
                    var file = (Document)ReadText(name, false);
                    int length = Math.Min(limit, file.text.Length);
                    if (length > 0 && Char.IsHighSurrogate(file.text[length - 1])) length--;
                    string text = file.text.Substring(0, length);
                    bool truncated = length < file.text.Length;
                    if (withVersion) docs.Add(new { path = name, text, truncated, version = file.version });
                    else docs.Add(new { path = name, text, truncated });
                }
                catch (Exception ex) { if (!EntryError(ex)) throw; }
            }
            return docs;
        }

        // Separate allowlist for model input. Never send local paths, file versions,
        // the shared checkpoint or arbitrary source files to the inference endpoint.
        internal object TagentContext()
        {
            return new { name = Name, read_only = ReadOnly, root = List("", "", 40),
                documents = Excerpts(1600, false) };
        }

        public object Context()
        {
            return new { project = Description, root = List("", ""), documents = Excerpts(8192, true),
                checkpoint = ReadText(null, true), max_text_bytes = TextLimit, max_checkpoint_bytes = CheckpointLimit };
        }

        public object WriteText(string path, string text, string expected, bool checkpoint)
        {
            if (ReadOnly) throw new ArgumentException("此项目仅允许读取。");
            int limit = checkpoint ? CheckpointLimit : TextLimit;
            if (text == null || text.IndexOf('\0') >= 0 || Utf8.GetByteCount(text) > limit)
                throw new ArgumentException("请提供限额内的 UTF-8 文本，不能包含 NUL。");
            string[] parts = checkpoint ? new[] { Checkpoint } : Parts(path, false);
            byte[] data = Utf8.GetBytes(text);
            lock (writes)
            using (var scope = new Scope())
            using (var state = new Scope())
            {
                CheckRoot(scope);
                for (int i = 0; i < parts.Length - 1; i++) scope.Enter(parts[i]);
                CheckRoot(state);
                Directory.CreateDirectory(Path.Combine(Root, State));
                state.Enter(State);
                // The same byte-range lock and checkpoint format are used by the SSH workspace.
                AgentFileVersion info;
                using (var handle = Open(Path.Combine(state.Folder, "lock"), false, true, true, true, out info))
                using (var file = new FileStream(handle, FileAccess.ReadWrite))
                {
                    file.Lock(0, 1);
                    string folder = checkpoint ? state.Folder : scope.Folder;
                    string target = Path.Combine(folder, parts[parts.Length - 1]);
                    Document previous;
                    try { previous = Read(target, limit, true); }
                    catch (FileNotFoundException) { previous = new Document(); }
                    if (previous.version != expected)
                        throw new ArgumentException("版本冲突，请先重新读取并合并最新改动。");
                    string temp = Path.Combine(folder, ".lan-agent-" + Guid.NewGuid().ToString("N") + ".tmp");
                    var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    try
                    {
                        using (stream)
                        {
                            AgentFileVersion.Read(stream);
                            stream.Write(data, 0, data.Length);
                            stream.Flush(true);
                        }
                        if (expected == null) File.Move(temp, target);
                        else
                        {
                            var current = Read(target, limit, true);
                            if (!previous.Entry.Matches(current.Entry) || current.version != expected)
                                throw new ArgumentException("版本冲突，请先重新读取并合并最新改动。");
                            File.Replace(temp, target, null, false);
                        }
                    }
                    finally { File.Delete(temp); }
                    return new { version = Hash(data) };
                }
            }
        }
    }
}
