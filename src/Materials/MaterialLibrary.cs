using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Huiyi
{
    internal sealed class MaterialProject
    {
        public string Id { get; set; }
        public string Revision { get; set; }
        public string Name { get; set; }
        public string Background { get; set; }
        public string Terms { get; set; }
        public string Limits { get; set; }
        public List<MaterialFile> Files { get; set; }

        public MaterialProject()
        {
            Id = Guid.NewGuid().ToString("N");
            Name = Background = Terms = Limits = "";
            Files = new List<MaterialFile>();
        }
        internal MaterialProject Clone()
        {
            var copy = (MaterialProject)MemberwiseClone();
            copy.Files = new List<MaterialFile>(Files);
            return copy;
        }
        public override string ToString() { return Name; }
    }

    internal sealed class MaterialFile
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Hash { get; set; }
        public int Count { get; set; }
        public int Characters { get; set; }
        public int EmptyPages { get; set; }
        public bool Excluded { get; set; }
        public DateTime Imported { get; set; }
        // Non-public fields never enter project.json. A newly loaded project starts cold.
        internal List<Passage> Cache;
        internal DateTime Stamp;
        internal MaterialFile Toggle()
        {
            var copy = (MaterialFile)MemberwiseClone();
            copy.Excluded = !Excluded;
            return copy;
        }
        public override string ToString()
        {
            return (Excluded ? "已停用   " : "") + Name + "    ·    " + Count + " 段    " +
                Imported.ToLocalTime().ToString("yyyy-MM-dd HH:mm") + (EmptyPages > 0 ? "    " + EmptyPages + " 页无文字" : "");
        }
    }

    // Manifests are small. Only read extracted text when browsing or searching this project.
    internal sealed class MaterialLibrary
    {
        private readonly string root, choice;
        internal MaterialLibrary(string path)
        {
            root = Path.GetFullPath(path);
            choice = Path.Combine(root, "active.txt");
        }
        private static bool Key(string id)
        {
            Guid guid;
            return Guid.TryParseExact(id, "N", out guid);
        }
        private static string Plain(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("项目资料中包含重定向路径，操作已停止。");
            return path;
        }
        private string Folder(string id)
        {
            if (!Key(id)) throw new InvalidDataException("无效的项目编号。");
            Plain(root);
            string path = Path.Combine(root, id);
            return Directory.Exists(path) ? Plain(path) : path;
        }
        private string Manifest(string id) { return Path.Combine(Folder(id), "project.json"); }
        private string Extract(string id, string file)
        {
            if (!Key(file)) throw new InvalidDataException("无效的资料编号。");
            return Path.Combine(Folder(id), file + ".json");
        }
        private FileStream Exclusive()
        {
            Directory.CreateDirectory(root);
            return File.Open(Path.Combine(Plain(root), ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        internal MaterialProject Load(string id)
        {
            var project = MeetingFiles.Read<MaterialProject>(Plain(Manifest(id)));
            if (project == null || project.Id != id || !Key(project.Revision) || String.IsNullOrWhiteSpace(project.Name) ||
                project.Files == null || project.Files.Any(x => x == null || !Key(x.Id) || String.IsNullOrWhiteSpace(x.Name)) ||
                project.Files.Select(x => x.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != project.Files.Count)
                throw new InvalidDataException("无法读取该项目的资料目录。");
            return project;
        }
        internal List<MaterialProject> List(out int failed)
        {
            failed = 0;
            var projects = new List<MaterialProject>();
            if (Directory.Exists(root))
                foreach (string path in Directory.GetDirectories(Plain(root)))
                {
                    string id = Path.GetFileName(path);
                    if (!Key(id)) continue;
                    try { projects.Add(Load(id)); }
                    catch (Exception) { failed++; }
                }
            return projects.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        internal string ActiveId()
        {
            if (!File.Exists(choice)) return "";
            string id = File.ReadAllText(Plain(choice)).Trim();
            return Key(id) ? id : "";
        }
        internal void Select(MaterialProject project)
        {
            using (Exclusive())
            {
                if (project != null) Check(project);
                MeetingFiles.WriteText(choice, project == null ? "" : project.Id);
            }
        }
        private void Check(MaterialProject project)
        {
            string path = Manifest(project.Id);
            if (project.Revision == null ? Directory.Exists(Folder(project.Id)) :
                !File.Exists(path) || Load(project.Id).Revision != project.Revision)
                throw new IOException("项目已在其他窗口变更，请重新打开会议资料。");
        }

        internal MaterialProject Save(MaterialProject draft)
        {
            using (Exclusive())
            {
                int failed;
                string name = (draft.Name ?? "").Trim();
                if (name.Length == 0 || name.Length > 80) throw new InvalidDataException("请填写 1 至 80 个字的项目名。");
                Check(draft);
                if (List(out failed).Any(x => x.Id != draft.Id && String.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("已有同名项目，请更换名称。");
                var project = draft.Clone();
                project.Name = name;
                Directory.CreateDirectory(Folder(project.Id));
                Commit(project);
                return project;
            }
        }

        private void Commit(MaterialProject project)
        {
            project.Revision = Guid.NewGuid().ToString("N");
            MeetingFiles.WriteText(Manifest(project.Id), MeetingFiles.Encode(project));
        }

        internal List<Passage> Read(MaterialProject project, MaterialFile file)
        {
            if (!project.Files.Contains(file)) throw new InvalidDataException("这份资料不在当前项目中。");
            string path = Plain(Extract(project.Id, file.Id));
            lock (file)
            {
                var stamp = File.GetLastWriteTimeUtc(path);
                if (file.Cache != null && file.Stamp == stamp) return file.Cache;
                var result = MeetingFiles.Read<List<Passage>>(path);
                if (result == null || result.Count != file.Count || result.Any(x => x == null || x.Text == null || x.Location == null))
                    throw new InvalidDataException("资料副本不完整，请重新导入。");
                file.Stamp = stamp;
                file.Cache = result;
                return result;
            }
        }

        internal MaterialProject Import(MaterialProject project, string source, MaterialFile replace, CancellationToken cancel)
        {
            var doc = MaterialReader.Read(source, cancel);
            string name = Path.GetFileName(source);
            var files = project.Files.Where(x => x != replace).ToArray();
            if (files.Any(x => x.Hash == doc.Hash)) throw new InvalidDataException("相同内容已导入。");
            if (files.Any(x => String.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("已有同名资料，请选中原条目后使用“更新副本”。");
            if (files.Length >= 100 || files.Sum(x => (long)x.Characters) + doc.Characters > 8000000 ||
                files.Sum(x => (long)x.Count) + doc.Parts.Count > 100000)
                throw new InvalidDataException("单个项目最多 100 份、800 万字、10 万段，请分项目管理。");
            var file = new MaterialFile { Id = Guid.NewGuid().ToString("N"), Name = name, Hash = doc.Hash,
                Count = doc.Parts.Count, Characters = doc.Characters, Imported = DateTime.UtcNow,
                EmptyPages = doc.EmptyPages, Excluded = replace != null && replace.Excluded };
            string data = MeetingFiles.Encode(doc.Parts);
            cancel.ThrowIfCancellationRequested();
            return Change(project, replace, file, data);
        }

        // Write a new extract before switching the manifest. Failed imports keep the last good copy.
        internal MaterialProject Change(MaterialProject project, MaterialFile before, MaterialFile after, string data = null)
        {
            using (Exclusive())
            {
                Check(project);
                var copy = project.Clone();
                int index = before == null ? copy.Files.Count : copy.Files.IndexOf(before);
                if (index < 0) throw new InvalidOperationException("资料列表已改变，请重新选择。");
                if (before != null) copy.Files.RemoveAt(index);
                if (after != null) copy.Files.Insert(index, after);
                string added = data == null ? null : Extract(copy.Id, after.Id);
                string previous = before != null && (after == null || before.Id != after.Id) ? Extract(copy.Id, before.Id) : null;
                if (previous != null && File.Exists(previous)) Plain(previous);
                if (added != null) MeetingFiles.WriteText(added, data);
                try { Commit(copy); }
                catch
                {
                    if (added != null) File.Delete(added);
                    throw;
                }
                if (previous != null)
                {
                    try { File.Delete(previous); }
                    catch
                    {
                        // A locked old copy must stay discoverable so the user can retry its removal.
                        MeetingFiles.WriteText(Manifest(project.Id), MeetingFiles.Encode(project));
                        if (added != null) File.Delete(added);
                        throw;
                    }
                }
                return copy;
            }
        }

        internal void Recycle(MaterialProject project, Action<string> recycle)
        {
            using (Exclusive())
            {
                Check(project);
                string folder = Folder(project.Id);
                var known = new HashSet<string>(project.Files.Select(x => Extract(project.Id, x.Id)), StringComparer.OrdinalIgnoreCase);
                known.Add(Manifest(project.Id));
                foreach (string item in Directory.GetFileSystemEntries(folder))
                    if (!known.Contains(Plain(item)) || !File.Exists(item))
                        throw new IOException("项目目录里有其他文件，请先在资源管理器中检查。");
                recycle(folder);
                if (ActiveId() == project.Id) MeetingFiles.WriteText(choice, "");
            }
        }
    }
}
