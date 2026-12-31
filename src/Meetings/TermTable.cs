using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Huiyi
{
    internal sealed class TermHit
    {
        internal MeetingTurn Turn;
        internal int Offset, Number;
        internal Action Changed;
        private bool use;
        public bool Use
        {
            get { return use; }
            set { if (use!=value) { use=value; if (Changed!=null) Changed(); } }
        }
        public bool Editable { get { return !Turn.ManuallyConfirmed; } }
        public string Key { get { return Turn.Id + ":" + Offset; } }
        internal int Length;
        public string Caption
        {
            get
            {
                string raw = Turn.RawText ?? Turn.Text;
                int start=Math.Max(0,Offset-68), end=Math.Min(raw.Length,Offset+Length+68);
                return Turn.TimeLabel + (Editable ? "" : "   已人工确认整句") + "    " + (start>0 ? "…" : "") +
                    raw.Substring(start,Offset-start)+"【"+raw.Substring(Offset,Length)+"】"+
                    raw.Substring(Offset+Length,end-Offset-Length)+(end<raw.Length ? "…" : "");
            }
        }
    }

    internal sealed class TermRow
    {
        public string Heard { get; set; }
        public string Advice { get; set; }
        internal Action Changed;
        private string correction;
        public string Correction
        {
            get { return correction; }
            set { if (correction!=value) { correction=value; if (Changed!=null) Changed(); } }
        }
        public List<TermHit> Hits { get; set; }
        public string CountText { get { return Hits.Count + " 处"; } }
    }

    // The sheet is a draft. Only TermFinding.Manual entries saved in the transcript are authoritative.
    internal sealed class TermTable
    {
        internal sealed class SavedPair
        {
            public string Heard { get; set; }
            public string Correction { get; set; }
            public string[] Skipped { get; set; }
        }
        internal sealed class SavedSheet
        {
            public string Source { get; set; }
            public List<SavedPair> Rows { get; set; }
        }

        internal readonly List<TermRow> Rows = new List<TermRow>();
        private readonly MeetingArchive archive;
        private readonly string path, source;
        private string saved;
        internal bool HasSaved { get; private set; }
        private MeetingTranscript draft;
        private readonly HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);

        internal TermTable(MeetingArchive archive)
        {
            this.archive = archive;
            draft = archive.Transcript;
            path = Path.Combine(archive.Folder, "术语对照表.json");
            source = MeetingFiles.Digest(MeetingFiles.Encode(draft.Turns.Select(t => new {t.Id,t.Track,t.StartMs,t.EndMs,raw=t.RawText ?? t.Text}).ToArray()));
            if (File.Exists(path))
            {
                var sheet = MeetingFiles.Read<SavedSheet>(path);
                if (sheet == null || sheet.Rows == null) throw new MeetingError("术语对照表无法读取，请检查本场会议目录。");
                if (sheet.Source == source)
                {
                    foreach (var pair in sheet.Rows)
                    {
                        var row = Add(pair.Heard);
                        if (row == null) continue;
                        row.Correction = pair.Correction ?? "";
                        foreach (var hit in row.Hits)
                            if (pair.Skipped != null && pair.Skipped.Contains(hit.Key)) hit.Use = false;
                    }
                }
            }
            if (draft.Proof != null)
            {
                foreach (var group in draft.Proof.Findings.GroupBy(f=>f.Heard))
                {
                    var row = Add(group.Key);
                    bool fromSheet=row==null;
                    if (fromSheet) row=Rows.FirstOrDefault(r=>r.Heard==group.Key);
                    if (row == null) continue;
                    var appliedWord=group.FirstOrDefault(f=>f.Applied && !f.Manual);
                    if (appliedWord!=null) row.Advice="已沿用 "+appliedWord.Term+"  ·  填原词可恢复";
                    else if (group.Any(f=>!f.Applied && !String.IsNullOrEmpty(f.Term))) row.Advice="候选 "+group.First(f=>!f.Applied && !String.IsNullOrEmpty(f.Term)).Term;
                    if (fromSheet) continue;
                    var applied = group.Where(f=>f.Manual).ToList();
                    if (applied.Count == 0) continue;
                    row.Correction = applied[0].Term;
                    foreach (var hit in row.Hits)
                        hit.Use = hit.Editable && applied.Any(f => f.Id==hit.Turn.Id && f.Occurrence==hit.Number && f.Term==row.Correction);
                }
            }
            var codes = new Regex(@"(?<![a-zA-Z0-9])(?:[A-Z]\s+){1,6}[A-Z](?![a-zA-Z0-9])|(?<![a-zA-Z0-9])[a-zA-Z0-9]+(?:[._/-][a-zA-Z0-9]+)*(?![a-zA-Z0-9])");
            foreach (var code in draft.Turns.SelectMany(t=>codes.Matches(t.RawText ?? t.Text).Cast<Match>())
                .Select(m=>m.Value).Where(s=>s.Length>1 && s.Length<=40 && (s.Count(Char.IsUpper)>=2 ||
                    (s.Any(Char.IsDigit) && s.Any(Char.IsLetter)))).GroupBy(s=>s)
                .OrderByDescending(g=>g.Count()).Take(160)) Add(code.Key);
            saved = Encode();
            HasSaved = File.Exists(path) && File.ReadAllText(path)==saved;
        }

        internal static bool WordChar(char c) { return c < 128 && Char.IsLetterOrDigit(c); }

        internal static bool Whole(string text, string word, int index)
        {
            int end = index + word.Length;
            return !(index>0 && WordChar(text[index-1]) && WordChar(word[0])) &&
                !(end<text.Length && WordChar(text[end]) && WordChar(word[word.Length-1]));
        }

        internal TermRow Add(string heard)
        {
            heard = (heard ?? "").Trim();
            if (heard.Length==0 || heard.Length>120 || heard.Any(Char.IsControl) || !seen.Add(heard)) return null;
            var row = new TermRow {Heard=heard, Correction="", Hits=new List<TermHit>()};
            foreach (var turn in draft.Turns)
            {
                string text = turn.RawText ?? turn.Text;
                int number=0, pos=0;
                while ((pos=text.IndexOf(heard,pos,StringComparison.Ordinal))>=0)
                {
                    number++;
                    if (Whole(text,heard,pos))
                        row.Hits.Add(new TermHit {Turn=turn, Offset=pos, Length=heard.Length, Number=number, Use=!turn.ManuallyConfirmed});
                    pos+=heard.Length;
                }
            }
            if (row.Hits.Count==0) return null;
            Rows.Add(row);
            return row;
        }

        private string Encode()
        {
            return MeetingFiles.Encode(new SavedSheet {Source=source, Rows=Rows.Select(r=>new SavedPair {
                Heard=r.Heard, Correction=(r.Correction ?? "").Trim(), Skipped=r.Hits.Where(h=>!h.Use).Select(h=>h.Key).ToArray()
            }).ToList()});
        }

        internal bool Dirty { get { return saved != Encode(); } }

        internal void Save()
        {
            if (archive.Transcript != draft) throw new MeetingError("逐字稿已经变化，请重新打开术语对照表。");
            string text = Encode();
            archive.WriteChanged(path, text);
            saved = text;
            HasSaved = true;
        }

        internal static int Offset(string original, TermFinding f)
        {
            int offset=0;
            if (f.Occurrence<=0 || String.IsNullOrEmpty(f.Heard)) throw new MeetingError("无法定位旧版校对记录，未修改稿件。");
            for (int i=0; i<f.Occurrence; i++)
            {
                offset=original.IndexOf(f.Heard,offset,StringComparison.Ordinal);
                if (offset<0) throw new MeetingError("校对记录与原稿不一致，未修改稿件。");
                if (i+1<f.Occurrence) offset+=f.Heard.Length;
            }
            return offset;
        }

        internal static bool Intersects(TermFinding a, TermFinding b)
        {
            return a.Id == b.Id && a.Offset < b.Offset+b.Heard.Length && b.Offset < a.Offset+a.Heard.Length;
        }

        internal static string Render(string raw, IEnumerable<TermFinding> changes)
        {
            foreach (var change in changes.Where(f=>f.Applied).OrderByDescending(f=>f.Offset))
                raw = raw.Remove(change.Offset,change.Heard.Length).Insert(change.Offset,change.Term);
            return raw;
        }

        internal int Apply(bool localOnly=false)
        {
            if (Dirty || !File.Exists(path) || File.ReadAllText(path)!=saved)
                throw new MeetingError("请先保存对照表，再更新逐字稿。");
            if (archive.Transcript != draft) throw new MeetingError("逐字稿已经变化，请重新打开术语对照表。");
            var old = draft.Proof;
            var findings = old == null ? new List<TermFinding>() : old.Findings.ToList();
            var original = draft.Turns.ToDictionary(t=>t.Id);
            var edits = new List<TermFinding>();
            foreach (var row in Rows)
            {
                string term = (row.Correction ?? "").Trim();
                if (term.Length==0) continue;
                if (term.Length>120 || term.Any(Char.IsControl)) throw new MeetingError("请检查「"+row.Heard+"」的正确写法。");
                foreach (var hit in row.Hits.Where(h=>h.Use && h.Editable))
                {
                    var edit = new TermFinding {Id=hit.Turn.Id, Offset=hit.Offset, Heard=row.Heard, Occurrence=hit.Number,
                        Applied=true, Manual=true, Term=term, ThisMeetingOnly=localOnly, Evidence="本场术语对照表", Reason="人工指定写法"};
                    edits.Add(edit);
                }
            }
            var changed = new Dictionary<string,MeetingTurn>();
            int count=0;
            foreach (var group in edits.GroupBy(e=>e.Id))
            {
                var turn = original[group.Key];
                if (turn.ManuallyConfirmed) continue;
                string raw=turn.RawText ?? turn.Text;
                var prior=findings.Where(f=>f.Id==turn.Id).ToList();
                foreach (var f in prior) f.Offset=Offset(raw,f);
                var ordered=group.OrderBy(e=>e.Offset).ToList();
                for (int i=1; i<ordered.Count; i++)
                    if (Intersects(ordered[i-1],ordered[i]))
                        throw new MeetingError(turn.TimeLabel+" 的「"+ordered[i-1].Heard+"」与「"+ordered[i].Heard+"」重叠，请只选其中一个。");
                var updates=ordered.Where(e=>!prior.Any(f=>f.Manual && f.Offset==e.Offset && f.Heard==e.Heard && f.Term==e.Term)).ToList();
                if (updates.Count==0) continue;
                if (Render(raw,prior)!=turn.Text)
                    throw new MeetingError(turn.TimeLabel+" 的现稿与校对记录不一致，已停止更新，请先核对这段原话。");
                findings.RemoveAll(f=>f.Id==turn.Id && updates.Any(e=>Intersects(e,f)));
                findings.AddRange(updates);
                var updated=turn.Copy();
                updated.Text=Render(raw,findings.Where(f=>f.Id==turn.Id));
                changed.Add(turn.Id,updated);
                count+=updates.Count;
            }
            if (count==0) return 0;
            var review = new TerminologyReview {
                Provider=old==null ? "人工" : old.Provider, Model=old==null ? "术语对照" : old.Model,
                ManualOnly=old==null || old.ManualOnly, Glossary=old==null ? archive.ReadGlossary() : old.Glossary,
                ContextStamp=old==null ? null : old.ContextStamp, Recognized=old==null ? null : old.Recognized,
                Findings=findings.OrderBy(f=>original[f.Id].StartMs).ThenBy(f=>f.Offset).ToList()
            };
            archive.SaveTranscript(new MeetingTranscript {
                Revision=checked(draft.Revision+1), Engine=draft.Engine, Speakers=draft.Speakers,
                LegacySource=draft.LegacySource, Proof=review, Turns=draft.Turns.Select(t=>changed.ContainsKey(t.Id) ? changed[t.Id] : t).ToList()
            });
            draft=archive.Transcript;
            foreach (var hit in Rows.SelectMany(r=>r.Hits))
                if (changed.ContainsKey(hit.Turn.Id)) hit.Turn=changed[hit.Turn.Id];
            return count;
        }
    }
}
