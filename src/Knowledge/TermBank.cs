using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace Huiyi
{
    internal enum TermLevel { Suggested, Fixed, Observed, Disabled }

    internal sealed class BankTerm
    {
        public string Id { get; set; }
        public string Scope { get; set; }
        public string Word { get; set; }
        public string Meaning { get; set; }
        public string Aliases { get; set; }
        public TermLevel Level { get; set; }
        public string Origin { get; set; }
        public bool Edited { get; set; }
        public BankTerm() { Id = Guid.NewGuid().ToString("N"); Scope = Word = Meaning = Aliases = Origin = ""; }
        internal BankTerm Copy() { return (BankTerm)MemberwiseClone(); }
        internal static readonly string[] Levels = { "推荐沿用", "固定用词", "仅记录", "停用" };
        internal bool Active { get { return Level == TermLevel.Fixed || Level == TermLevel.Suggested; } }
        [ScriptIgnore] public string Badge { get { return Levels[(int)Level]; } }
        [ScriptIgnore] public string Summary { get { return Meaning.Length>0 ? Meaning : Aliases.Length>0 ? "易错  "+Aliases : Origin; } }
        internal string Pair { get { return Word + (Meaning.Length == 0 ? "" : " = " + Meaning); } }
        internal IEnumerable<string> Variants
        {
            get { return Aliases.Split(new[]{'|','；',';','\n'}, StringSplitOptions.RemoveEmptyEntries)
                .Select(x=>x.Trim()).Where(x=>x.Length>0 && x!=Word && x!=Meaning).Distinct(StringComparer.Ordinal); }
        }
        internal IEnumerable<string> Patterns { get { return new[]{Word, Meaning}.Concat(Variants).Where(s=>s.Length>0); } }
        internal string Description
        {
            get { return Pair + (Aliases.Length==0 ? "" : "（易错写法 " + Aliases + "）"); }
        }
        public override string ToString() { return Levels[(int)Level] + "    " + Pair; }
    }

    internal sealed class TermMention
    {
        public string TermId { get; set; }
        public string Track { get; set; }
        public string Turn { get; set; }
        public long Start { get; set; }
        public long End { get; set; }
        public string Heard { get; set; }
        public string Used { get; set; }
        internal TermHistory History;
        [ScriptIgnore] public string Meeting { get { return History.Title; } }
        [ScriptIgnore] public string Date { get { DateTimeOffset time; return DateTimeOffset.TryParse(History.Started,out time) ? time.ToString("yyyy-MM-dd HH:mm") : ""; } }
        [ScriptIgnore] public string Detail { get { return MeetingFiles.Time(Start)+"–"+MeetingFiles.Time(End)+"    "+(Track=="file" ? "导入" : Track=="mic" ? "麦克风" : "播放声")+
            "    "+Heard+(Heard==Used ? "" : " → "+Used); } }
        public override string ToString()
        {
            DateTimeOffset time;
            string stamp = DateTimeOffset.TryParse(History.Started,out time) ? time.ToString("yyyy-MM-dd HH:mm") : "";
            return stamp + "    " + History.Title + "    ·    " + MeetingFiles.Time(Start) + "–" + MeetingFiles.Time(End) +
                "    " + Heard + (Heard == Used ? "" : " → " + Used);
        }
    }

    internal sealed class TermHistory
    {
        public string Title { get; set; }
        public string Started { get; set; }
        public List<TermMention> Mentions { get; set; }
        internal static string Key(MeetingManifest manifest)
        {
            return MeetingFiles.Digest(manifest.Started + "|" + String.Join(",",manifest.Tracks.Select(t=>t.Id)));
        }
    }

    internal sealed class TermBank
    {
        private readonly string root, file, history;
        private static readonly object gate = new object();
        private static readonly Regex codes = new Regex(@"(?<![a-zA-Z0-9])[a-zA-Z0-9]+(?:[._/-][a-zA-Z0-9]+)*(?![a-zA-Z0-9])");
        private readonly Preferences prefs;
        private readonly object cacheLock=new object();
        private List<BankTerm> cachedTerms;
        private DateTime cachedTime;
        private string cachedProject;
        internal TermBank(Preferences settings)
        {
            prefs=settings;
            root=Path.Combine(Path.GetDirectoryName(settings.MaterialsRoot),"术语库");
            file=Path.Combine(root,"词条.json");
            history=Path.Combine(root,"提及记录");
        }
        internal List<BankTerm> Read()
        {
            if (!File.Exists(file)) return new List<BankTerm>();
            var list=MeetingFiles.Read<List<BankTerm>>(file);
            if (list==null || list.Any(t=>t==null || String.IsNullOrWhiteSpace(t.Word) || t.Id==null || t.Scope==null ||
                t.Meaning==null || t.Aliases==null || !Enum.IsDefined(typeof(TermLevel),t.Level)))
                throw new MeetingError("术语库无法读取，请检查本地词条文件。");
            return list;
        }
        private void Edit(Action<List<BankTerm>> change)
        {
            lock(gate)
            {
                Directory.CreateDirectory(root);
                using (File.Open(Path.Combine(root,".lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None))
                {
                    var list=Read();
                    string before=MeetingFiles.Encode(list);
                    change(list);
                    string after=MeetingFiles.Encode(list);
                    if (before!=after) MeetingFiles.WriteText(file,after);
                }
            }
        }
        private static BankTerm Find(List<BankTerm> list, string scope, string word)
        {
            return list.FirstOrDefault(x=>x.Scope==scope && String.Equals(x.Word,word,StringComparison.OrdinalIgnoreCase));
        }
        private static bool Valid(string text)
        {
            return !String.IsNullOrWhiteSpace(text) && text.Length<=120 && !text.Any(Char.IsControl) && text.Any(Char.IsLetter);
        }
        internal void Save(BankTerm term, BankTerm before)
        {
            term.Word=term.Word.Trim(); term.Meaning=term.Meaning.Trim();
            if (!Valid(term.Word) || term.Meaning.Length>120 || term.Meaning.Any(Char.IsControl) ||
                term.Variants.Any(x=>!Valid(x)) || term.Aliases.Length>500)
                throw new MeetingError("请输入有效术语和易错写法。单个词最多 120 字。");
            term.Aliases=String.Join("；",term.Variants);
            term.Edited=true;
            term.Origin="术语库编辑";
            Edit(list=>{
                var current=list.FirstOrDefault(x=>x.Id==term.Id);
                if (MeetingFiles.Encode(current)!=MeetingFiles.Encode(before)) throw new MeetingError("词条已变化，请刷新后再保存。");
                var same=Find(list,term.Scope,term.Word);
                if (same!=null && same.Id!=term.Id) throw new MeetingError("此范围已有同名词条，请直接修改已有条目。");
                if (current!=null) list.Remove(current);
                list.Add(term.Copy());
            });
        }
        internal static IEnumerable<BankTerm> Pairs(MaterialProject project)
        {
            if (project==null) yield break;
            foreach (string line in (project.Terms ?? "").Split('\n'))
            {
                var pair=line.Normalize(System.Text.NormalizationForm.FormKC).Split(new[]{'=','\t'},2).Select(x=>x.Trim()).ToArray();
                if (pair.Length!=2 || !Valid(pair[0]) || !Valid(pair[1])) continue;
                yield return new BankTerm {Scope=project.Id, Word=pair[0], Meaning=pair[1], Level=TermLevel.Fixed, Origin="项目中英术语"};
            }
        }
        internal static List<BankTerm> Effective(List<BankTerm> saved, MaterialProject project)
        {
            string scope=project==null ? "" : project.Id;
            var pairs=Pairs(project).Select(p=>{
                var local=Find(saved,scope,p.Word);
                if (local!=null) { p.Id=local.Id; p.Aliases=local.Aliases; }
                return p;
            });
            return saved.Where(t=>t.Scope==scope && t.Edited).Concat(pairs)
                .Concat(saved.Where(t=>t.Scope==scope)).Concat(saved.Where(t=>t.Scope==""))
                .GroupBy(t=>t.Word,StringComparer.OrdinalIgnoreCase).Select(g=>g.First()).ToList();
        }
        internal List<BankTerm> Entries(MaterialProject project) { return Effective(Read(),project); }

        internal static int Locate(string text,string word, int start=0)
        {
            if (String.IsNullOrEmpty(text) || String.IsNullOrWhiteSpace(word)) return -1;
            int i=start;
            while ((i=text.IndexOf(word,i,StringComparison.OrdinalIgnoreCase))>=0)
            {
                if (TermTable.Whole(text,word,i)) return i;
                i+=word.Length;
            }
            return -1;
        }
        internal static List<BankTerm> Match(IEnumerable<BankTerm> terms,string text,int max)
        {
            return terms.Where(t=>t.Active && t.Patterns.Any(w=>Locate(text,w)>=0))
                .OrderByDescending(t=>t.Level==TermLevel.Fixed).ThenByDescending(t=>t.Word.Length).Take(max).ToList();
        }
        // Hover and streaming captions share one read-only snapshot, refreshed after an edit or project switch.
        private List<BankTerm> LiveEntries()
        {
            lock (cacheLock)
            {
                var project=SuggestionPlan.Active(new MaterialLibrary(prefs.MaterialsRoot));
                string stamp=SuggestionPlan.Stamp(project);
                DateTime time=File.GetLastWriteTimeUtc(file);
                if (cachedTerms==null || cachedTime!=time || cachedProject!=stamp)
                {
                    cachedTerms=Entries(project);
                    cachedTime=time;
                    cachedProject=stamp;
                }
                return cachedTerms;
            }
        }
        internal string Hints(string text)
        {
            try
            {
                return String.Join("\n",Match(LiveEntries(),text,12).Select(x=>x.Description));
            }
            catch (Exception) { return ""; } // A damaged optional local dictionary must not block live translation.
        }
        internal string Reading(string sentence, int position)
        {
            try
            {
                foreach (var term in Match(LiveEntries(),sentence,60))
                    foreach (var word in term.Patterns)
                    {
                        int index=0;
                        while ((index=Locate(sentence,word,index))>=0)
                        {
                            if (index<=position && position<index+word.Length) return term.Pair;
                            index+=word.Length;
                        }
                    }
            }
            catch (Exception) { }
            return "";
        }

        internal static IEnumerable<string> Codes(string text)
        {
            return codes.Matches(text).Cast<Match>().Select(m=>m.Value).Where(s=>s.Length>=2 && s.Length<=40 &&
                (s.Count(Char.IsUpper)>=2 || (s.Any(Char.IsDigit) && s.Any(Char.IsLetter))));
        }

        private static BankTerm Learn(List<BankTerm> list,string scope,string word,string alias,string origin,TermLevel level)
        {
            if (!Valid(word)) return null;
            var term=Find(list,scope,word);
            if (term==null)
            {
                term=new BankTerm { Scope=scope, Word=word, Origin=origin, Level=level };
                list.Add(term);
            }
            if (term.Edited || term.Level==TermLevel.Disabled) return term;
            if (level==TermLevel.Fixed || (level==TermLevel.Suggested && term.Level==TermLevel.Observed))
            { term.Level=level; term.Origin=origin; }
            if (Valid(alias) && alias!=word && term.Aliases.Length+alias.Length<490 &&
                !term.Variants.Contains(alias) && TerminologyClient.SafeReplacement(alias,word))
                term.Aliases=String.Join("；",term.Variants.Concat(new[]{alias}));
            return term;
        }

        internal void Index(MeetingArchive archive, MaterialProject project, IEnumerable<string> candidates = null)
        {
            var draft=archive.Transcript;
            if (draft==null) return;
            var scope=project==null ? "" : project.Id;
            var report=new TermHistory {Title=archive.Manifest.Title, Started=archive.Manifest.Started,
                Mentions=new List<TermMention>()};
            var findings=draft.Proof==null ? new List<TermFinding>() : draft.Proof.Findings;
            var byTurn=findings.ToLookup(x=>x.Id);
            string text=String.Join("\n",draft.Turns.Select(t=>(t.RawText ?? t.Text)+"\n"+t.Text));
            var labels=Codes(text).GroupBy(s=>s).OrderByDescending(g=>g.Count()).Take(160).Select(g=>g.Key).ToList();
            string archivePath=Path.Combine(history,TermHistory.Key(archive.Manifest)+".json");
            Edit(list=>{
                foreach (var pair in Pairs(project))
                {
                    if (!pair.Patterns.Any(w=>Locate(text,w)>=0)) continue;
                    var t=Learn(list,scope,pair.Word,null,pair.Origin,TermLevel.Fixed);
                    if (t!=null && !t.Edited) t.Meaning=pair.Meaning;
                }
                foreach (var f in findings.Where(f=>f.Applied && !f.FromBank && !f.ThisMeetingOnly))
                {
                    if (f.Manual)
                        foreach (var old in list.Where(t=>t.Scope==scope && !t.Edited && t.Word!=f.Term && t.Level==TermLevel.Suggested && t.Variants.Contains(f.Heard)))
                            old.Aliases=String.Join("；",old.Variants.Where(w=>w!=f.Heard));
                    Learn(list,scope,f.Term,f.Heard,f.Manual ? "人工对照" : "校对推荐",f.Manual ? TermLevel.Fixed : TermLevel.Suggested);
                }
                Func<string,bool> covered=word=>findings.Any(f=>f.Applied && (f.Heard==word || (f.ThisMeetingOnly && f.Term==word))) ||
                    list.Any(t=>(t.Scope==scope || t.Scope=="") && t.Patterns.Contains(word,StringComparer.OrdinalIgnoreCase));
                if (draft.Proof!=null && draft.Proof.Recognized!=null)
                    foreach (var item in draft.Proof.Recognized)
                    {
                        if (item==null || !Valid(item.Word) || covered(item.Word) || Locate(text,item.Word)<0) continue;
                        var learned=Learn(list,scope,item.Word,null,"校对收录",TermLevel.Suggested);
                        if (learned!=null && !learned.Edited && Valid(item.Translation)) learned.Meaning=item.Translation;
                    }
                if (candidates!=null)
                    foreach (string word in candidates)
                        if (!covered(word) && Locate(text,word)>=0) Learn(list,scope,word,null,"AI 提取",TermLevel.Suggested);
                foreach (string word in labels)
                {
                    if (covered(word)) continue;
                    Learn(list,scope,word,null,"逐字稿缩写",TermLevel.Suggested);
                }
                var disabled=new HashSet<string>(list.Where(t=>t.Level==TermLevel.Disabled).Select(t=>t.Id));
                if (disabled.Count>0 && File.Exists(archivePath))
                    report.Mentions.AddRange(MeetingFiles.Read<TermHistory>(archivePath).Mentions.Where(m=>disabled.Contains(m.TermId)));
                var visible=list.Where(t=>t.Scope==scope || t.Scope=="").OrderByDescending(t=>t.Scope==scope)
                    .GroupBy(t=>t.Word,StringComparer.OrdinalIgnoreCase).Select(g=>g.First())
                    .Where(t=>t.Level!=TermLevel.Disabled && (t.Patterns.Any(w=>Locate(text,w)>=0) || findings.Any(f=>f.Term==t.Word))).ToList();
                foreach (var t in visible)
                {
                    var patterns=t.Patterns.Distinct().ToArray();
                    foreach (var turn in draft.Turns)
                    {
                        string raw=turn.RawText ?? turn.Text;
                        var heard=byTurn[turn.Id].Where(f=>f.Applied && f.Term==t.Word).Select(f=>f.Heard)
                            .Concat(patterns.Where(w=>Locate(raw,w)>=0 || Locate(turn.Text,w)>=0)).Distinct();
                        foreach (string word in heard)
                        {
                            if (word==t.Word && !raw.Contains(word) && byTurn[turn.Id].Any(f=>f.Applied && f.Term==t.Word)) continue;
                            var change=byTurn[turn.Id].FirstOrDefault(f=>f.Applied && f.Heard==word);
                            if (change!=null && change.Term!=t.Word && !change.ThisMeetingOnly) continue;
                            report.Mentions.Add(new TermMention {TermId=t.Id,Track=turn.Track,Turn=turn.Id,Start=turn.StartMs,
                                End=turn.EndMs,Heard=word,Used=change==null ? word : change.Term});
                        }
                    }
                }
            });
            Directory.CreateDirectory(history);
            MeetingFiles.WriteText(archivePath,MeetingFiles.Encode(report));
        }

        internal List<TermMention> Mentions()
        {
            var all=new List<TermMention>();
            if (!Directory.Exists(history)) return all;
            foreach (string path in Directory.GetFiles(history,"*.json"))
            {
                try
                {
                    var data=MeetingFiles.Read<TermHistory>(path);
                    foreach (var mention in data.Mentions) { mention.History=data; all.Add(mention); }
                }
                catch (Exception) { }
            }
            return all.OrderByDescending(m=>m.History.Started).ThenBy(m=>m.Start).ToList();
        }
    }
}
