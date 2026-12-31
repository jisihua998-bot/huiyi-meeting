using System;
using System.Collections.Generic;
using System.ComponentModel;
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

    internal sealed class TermRow : INotifyPropertyChanged
    {
        public string Heard { get; set; }
        public event PropertyChangedEventHandler PropertyChanged;
        internal bool Automatic=true;
        internal bool HasAppliedSpelling;
        internal string ClusterHint="";
        internal bool Separate;
        internal TermCluster Cluster;
        public string GroupTitle { get; private set; }
        public string GroupCount { get; private set; }
        public bool Grouped { get { return Cluster!=null && Cluster.Members.Count>1; } }
        internal void SetHeading(string title,string count)
        {
            GroupTitle=title;
            GroupCount=count;
            if (PropertyChanged!=null) PropertyChanged(this,new PropertyChangedEventArgs(""));
        }
        internal bool Prefill(string word)
        {
            if (!Automatic || correction==word) return false;
            correction=word;
            if (PropertyChanged!=null) PropertyChanged(this,new PropertyChangedEventArgs("Correction"));
            return true;
        }
        internal Action Changed;
        private string correction;
        public string Correction
        {
            get { return correction; }
            set
            {
                if (correction==value) return;
                Automatic=false;
                correction=value;
                if (PropertyChanged!=null) PropertyChanged(this,new PropertyChangedEventArgs("Correction"));
                if (Changed!=null) Changed();
            }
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
            // Missing on older sheets. Only their non-empty values were user input.
            public bool? Automatic { get; set; }
            public string Cluster { get; set; }
            public bool Separate { get; set; }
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
        private readonly Dictionary<string,BankTerm> spellings;
        private string saved;
        internal bool HasSaved { get; private set; }
        private MeetingTranscript draft;
        private readonly HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);

        internal TermTable(MeetingArchive archive)
        {
            this.archive = archive;
            draft = archive.Transcript;
            spellings=archive.Knowledge==null ? new Dictionary<string,BankTerm>() :
                MeetingKnowledge.Spellings(archive.Knowledge.Terms.Where(t=>t.Active));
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
                        row.ClusterHint=pair.Cluster ?? "";
                        row.Separate=pair.Separate;
                        if (pair.Automatic ?? String.IsNullOrWhiteSpace(pair.Correction))
                            Recommend(row,pair.Correction);
                        else
                        {
                            row.Correction=pair.Correction ?? "";
                            row.Automatic=false;
                        }
                        foreach (var hit in row.Hits)
                            if (pair.Skipped != null && pair.Skipped.Contains(hit.Key)) hit.Use = false;
                    }
                }
            }
            if (draft.Proof != null)
            {
                foreach (var group in draft.Proof.Findings.GroupBy(f=>f.Heard))
                {
                    var row=Add(group.Key) ?? Rows.FirstOrDefault(r=>r.Heard==group.Key);
                    if (row==null || !row.Automatic) continue;
                    var manual=group.Where(f=>f.Manual && f.Applied).ToList();
                    if (manual.Count>0)
                    {
                        row.Correction=manual[0].Term;
                        row.Automatic=false;
                        foreach (var hit in row.Hits)
                            hit.Use=hit.Use && manual.Any(f=>f.Id==hit.Turn.Id && f.Occurrence==hit.Number && f.Term==row.Correction);
                        continue;
                    }
                    var applied=group.Where(f=>f.Applied).ToList();
                    var choices=(applied.Count>0 ? applied.AsEnumerable() : group)
                        .Where(f=>Accepts(row.Heard,f.Term)).GroupBy(f=>f.Term)
                        .OrderByDescending(g=>g.Count()).Select(g=>g.Key).ToList();
                    if (applied.Count>0)
                    {
                        row.HasAppliedSpelling=true;
                        row.Prefill(choices.FirstOrDefault() ?? row.Heard);
                        // Preserve different spellings for separate occurrences of a homonym.
                        foreach (var hit in row.Hits)
                            if (applied.Any(f=>f.Id==hit.Turn.Id && f.Occurrence==hit.Number && f.Term!=row.Correction))
                                hit.Use=false;
                    }
                    else if (row.Correction==row.Heard) Recommend(row,choices.FirstOrDefault());
                }
                if (draft.Proof.Recognized!=null)
                    foreach (var term in draft.Proof.Recognized.Where(t=>t!=null)) Add(term.Word);
            }
            var codes = new Regex(@"(?<![a-zA-Z0-9])(?:[A-Z]\s+){1,6}[A-Z](?![a-zA-Z0-9])|(?<![a-zA-Z0-9])[a-zA-Z0-9]+(?:[._/-][a-zA-Z0-9]+)*(?![a-zA-Z0-9])");
            foreach (var code in draft.Turns.SelectMany(t=>codes.Matches(t.RawText ?? t.Text).Cast<Match>())
                .Select(m=>m.Value).Where(s=>s.Length>1 && s.Length<=40 && (s.Count(Char.IsUpper)>=2 ||
                    (s.Any(Char.IsDigit) && s.Any(Char.IsLetter)))).GroupBy(s=>s)
                .OrderByDescending(g=>g.Count()).Take(160)) Add(code.Key);
            Regroup();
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
            var row = new TermRow {Heard=heard, Hits=new List<TermHit>()};
            BankTerm known;
            row.Prefill(spellings.TryGetValue(heard,out known) && Accepts(heard,known.Word) ? known.Word : heard);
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

        private bool Accepts(string heard,string term)
        {
            return !String.IsNullOrWhiteSpace(term) && !term.Any(Char.IsControl) && term.Any(Char.IsLetter) &&
                heard.Any(Char.IsLetter) && TerminologyClient.SafeReplacement(heard,term) &&
                (archive.Knowledge==null || archive.Knowledge.MayAdopt(heard,term));
        }

        internal bool Recommend(TermRow row,string term)
        {
            if (!row.Automatic || row.HasAppliedSpelling || !Accepts(row.Heard,term)) return false;
            BankTerm known;
            if (spellings.TryGetValue(row.Heard,out known) && known.Level==TermLevel.Fixed) return false;
            if (term==row.Heard && row.Correction!=row.Heard) return false;
            return row.Prefill(term);
        }

        internal void Regroup()
        {
            TermCluster.Arrange(Rows,archive.Knowledge==null ? Enumerable.Empty<BankTerm>() : archive.Knowledge.Terms);
        }

        internal int Unify(TermRow source)
        {
            string value=(source.Correction ?? "").Trim();
            if (value.Length==0 || !source.Grouped) return 0;
            var targets=source.Cluster.Members.Where(row=>row!=source && row.Automatic && row.Correction!=value &&
                row.Hits.Any(h=>h.Use && h.Editable) && Accepts(row.Heard,value)).ToList();
            foreach (var row in targets) row.Correction=value;
            return targets.Count;
        }

        private string Encode()
        {
            return MeetingFiles.Encode(new SavedSheet {Source=source, Rows=Rows.Select(r=>new SavedPair {
                Heard=r.Heard, Correction=(r.Correction ?? "").Trim(), Automatic=r.Automatic,
                Cluster=r.ClusterHint, Separate=r.Separate, Skipped=r.Hits.Where(h=>!h.Use).Select(h=>h.Key).ToArray()
            }).ToList()});
        }

        internal bool Dirty { get { return saved != Encode(); } }

        internal void Save()
        {
            if (archive.Transcript != draft) throw new MeetingError("逐字稿已经变化，请重新打开术语对照表。");
            Regroup();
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

        // Prefills are suggestions, not user confirmations. An unchanged fallback cannot undo the reviewed text.
        private List<TermFinding> Plan(bool localOnly)
        {
            var prior=draft.Proof==null ? new List<TermFinding>() : draft.Proof.Findings;
            var byId=prior.ToLookup(f=>f.Id);
            var located=new HashSet<string>();
            var edits = new List<TermFinding>();
            foreach (var row in Rows)
            {
                string term = (row.Correction ?? "").Trim();
                if (term.Length==0 || (row.Automatic && (term==row.Heard || !Accepts(row.Heard,term)))) continue;
                if (term.Length>120 || term.Any(Char.IsControl)) throw new MeetingError("请检查「"+row.Heard+"」的正确写法。");
                foreach (var hit in row.Hits.Where(h=>h.Use && h.Editable))
                {
                    var edit = new TermFinding {Id=hit.Turn.Id, Offset=hit.Offset, Heard=row.Heard, Occurrence=hit.Number,
                        Applied=true, Manual=!row.Automatic, Term=term, ThisMeetingOnly=localOnly,
                        Evidence="本场术语对照表", Reason=row.Automatic ? "沿用推荐写法" : "人工指定写法"};
                    if (byId[edit.Id].Any(f=>f.Manual && f.Heard==edit.Heard && f.Occurrence==edit.Occurrence && f.Term==term)) continue;
                    if (row.Automatic)
                    {
                        var raw=hit.Turn.RawText ?? hit.Turn.Text;
                        if (located.Add(edit.Id))
                            foreach (var existing in byId[edit.Id]) existing.Offset=Offset(raw,existing);
                        if (byId[edit.Id].Any(f=>Intersects(edit,f) && (f.Applied || f.Heard!=edit.Heard))) continue;
                    }
                    edits.Add(edit);
                }
            }
            // Explicit edits win over overlapping suggestions. Two explicit edits are checked in Apply.
            var planned=new List<TermFinding>();
            foreach (var group in edits.GroupBy(f=>f.Id))
            {
                var here=group.Where(f=>f.Manual).ToList();
                foreach (var guess in group.Where(f=>!f.Manual).OrderByDescending(f=>f.Heard.Length))
                    if (!here.Any(f=>Intersects(f,guess))) here.Add(guess);
                planned.AddRange(here);
            }
            return planned;
        }

        internal int PendingCount { get { return Plan(false).Count; } }

        internal int Apply(bool localOnly=false)
        {
            if (Dirty || !File.Exists(path) || File.ReadAllText(path)!=saved)
                throw new MeetingError("请先保存对照表，再更新逐字稿。");
            if (archive.Transcript != draft) throw new MeetingError("逐字稿已经变化，请重新打开术语对照表。");
            var old = draft.Proof;
            var findings = old == null ? new List<TermFinding>() : old.Findings.ToList();
            var original = draft.Turns.ToDictionary(t=>t.Id);
            var edits=Plan(localOnly);
            var changed = new Dictionary<string,MeetingTurn>();
            int count=0;
            foreach (var group in edits.GroupBy(e=>e.Id))
            {
                var turn = original[group.Key];
                if (turn.ManuallyConfirmed) continue;
                string raw=turn.RawText ?? turn.Text;
                var prior=findings.Where(f=>f.Id==turn.Id).ToList();
                foreach (var f in prior) f.Offset=Offset(raw,f);
                var updates=group.OrderBy(e=>e.Offset).ToList();
                for (int i=1; i<updates.Count; i++)
                    if (Intersects(updates[i-1],updates[i]))
                        throw new MeetingError(turn.TimeLabel+" 的「"+updates[i-1].Heard+"」与「"+updates[i].Heard+"」重叠，请只选其中一个。");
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
            foreach (var row in Rows)
                if (row.Automatic && edits.Any(e=>e.Heard==row.Heard)) row.HasAppliedSpelling=true;
            foreach (var hit in Rows.SelectMany(r=>r.Hits))
                if (changed.ContainsKey(hit.Turn.Id)) hit.Turn=changed[hit.Turn.Id];
            return count;
        }
    }
}
