using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Huiyi
{
    internal static class MeetingLibraries
    {
        private const string Locations = "旧资料库.json";
        private const string DefaultLocation = "默认保存目录.txt";

        internal static string Full(string path)
        {
            string full = Path.GetFullPath(path);
            return full.Length == Path.GetPathRoot(full).Length ? full : full.TrimEnd('\\', '/');
        }

        internal static bool Same(string a, string b)
        {
            return String.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        // The registry stays in the original user library even if new recordings go to another drive.
        internal static string DefaultFolder(string library)
        {
            string config = Path.Combine(library, DefaultLocation);
            if (!File.Exists(config)) return Full(library);
            string path = File.ReadAllText(config).Trim();
            if (String.IsNullOrEmpty(path) || !Path.IsPathRooted(path) || !Same(Full(path), path))
                throw new MeetingError("默认保存路径无效，请在会议列表中重新选择目录。");
            return path;
        }

        internal static string CheckLibrary(string path)
        {
            var dir = new DirectoryInfo(Full(path));
            if (!dir.Exists) throw new MeetingError("找不到目录，请检查磁盘连接或重新选择保存路径。");
            for (var current = dir; current != null; current = current.Parent)
            {
                if (File.Exists(Path.Combine(current.FullName, "meeting.json")))
                    throw new MeetingError("请选用存放多场会议的上级目录，不能存进另一场会议里。");
                if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new MeetingError("请选择实际存储目录，避免通过链接重复管理同一场会议。");
            }
            return Full(dir.FullName);
        }

        internal static string ForWriting(string library)
        {
            try
            {
                var folder = DefaultFolder(library);
                if (Same(folder, Full(library))) Directory.CreateDirectory(library);
                return CheckLibrary(folder);
            }
            catch (Exception e) { throw new MeetingError("请在会议列表中检查默认保存路径。" + e.Message); }
        }

        internal static void SetDefault(string library, string path)
        {
            Directory.CreateDirectory(library);
            path = CheckLibrary(path);
            // A read-only archive may be listed, but must never become a recording destination.
            using (new FileStream(Path.Combine(path, ".write-" + Guid.NewGuid().ToString("N")),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            Remember(library, path);
            MeetingFiles.WriteText(Path.Combine(library, DefaultLocation), path);
        }
        private static IEnumerable<string> Remembered(string library)
        {
            string path = Path.Combine(library, Locations);
            if (!File.Exists(path)) return new string[0];
            try { return MeetingFiles.Read<string[]>(path) ?? new string[0]; }
            catch (IOException) { return new string[0]; }
            catch (ArgumentException) { return new string[0]; }
            catch (InvalidOperationException) { return new string[0]; }
            catch (UnauthorizedAccessException) { return new string[0]; }
        }
        internal static void Remember(string library, string other)
        {
            if (String.IsNullOrWhiteSpace(other) || Same(Full(library), Full(other))) return;
            using (var mutex = new Mutex(false, @"Local\HuiyiMeeting-Libraries"))
            {
                try { if (!mutex.WaitOne(3000)) throw new MeetingError("其他窗口正在修改会议目录，请稍后重试。"); }
                catch (AbandonedMutexException) { }
                try
                {
                    var locations = new HashSet<string>(Remembered(library),StringComparer.OrdinalIgnoreCase);
                    if (locations.Add(Full(other)))
                    {
                        Directory.CreateDirectory(library);
                        MeetingFiles.WriteText(Path.Combine(library, Locations), MeetingFiles.Encode(locations.ToArray()));
                    }
                }
                finally { mutex.ReleaseMutex(); }
            }
        }
        internal static List<MeetingEntry> List(string library)
        {
            var paths = new HashSet<string>(Remembered(library), StringComparer.OrdinalIgnoreCase) {library};
            try { paths.Add(DefaultFolder(library)); }
            catch (MeetingError) { } // A damaged preference must not prevent access to the list and Reset.
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            var product = Directory.GetParent(library);
            // Windows extraction can leave one extra enclosing directory around a migration bundle.
            if (product != null && product.Parent != null && MeetingFiles.IsBundleName(product.Name))
            {
                var home = product.Parent;
                if (home.Parent != null && home.Name.Replace("-Windows-x64-迁移包","-迁移包") == product.Name)
                    home = home.Parent;
                DirectoryInfo[] siblings;
                try { siblings = home.GetDirectories("会译-*-迁移包").Concat(home.GetDirectories("译席-*-迁移包")).ToArray(); }
                catch (IOException) { siblings = new DirectoryInfo[0]; }
                catch (UnauthorizedAccessException) { siblings = new DirectoryInfo[0]; }
                foreach (var sibling in siblings)
                {
                    paths.Add(Path.Combine(sibling.FullName,"会议记录"));
                    string name = sibling.Name.Replace("-Windows-x64-迁移包","-迁移包");
                    paths.Add(Path.Combine(sibling.FullName,name,"会议记录"));
                }
            }
            var records = new List<MeetingEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in paths)
            {
                if (String.IsNullOrWhiteSpace(path)) continue;
                try { if (seen.Add(Full(path))) records.AddRange(MeetingArchive.List(Full(path))); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (ArgumentException) { }
            }
            return records.OrderByDescending(m => m.Manifest.Started, StringComparer.Ordinal).ToList();
        }
    }
}
