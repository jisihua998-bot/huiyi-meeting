using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Huiyi
{
    internal sealed class MeetingTranscript
    {
        public int Revision { get; set; }

        public string Engine { get; set; }

        public List<MeetingTurn> Turns { get; set; }

        public List<MeetingSpeaker> Speakers { get; set; }
        public TerminologyReview Proof { get; set; }
        public bool LegacySource { get; set; }

        internal void CaptureSource(bool legacy)
        {
            var names = Speakers.ToDictionary(s => s.Id, s => s.Label);
            foreach (var turn in Turns.Where(t => t.RawText == null))
            {
                turn.RawText = turn.Text;
                turn.RawSpeaker = names[turn.Speaker];
                LegacySource = legacy;
            }
        }

        // A new recognizer can change every turn ID and boundary. Attach each old sentence
        // to one overlapping turn on the same track as reference only, never as an edit.
        internal void ReferencePrevious(MeetingTranscript previous)
        {
            foreach (var track in Turns.GroupBy(t=>t.Track))
            {
                var fresh=track.ToList();
                int cursor=0;
                foreach (var old in previous.Turns.Where(t=>t.Track==track.Key))
                {
                    while (cursor<fresh.Count && fresh[cursor].EndMs<=old.StartMs) cursor++;
                    if (cursor==fresh.Count) break;
                    var turn=fresh[cursor];
                    if (turn.StartMs>=old.EndMs) continue;
                    turn.PriorText=String.IsNullOrEmpty(turn.PriorText) ? old.Text : turn.PriorText+"\n"+old.Text;
                }
            }
        }

        internal IEnumerable<TermFinding> PendingTerms()
        {
            if (Proof == null) return Enumerable.Empty<TermFinding>();
            var confirmed = new HashSet<string>(Turns.Where(t => t.ManuallyConfirmed).Select(t => t.Id));
            return Proof.Findings.Where(f => !f.Applied && !confirmed.Contains(f.Id));
        }

        internal void Validate(MeetingManifest manifest)
        {
            if (Turns == null || Turns.Count == 0)
            {
                throw new MeetingError("这段录音里没有识别到发言。");
            }
            if (Speakers == null)
            {
                throw new InvalidDataException("逐字稿缺少发言人信息。");
            }
            HashSet<string> hashSet = new HashSet<string>(StringComparer.Ordinal);
            foreach (MeetingSpeaker speaker in Speakers)
            {
                if (speaker == null || string.IsNullOrWhiteSpace(speaker.Id) || string.IsNullOrWhiteSpace(speaker.Name) || !hashSet.Add(speaker.Id))
                {
                    throw new InvalidDataException("逐字稿的发言人信息有误。");
                }
            }
            HashSet<string> hashSet2 = new HashSet<string>(StringComparer.Ordinal);
            long num = -1L;
            foreach (MeetingTurn turn in Turns)
            {
                if (turn == null || string.IsNullOrWhiteSpace(turn.Id) || !hashSet2.Add(turn.Id) || string.IsNullOrWhiteSpace(turn.Text) || !hashSet.Contains(turn.Speaker) || !manifest.Tracks.Any((MeetingTrack track) => track.Id == turn.Track) || turn.StartMs < 0 || turn.StartMs < num || turn.EndMs <= turn.StartMs || turn.EndMs > manifest.DurationMs + 1000)
                {
                    throw new InvalidDataException("逐字稿中有无法对应录音的发言片段。");
                }
                num = turn.StartMs;
            }
        }

        internal string PlainText(string title, bool raw = false)
        {
            Dictionary<string, string> dictionary = Speakers.ToDictionary((MeetingSpeaker speaker) => speaker.Id, (MeetingSpeaker speaker) => speaker.Label);
            StringBuilder stringBuilder = new StringBuilder().AppendLine(title).AppendLine();
            var pending = PendingTerms().ToLookup(f => f.Id);
            foreach (MeetingTurn turn in Turns)
            {
                stringBuilder.Append('[').Append(turn.TimeLabel).Append("] ")
                    .Append(raw ? turn.RawSpeaker ?? dictionary[turn.Speaker] : dictionary[turn.Speaker]);
                if (turn.Overlap)
                {
                    stringBuilder.Append("（同时发言）");
                }
                stringBuilder.Append("  ").AppendLine(raw ? turn.RawText ?? turn.Text : turn.Text);
                if (!raw && pending.Contains(turn.Id))
                    stringBuilder.Append("    待回听术语  ").AppendLine(String.Join("、", pending[turn.Id].Select(f => f.Heard).Distinct()));
            }
            return stringBuilder.ToString();
        }
    }
}
