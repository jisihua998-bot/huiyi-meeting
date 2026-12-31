using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Huiyi
{
    internal sealed class TermFinding
    {
        public string Id { get; set; }
        public string Heard { get; set; }
        public int Occurrence { get; set; }
        public string Term { get; set; }
        public string Evidence { get; set; }
        public string Reason { get; set; }
        public bool Applied { get; set; }
        public bool Manual { get; set; }
        public bool FromBank { get; set; }
        public bool ThisMeetingOnly { get; set; }
        internal int Offset;
    }

    internal sealed class RecognizedTerm
    {
        public string Word { get; set; }
        public string Translation { get; set; }
    }

    internal sealed class TerminologyReview
    {
        public string Provider { get; set; }
        public string Model { get; set; }
        public string Glossary { get; set; }
        public bool ManualOnly { get; set; }
        public string ContextStamp { get; set; }
        public List<RecognizedTerm> Recognized { get; set; }
        public List<TermFinding> Findings { get; set; }

        internal string Report(MeetingTranscript transcript, string title)
        {
            var byId = transcript.Turns.ToDictionary(t => t.Id);
            var text = new StringBuilder().AppendLine(title + " · 专业用词校对记录").AppendLine()
                .Append(Provider).Append(" · ").Append(Model).Append(" · 逐字稿版本 ").AppendLine(transcript.Revision.ToString());
            if (Findings.Count == 0) text.AppendLine("本轮未标出需要修改或回听的术语。");
            foreach (var f in Findings)
            {
                var turn = byId[f.Id];
                string state = f.Manual ? (f.ThisMeetingOnly ? "人工指定，仅本场" : "人工指定") : f.FromBank ? "已沿用" : f.Applied ? "已校正" : "待回听";
                if (turn.ManuallyConfirmed) state += "，本段已人工确认";
                text.Append("[").Append(turn.TimeLabel).Append("] ").Append(state).Append("  ").Append(f.Heard);
                if (f.Term.Length > 0 && f.Term != f.Heard) text.Append(f.Applied ? " → " : "（候选）").Append(f.Term);
                text.Append("  ").AppendLine(f.Reason);
                if (f.Applied && f.Evidence.Length > 0)
                {
                    MeetingTurn source;
                    text.Append("    依据  ").AppendLine(byId.TryGetValue(f.Evidence, out source)
                        ? source.TimeLabel + " " + source.Id : f.Evidence);
                }
            }
            return text.ToString();
        }
    }
}
