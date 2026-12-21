using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace LanDesktop.Direct
{
    // Keep the same ZIP open from preview through extraction. Publish only a
    // completed, new directory, and use the ordinary read-only grant workflow.
    internal sealed class ProjectArchive : IDisposable
    {
        private const long Limit = 16L * 1024 * 1024 * 1024;
        private readonly ZipArchive archive;
        private readonly FileStream source;
        private readonly ProjectFiles.Scope parentScope = new ProjectFiles.Scope();
        private readonly string parent;
        private string stage, prefix = "";
        private bool extracted;
        public readonly string Target;
        public readonly int Count;
        public readonly long Bytes;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateDirectory(string path, IntPtr security);

        public ProjectArchive(string zip, string folder)
        {
            try
            {
                parent = Path.GetFullPath(folder);
                if (parent.Length < 3 || parent[1] != ':' || new DriveInfo(parent).DriveType != DriveType.Fixed)
                    throw new ArgumentException("请选择本机固定磁盘上的项目父目录。");
                if (parent.Length > 3) parentScope.PinRoot(parent.TrimEnd('\\'));
                source = File.OpenRead(zip);
                AgentFileVersion.Read(source);
                archive = new ZipArchive(source, ZipArchiveMode.Read, true);
                if (archive.Entries.Count > 100000) throw new InvalidDataException("压缩包超过 10 万个条目。");
                string root = null;
                bool common = true;
                var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in archive.Entries)
                {
                    int type = (entry.ExternalAttributes >> 16) & 0xf000;
                    if ((type != 0 && type != 0x8000 && type != 0x4000) ||
                        (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("压缩包包含链接或特殊文件。");
                    string path = entry.FullName.Replace('\\', '/');
                    bool directory = path.EndsWith("/", StringComparison.Ordinal);
                    if (directory) path = path.Substring(0, path.Length - 1);
                    string[] parts = path.Split('/');
                    if (parts.Length > 64 || path.Length > 4096) throw new InvalidDataException("压缩包路径过长。");
                    if (root == null) root = parts[0];
                    if (root != parts[0] || (!directory && parts.Length == 1)) common = false;
                    string current = "";
                    for (int i = 0; i < parts.Length; i++)
                    {
                        FileTransfer.ValidateName(parts[i]);
                        current = current == "" ? parts[i] : current + "/" + parts[i];
                        if (files.Contains(current)) throw new InvalidDataException("压缩包内存在同名冲突。");
                        if (directory || i < parts.Length - 1) folders.Add(current);
                        else
                        {
                            if (folders.Contains(current)) throw new InvalidDataException("压缩包内文件与目录同名。");
                            files.Add(current);
                        }
                    }
                    if (directory) continue;
                    if (entry.Length > Limit - Bytes) throw new InvalidDataException("解压后大小超过 16 GiB。");
                    Bytes += entry.Length;
                    Count++;
                }
                if (Count == 0) throw new InvalidDataException("压缩包没有可导入的文件。");
                if (common) prefix = root + "/";
                string name = common ? root : Path.GetFileNameWithoutExtension(zip);
                FileTransfer.ValidateName(name);
                Target = Path.Combine(parent, name);
            }
            catch { Dispose(); throw; }
        }

        public void CheckTarget(ProjectSharing sharing)
        {
            if (File.Exists(Target) || Directory.Exists(Target))
                throw new IOException("目标已存在，未覆盖。请换一个父目录。");
            ProjectFiles.CheckGrantPath(sharing.Projects, Target);
        }

        public void Extract()
        {
            if (stage != null || extracted) throw new InvalidOperationException();
            string temp = Path.Combine(parent, ".thixis-" + Guid.NewGuid().ToString("N"));
            if (!CreateDirectory(temp, IntPtr.Zero)) throw new IOException("无法创建项目临时目录。");
            stage = temp;
            var buffer = new byte[65536];
            foreach (var entry in archive.Entries)
            {
                string path = entry.FullName.Replace('\\', '/').Substring(prefix.Length);
                if (path.Length == 0) continue;
                bool directory = path.EndsWith("/", StringComparison.Ordinal);
                string[] parts = path.TrimEnd('/').Split('/');
                using (var scope = new ProjectFiles.Scope())
                {
                    scope.PinRoot(stage);
                    for (int i = 0; i < (directory ? parts.Length : parts.Length - 1); i++)
                    {
                        Directory.CreateDirectory(Path.Combine(scope.Folder, parts[i]));
                        scope.Enter(parts[i], false);
                    }
                    if (directory) continue;
                    using (var input = entry.Open())
                    using (var output = new FileStream(Path.Combine(scope.Folder, parts[parts.Length - 1]),
                        FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        AgentFileVersion.Read(output);
                        long remaining = entry.Length;
                        int n;
                        while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            if (n > remaining) throw new InvalidDataException("解压内容超过声明的大小。");
                            output.Write(buffer, 0, n);
                            remaining -= n;
                        }
                        if (remaining != 0) throw new InvalidDataException("压缩包中的文件不完整。");
                    }
                }
            }
            extracted = true;
        }

        public void Publish(ProjectSharing sharing)
        {
            if (!extracted || stage == null) throw new InvalidOperationException("尚未完成解压。");
            CheckTarget(sharing);
            Directory.Move(stage, Target);
            stage = null;
            try { sharing.AddFolder(Target); }
            catch (Exception ex) { throw new IOException("文件已解压至 " + Target + "，未能添加项目。" + ex.Message, ex); }
        }

        public void Dispose()
        {
            if (archive != null) archive.Dispose();
            if (source != null) source.Dispose();
            try
            {
                if (stage != null && Directory.Exists(stage)) Directory.Delete(stage, true);
            }
            finally { parentScope.Dispose(); }
        }
    }
}
