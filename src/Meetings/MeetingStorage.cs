using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Huiyi
{
    internal static class MeetingStorage
    {
        // Never walk out of a meeting through a junction, or operate on a nested collection.
        internal static IEnumerable<FileSystemInfo> Inventory(string folder)
        {
            var root = new DirectoryInfo(folder);
            CheckItem(root);
            foreach (var item in root.EnumerateFileSystemInfos())
            {
                CheckItem(item);
                var dir = item as DirectoryInfo;
                if (dir != null && File.Exists(Path.Combine(dir.FullName, "meeting.json")))
                    throw new MeetingError("发现嵌套的会议目录，请先分开存放。");
                yield return item;
                if (dir != null)
                    foreach (var descendant in Inventory(dir.FullName)) yield return descendant;
            }
        }

        private static void CheckItem(FileSystemInfo item)
        {
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new MeetingError("会议中含有目录链接或文件链接，请先检查实际存储位置。");
        }

        private static FileStream Lock(MeetingEntry entry)
        {
            string folder = MeetingLibraries.Full(entry.Folder);
            var parent = Directory.GetParent(folder);
            if (parent == null || !MeetingLibraries.Same(folder, entry.Folder) || !File.Exists(Path.Combine(folder, "meeting.json")))
                throw new MeetingError("会议目录已变化，请刷新列表。");
            MeetingLibraries.CheckLibrary(parent.FullName);
            CheckItem(new DirectoryInfo(folder));
            CheckItem(new FileInfo(Path.Combine(folder, "meeting.json")));
            string marker = Path.Combine(folder, "meeting.lock");
            if (File.Exists(marker)) CheckItem(new FileInfo(marker));
            FileStream handle;
            try { handle = MeetingArchive.LockFolder(folder); }
            catch (IOException) { throw new MeetingError("会议正在使用中，请先结束录音、处理任务或关闭其他窗口。"); }
            try
            {
                var actual = MeetingArchive.ReadManifest(folder);
                if (actual.Started != entry.Manifest.Started || actual.Title != entry.Manifest.Title ||
                    actual.Finalized != entry.Manifest.Finalized || actual.DurationMs != entry.Manifest.DurationMs ||
                    !actual.Tracks.Select(t => t.Id).SequenceEqual(entry.Manifest.Tracks.Select(t => t.Id)))
                    throw new MeetingError("会议已更新，请刷新列表后重试。");
                return handle;
            }
            catch { handle.Dispose(); throw; }
        }

        internal static void Rename(MeetingEntry entry, string title)
        {
            title = (title ?? "").Trim();
            if (title.Length == 0 || title.Length > 90 || title.Any(Char.IsControl))
                throw new MeetingError("请输入 1 到 90 个字符的会议名称。");
            using (Lock(entry))
            {
                // Preserve unknown manifest fields, physical paths and links in existing minutes.
                string path = Path.Combine(entry.Folder, "meeting.json");
                var data = MeetingFiles.Read<Dictionary<string,object>>(path);
                data["Title"] = title;
                MeetingFiles.WriteText(path, MeetingFiles.Encode(data));
                entry.Manifest.Title = title;
            }
        }

        internal static string Move(MeetingEntry entry, string destination, bool forceCopy = false)
        {
            destination = MeetingLibraries.CheckLibrary(destination);
            string source = entry.Folder;
            string target = Path.Combine(destination, Path.GetFileName(source));
            if (MeetingLibraries.Same(source, target)) return source;
            if (Directory.Exists(target) || File.Exists(target))
                throw new MeetingError("目标目录中已有同名文件夹，未覆盖已有内容。");
            using (var handle = Lock(entry))
            {
                var contents = Inventory(source).ToList();
                if (!forceCopy && MeetingLibraries.Same(Path.GetPathRoot(source), Path.GetPathRoot(target)))
                {
                    handle.Dispose(); // Windows requires all child handles closed before a directory rename.
                    Directory.Move(source, target);
                }
                else CopyAndVerify(source, target, contents, handle);
            }
            return target;
        }

        private static byte[] Checksum(string path)
        {
            using (var input = File.OpenRead(path))
            using (var hash = SHA256.Create()) return hash.ComputeHash(input);
        }

        // Only publish a complete, verified copy. On failure the source remains usable.
        private static void CopyAndVerify(string source, string target, List<FileSystemInfo> contents, FileStream handle)
        {
            string marker = handle.Name;
            if (contents.OfType<FileInfo>().Any(f => f.IsReadOnly))
                throw new MeetingError("会议中有只读文件，未执行跨盘移动。请检查文件属性。");
            string staging = Path.Combine(Path.GetDirectoryName(target), ".move-" + Guid.NewGuid().ToString("N"));
            string copy = Path.Combine(staging, "archive");
            var dates = new Dictionary<string,DateTime>();
            Directory.CreateDirectory(copy);
            try
            {
                foreach (var item in contents)
                {
                    if (MeetingLibraries.Same(item.FullName, marker)) continue;
                    string dest = Path.Combine(copy, item.FullName.Substring(source.Length + 1));
                    if (item is DirectoryInfo) { Directory.CreateDirectory(dest); continue; }
                    dates[item.FullName] = item.LastWriteTimeUtc;
                    File.Copy(item.FullName, dest, false);
                    if (!Checksum(item.FullName).SequenceEqual(Checksum(dest)))
                        throw new MeetingError("复制校验失败，已保留原会议。");
                }
                if (Inventory(source).Count() != contents.Count || dates.Any(p => File.GetLastWriteTimeUtc(p.Key) != p.Value))
                    throw new MeetingError("复制时文件有变化，已保留原会议，请关闭正在编辑的文件再试。");
                Directory.Move(copy, target);
            }
            finally
            {
                // This directory was created solely for this operation, never the selected destination.
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
            }
            // Retire only the files just verified, never recursively remove an existing source directory.
            try
            {
                foreach (var file in contents.OfType<FileInfo>().Where(f => !MeetingLibraries.Same(f.FullName, marker))
                    .OrderBy(f => MeetingLibraries.Same(f.Name, "meeting.json")))
                {
                    if (File.GetLastWriteTimeUtc(file.FullName) != dates[file.FullName]) throw new IOException();
                    File.Delete(file.FullName);
                }
                foreach (var dir in contents.OfType<DirectoryInfo>().Reverse()) Directory.Delete(dir.FullName);
                handle.Dispose();
                File.Delete(marker);
                Directory.Delete(source);
            }
            catch (Exception e)
            {
                throw new MeetingError("新目录已校验并保存，原目录未完全清理。请检查 " + source + "。" + e.Message);
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ShellOperation
        {
            internal IntPtr Owner;
            internal uint Operation;
            [MarshalAs(UnmanagedType.LPWStr)] internal string From;
            internal IntPtr To;
            internal ushort Flags;
            [MarshalAs(UnmanagedType.Bool)] internal bool Aborted;
            internal IntPtr Mapping, Title;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int SHFileOperationW(ref ShellOperation op);

        internal static void Recycle(MeetingEntry entry, Action<string> send)
        {
            using (Lock(entry))
            {
                // Traversing the entire directory checks for links, inaccessible items and nested meetings.
                Inventory(entry.Folder).Count();
            }
            send(entry.Folder);
        }

        internal static void SendToRecycleBin(string folder, IntPtr owner)
        {
            string root = Path.GetPathRoot(folder);
            if (root.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(root).DriveType != DriveType.Fixed)
                throw new MeetingError("此位置可能不支持回收站。请在文件资源管理器中检查，会议未删除。");
            // FO_DELETE, FOF_ALLOWUNDO and FOF_WANTNUKEWARNING. Never fall back to Directory.Delete.
            var op = new ShellOperation { Owner = owner, Operation = 3, From = folder + "\0", Flags = 0x0040 | 0x4000 };
            int result = SHFileOperationW(ref op);
            if (op.Aborted) throw new MeetingError("已取消删除。");
            if (result != 0 || Directory.Exists(folder)) throw new MeetingError("未能移入回收站，请检查文件是否被占用。");
        }
    }
}
