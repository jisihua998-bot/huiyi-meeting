using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Huiyi
{
    internal static class MeetingLibraries
    {
        private const string Locations = "旧资料库.json";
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
            if (String.IsNullOrEmpty(other) || String.Equals(library, other, StringComparison.OrdinalIgnoreCase)) return;
            var locations = new HashSet<string>(Remembered(library),StringComparer.OrdinalIgnoreCase);
            if (locations.Add(other))
            {
                Directory.CreateDirectory(library);
                MeetingFiles.WriteText(Path.Combine(library, Locations), MeetingFiles.Encode(locations.ToArray()));
            }
        }
        internal static List<MeetingEntry> List(string library)
        {
            var paths = new HashSet<string>(Remembered(library), StringComparer.OrdinalIgnoreCase) {library};
            var product = Directory.GetParent(library);
            // Windows extraction can leave one extra enclosing directory around a migration bundle.
            if (product != null && product.Parent != null && product.Name.StartsWith("会译-", StringComparison.Ordinal))
            {
                var home = product.Parent;
                if (home.Parent != null && home.Name.Replace("-Windows-x64-迁移包","-迁移包") == product.Name)
                    home = home.Parent;
                DirectoryInfo[] siblings;
                try { siblings = home.GetDirectories("会译-*-迁移包"); }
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
            foreach (string path in paths)
            {
                if (String.IsNullOrWhiteSpace(path)) continue;
                try { records.AddRange(MeetingArchive.List(path)); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (ArgumentException) { }
            }
            return records.OrderByDescending(m => m.Manifest.Started, StringComparer.Ordinal).ToList();
        }
    }
}
