using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Huiyi
{
    internal sealed class MeetingMinutes
    {
        internal static readonly string[] Categories = new string[4] { "topic", "decision", "action", "question" };

        private static readonly string[] Headings = new string[4] { "议题", "决定", "行动项", "待确认问题" };

        internal const int TopicFormat = 2;
        public int FormatVersion { get; set; }
        public string Title { get; set; }
        public string Overview { get; set; }
        public string Provider { get; set; }

        public string Model { get; set; }

        public string Generated { get; set; }

        public int TranscriptRevision { get; set; }
        public bool FromReviewedDraft { get; set; }
        public int SkippedNotes { get; set; }
        public string ProjectName { get; set; }
        public string KnowledgeStamp { get; set; }

        public List<MinuteItem> Items { get; set; }

        internal static string Heading(string category)
        {
            int num = Array.IndexOf(Categories, category);
            if (num < 0)
            {
                return "记录";
            }
            return Headings[num];
        }

        internal static string Describe(MinuteItem item)
        {
            if (item.Category != "action")
            {
                return item.Text;
            }
            return item.Text + (String.IsNullOrWhiteSpace(item.Owner) ? "" : "  ·  负责人 " + item.Owner)
                + (String.IsNullOrWhiteSpace(item.Due) ? "" : "  ·  期限 " + item.Due);
        }

        internal void Save(MeetingArchive archive)
        {
            if (archive.Knowledge!=null)
            {
                archive.Knowledge.Check();
                if ((KnowledgeStamp ?? "")!=archive.Knowledge.Stamp) throw new MeetingError("资料版本已变更，请重新生成纪要。");
            }
            if (!FromReviewedDraft || archive.Transcript == null || archive.Transcript.Proof == null
                || archive.Transcript.Revision != TranscriptRevision || archive.Transcript.Proof.Glossary != archive.ReadGlossary())
                throw new MeetingError("校对稿版本已变化，请使用当前校对稿重新生成纪要。");
            MeetingFiles.WriteText(JsonPath(archive, Provider), MeetingFiles.Encode(this));
            Publish(archive);
        }

        internal void Publish(MeetingArchive archive)
        {
            var byId = archive.Transcript.Turns.ToDictionary(t => t.Id);
            string content = FormatVersion >= TopicFormat ? TopicMarkdown(archive, byId, "../") : LegacyMarkdown(archive, byId);
            archive.PublishDraft(DraftName(Provider), content);
            string legacy = Path.Combine(archive.Folder, "会议纪要-" + FileLabel(Provider) + ".md");
            if (File.Exists(legacy))
                archive.WriteChanged(legacy, FormatVersion >= TopicFormat ? TopicMarkdown(archive, byId, "./") : content);
        }

        internal IEnumerable<IGrouping<string, MinuteItem>> Sections()
        {
            return Items.GroupBy(i => i.Section).OrderBy(g => g.Key == "会后安排" ? 1 : 0);
        }

        internal static string TimeRanges(IEnumerable<MeetingTurn> turns)
        {
            var spans = new List<string>();
            long start = -1, end = -1;
            foreach (var turn in turns.OrderBy(t => t.StartMs).ThenBy(t => t.EndMs))
            {
                if (start >= 0 && turn.StartMs > end)
                {
                    spans.Add(MeetingFiles.Time(start) + "–" + MeetingFiles.Time(end));
                    start = -1;
                }
                if (start < 0) start = turn.StartMs;
                end = Math.Max(end, turn.EndMs);
            }
            if (start >= 0) spans.Add(MeetingFiles.Time(start) + "–" + MeetingFiles.Time(end));
            return String.Join("、", spans);
        }

        private string TopicMarkdown(MeetingArchive archive, Dictionary<string, MeetingTurn> byId, string audioRoot)
        {
            var output = new StringBuilder().Append("# ").AppendLine(String.IsNullOrWhiteSpace(Title) ? archive.Manifest.Title + "会议纪要" : Title).AppendLine();
            var manifest = archive.Manifest;
            DateTimeOffset started;
            if (DateTimeOffset.TryParse(manifest.Started, out started))
                output.Append(manifest.Tracks.Any(t => t.Id == "file") ? "导入时间  " : "录音时间  ").Append(started.ToString("yyyy-MM-dd HH:mm")).Append("　　");
            output.Append("录音时长  ").AppendLine(MeetingFiles.Time(manifest.DurationMs));
            if (!String.IsNullOrWhiteSpace(ProjectName)) output.Append("关联项目  ").AppendLine(ProjectName);
            if (SkippedNotes>0) output.Append("有 ").Append(SkippedNotes).AppendLine(" 条文件引用未通过核对，已略过。");
            var parts = manifest.Tracks.SelectMany(track => archive.Parts(track.Id)).ToList();
            output.Append("文中时间段从录音开头起算，对应各事项引用的转写片段。");
            if (parts.Count == 1)
                output.Append(" [打开录音](").Append(audioRoot).Append(Path.GetFileName(parts[0].Path)).Append(")");
            else if (parts.Count > 1) output.Append(" [打开录音所在目录](").Append(audioRoot).Append(")");
            output.AppendLine().AppendLine();
            if (!String.IsNullOrWhiteSpace(Overview)) output.AppendLine(Overview).AppendLine();
            if (Items.Count == 0) output.AppendLine("这段发言未提取到有原文依据的事项。").AppendLine();
            foreach (var section in Sections())
            {
                output.Append("## ").AppendLine(section.Key).AppendLine();
                foreach (var subsection in section.GroupBy(i => i.Subsection ?? ""))
                {
                    if (subsection.Key.Length > 0) output.Append("### ").AppendLine(subsection.Key).AppendLine();
                    foreach (var item in subsection)
                    {
                        output.Append("**").Append(item.Label).Append("**　")
                            .AppendLine(TimeRanges(item.Sources.Select(id => byId[id]))).AppendLine();
                        output.AppendLine(Describe(item)).AppendLine();
                        if (item.Documents!=null)
                            foreach (var note in item.Documents) note.Publish(archive,byId[note.Turn],output,audioRoot);
                    }
                }
            }
            return output.Append("---").AppendLine().Append("听写  ").Append(archive.Transcript.Engine)
                .Append("　校对稿版本 ").Append(TranscriptRevision).Append("　纪要  ").Append(Provider).Append(" / ").AppendLine(Model).ToString();
        }

        private string LegacyMarkdown(MeetingArchive archive, Dictionary<string, MeetingTurn> byId)
        {
            StringBuilder stringBuilder = new StringBuilder().Append("# ").Append(archive.Manifest.Title).AppendLine(" · 会后纪要")
                .AppendLine();
            stringBuilder.Append(Provider).Append(" · ").Append(Model)
                .Append(" · 校对稿版本 ")
                .AppendLine(TranscriptRevision.ToString());
            stringBuilder.Append("听写来源  ").AppendLine(archive.Transcript.Engine);
            if (Items.Count == 0) stringBuilder.AppendLine().AppendLine("这段发言未提取到有原文依据的事项。");
            string[] categories = Categories;
            foreach (string category in categories)
            {
                if (!Items.Any(item => item.Category == category)) continue;
                stringBuilder.AppendLine().Append("## ").AppendLine(Heading(category))
                    .AppendLine();
                List<MinuteItem> items = Items;
                Func<MinuteItem, bool> predicate = (MinuteItem item) => item.Category == category;
                List<MinuteItem> list = items.Where(predicate).ToList();
                foreach (MinuteItem item in list)
                {
                    string value = string.Join("、", item.Sources.Select((string id) => byId[id].TimeLabel + " " + id));
                    stringBuilder.Append("- ").Append(Describe(item).Replace("\r", "").Replace("\n", " ")).Append(" 〔")
                        .Append(value)
                        .AppendLine("〕");
                }
            }
            return stringBuilder.ToString();
        }

        internal static MeetingMinutes Load(MeetingArchive archive, string provider)
        {
            string path = JsonPath(archive, provider);
            if (!File.Exists(path))
            {
                return null;
            }
            MeetingMinutes result;
            try { result = MeetingFiles.Read<MeetingMinutes>(path); }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
            if (result == null || result.Items == null || result.Items.Any(i => i == null || i.Sources == null))
                return null;
            if (result.FromReviewedDraft && archive.Transcript != null && result.TranscriptRevision == archive.Transcript.Revision)
            {
                var ids = new HashSet<string>(archive.Transcript.Turns.Select(t => t.Id));
                if (result.Items.Any(i => i.Sources.Any(id => !ids.Contains(id)))) return null;
                foreach (var item in result.Items.Where(i=>i.Documents!=null))
                    item.Documents.RemoveAll(n=>n==null || n.Document==null || !item.Sources.Contains(n.Turn));
            }
            return result;
        }

        internal static string DraftName(string provider)
        {
            return "03-会议纪要-" + FileLabel(provider) + ".md";
        }

        private static string JsonPath(MeetingArchive archive, string provider)
        {
            return Path.Combine(archive.Folder, "minutes-" + FileLabel(provider) + ".json");
        }

        private static string FileLabel(string provider)
        {
            if (!(provider == "DeepSeek"))
            {
                return "GPT";
            }
            return "DeepSeek";
        }
    }
}
