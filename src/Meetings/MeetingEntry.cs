using System;
using System.IO;
using System.Linq;

namespace Huiyi
{
    internal sealed class MeetingEntry
    {
        internal string Folder;

        internal MeetingManifest Manifest;

        public string Title { get { return Manifest.Title ?? ""; } }
        public string Location { get { return Folder; } }
        public string Source { get { return Manifest.Tracks.Any(t => t.Id == "file") ? "导入录音" : "电脑录音"; } }
        public DateTimeOffset Started
        {
            get
            {
                DateTimeOffset result;
                return DateTimeOffset.TryParse(Manifest.Started, out result) ? result : DateTimeOffset.MinValue;
            }
        }
        public string Date { get { return Started == DateTimeOffset.MinValue ? "—" : Started.ToString("yyyy-MM-dd HH:mm"); } }
        public long DurationMs { get { return Manifest.DurationMs; } }
        public string Duration { get { return DurationMs > 0 && DurationMs < TimeSpan.MaxValue.Ticks / 10000 ? MeetingFiles.Time(DurationMs) : "—"; } }
        public string Stage { get; private set; }
        public long Bytes { get; private set; }
        public string Size { get { return FormatSize(Bytes); } }
        internal string Drafts { get { return Path.Combine(Folder, "稿件"); } }

        internal static string FormatSize(long count)
        {
            if (count < 0) return "—";
            double amount = count;
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            int unit = 0;
            while (amount >= 1024 && unit < units.Length - 1) { amount /= 1024; unit++; }
            return amount.ToString(unit == 0 ? "0" : "0.#") + " " + units[unit];
        }

        // Listing must not open the archive, run recovery or rewrite any drafts.
        internal void Inspect()
        {
            if (!Manifest.Finalized) Stage = "录制中或中断";
            else if (new[] {"GPT","DeepSeek"}.Any(p => File.Exists(Path.Combine(Drafts, MeetingMinutes.DraftName(p)))
                || File.Exists(Path.Combine(Folder, "会议纪要-" + p + ".md")))) Stage = "已生成纪要";
            else if (File.Exists(Path.Combine(Drafts, MeetingArchive.ReviewedDraft))) Stage = "已校对";
            else if (File.Exists(Path.Combine(Folder, "transcript.json"))) Stage = "已转写";
            else Stage = "仅录音";
            try { Bytes = MeetingStorage.Inventory(Folder).OfType<FileInfo>().Sum(f => f.Length); }
            catch (IOException) { Bytes = -1; }
            catch (UnauthorizedAccessException) { Bytes = -1; }
            catch (MeetingError) { Bytes = -1; }
        }

        public string Label
        {
            get
            {
                DateTimeOffset result;
                if (!DateTimeOffset.TryParse(Manifest.Started, out result))
                {
                    return Manifest.Title;
                }
                return result.ToString("yyyy-MM-dd HH:mm") + "  " + Manifest.Title;
            }
        }

        public override string ToString()
        {
            return Label;
        }
    }
}
