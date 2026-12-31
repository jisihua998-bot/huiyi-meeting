using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Huiyi
{
    internal sealed class MinutesClient
    {
        private readonly Translator api;
        internal readonly TerminologyClient Terminology;
        private readonly int wholeLimit, chapterTurns;
        internal MinutesClient(Translator api) : this(api, 64000, 500) { }
        internal MinutesClient(Translator api, int wholeLimit, int chapterTurns)
        { this.api = api; Terminology = new TerminologyClient(api); this.wholeLimit = wholeLimit; this.chapterTurns = chapterTurns; }

        internal async Task<MeetingMinutes> GenerateAsync(MeetingArchive archive, ApiProfile profile, Action<string> progress, CancellationToken token)
        {
            if (profile.EffectiveKey.Length == 0) throw new MeetingError("请先填写 " + profile.Service + " 密钥。");
            token.ThrowIfCancellationRequested();
            await Terminology.EnsureAsync(archive,profile,progress,token).ConfigureAwait(false);
            return await GenerateReviewedAsync(archive, profile, progress, token).ConfigureAwait(false);
        }

        internal Task<MeetingMinutes> GenerateReviewedAsync(MeetingArchive archive, ApiProfile profile, Action<string> progress, CancellationToken token)
        {
            // Full-text material lookup and revalidation of cached chapters can be CPU-bound, even offline.
            return Task.Run(()=>ComposeAsync(archive,profile,progress,token),token);
        }

        private async Task<MeetingMinutes> ComposeAsync(MeetingArchive archive, ApiProfile profile, Action<string> progress, CancellationToken token)
        {
            profile = profile.ForMeeting();
            var transcript = archive.Transcript;
            if (transcript == null || transcript.Proof == null || transcript.Proof.Glossary != archive.ReadGlossary())
                throw new MeetingError("请先按本场术语表校对逐字稿。");
            var pending = transcript.PendingTerms().ToLookup(f => f.Id, f => f.Heard);
            // Keep accepted guesses usable as spellings, without turning a guess into a new fact.
            var tentative=(transcript.Proof.Findings ?? new List<TermFinding>())
                .Where(f=>f.Applied && !f.Manual && !String.IsNullOrEmpty(f.Term) &&
                    (f.Evidence=="模型推荐，非人工确认" || f.Reason=="沿用推荐写法" ||
                     (f.FromBank && f.Reason=="术语库 · "+BankTerm.Levels[(int)TermLevel.Suggested]) ||
                     (f.Reason ?? "").StartsWith("自动采用推荐写法",StringComparison.Ordinal)))
                .ToLookup(f=>f.Id, f=>f.Term);
            var names = transcript.Speakers.ToDictionary(s => s.Id, s => s.Label);
            var byId = transcript.Turns.ToDictionary(t => t.Id);
            string title = archive.Manifest.Title;
            string cache = Path.Combine(archive.Folder, "纪要分段");
            string all = Original(title, transcript.Turns, names, pending, tentative);
            var knowledge=archive.Knowledge;
            if (knowledge!=null) knowledge.Check();
            Func<IEnumerable<MeetingTurn>,int,MeetingMaterialContext> select=(turns,limit)=>knowledge==null ? null :
                knowledge.Context(String.Join("\n",turns.Select(t=>t.Text)),limit,token);
            MinutesOutline draft;
            var chapterItems = new List<MinuteItem>();
            if (all.Length <= wholeLimit)
                draft = await Request(cache, profile, MinutesPrompts.Whole, all, byId.Keys, "全场纪要", progress, token,
                    materials:select(transcript.Turns,6)).ConfigureAwait(false);
            else
            {
                var batches = Batch(transcript.Turns);
                var drafts = new List<MinutesOutline>();
                for (int i = 0; i < batches.Count; i++)
                {
                    var batch = batches[i];
                    string position = "提取要点 " + (i+1) + " / " + batches.Count;
                    var chapter = await Request(cache, profile, MinutesPrompts.Chapter, Original(title, batch, names, pending, tentative),
                        batch.Select(t => t.Id), position, progress, token, materials:select(batch,4)).ConfigureAwait(false);
                    drafts.Add(chapter);
                    chapterItems.AddRange(chapter.Items);
                }
                // Merge adjacent chapters until one whole-meeting result is left; never publish concatenated drafts.
                do
                {
                    token.ThrowIfCancellationRequested();
                    // Skip empty chapters and carry a lone remainder forward without a redundant API round trip.
                    drafts=drafts.Where(d=>d.Items.Count>0).ToList();
                    if (drafts.Count<=1) break;
                    var next = new List<MinutesOutline>();
                    bool final = drafts.Count <= 4;
                    for (int i = 0; i < drafts.Count; i += 4)
                    {
                        if (i+1==drafts.Count) { next.Add(drafts[i]); continue; }
                        var notes = drafts.Skip(i).Take(4).SelectMany(d => d.Items).ToList();
                        var ids = notes.SelectMany(note => note.Sources).Distinct().OrderBy(id => byId[id].StartMs).ToList();
                        string input = Json.Encode(new {meeting = title, notes = notes.Select(ForReview).ToArray(),
                            evidence = ids.Select(id => new {id, speaker=names[byId[id].Speaker], text=byId[id].Text,
                                pending=pending[id].Distinct().ToArray(), recommended=Recommended(byId[id],tentative)}).ToArray()});
                        string task = MinutesPrompts.Consolidate + (final ? "写全场纪要。" : "写这些相邻部分的综合纪要。");
                        next.Add(await Request(cache, profile, task, input, ids, final ? "全场归纳" : "合并相邻议题",
                            progress, token, materials:select(ids.Select(id=>byId[id]),4)).ConfigureAwait(false));
                    }
                    drafts = next;
                } while (drafts.Count > 1);
                draft = drafts.FirstOrDefault() ?? new MinutesOutline();
            }
            if (draft.Items.Count > 0 || chapterItems.Count > 0)
            {
                var cited = new HashSet<string>(draft.Items.SelectMany(i => i.Sources));
                var extracted = new HashSet<string>(chapterItems.SelectMany(i => i.Sources));
                var nearby = new SortedSet<int>();
                for (int i=0; i<transcript.Turns.Count; i++)
                {
                    if (cited.Contains(transcript.Turns[i].Id))
                        for (int j=Math.Max(0,i-2); j<=Math.Min(transcript.Turns.Count-1,i+2); j++) nearby.Add(j);
                    if (extracted.Contains(transcript.Turns[i].Id)) nearby.Add(i);
                }
                var support = nearby.Select(i => transcript.Turns[i]).ToList();
                string original = all.Length <= wholeLimit ? all : Original(title, support, names, pending, tentative);
                var ids = all.Length <= wholeLimit ? (IEnumerable<string>)byId.Keys : support.Select(t => t.Id);
                var coverage = chapterItems.Select(i => new {section=i.Section, label=i.Label, sources=i.Sources}).ToArray();
                string auditInput = Json.Encode(new {draft=new {title=draft.Title,overview=draft.Overview,items=draft.Items.Select(ForReview).ToArray()}, coverage, original});
                var links=select(all.Length<=wholeLimit ? transcript.Turns : support,10);
                draft = await Request(cache, profile, MinutesPrompts.Audit, auditInput, ids, "核对纪要结论与出处", progress, token, true, pending,links,byId).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            if (archive.Transcript!=transcript || transcript.Proof.Glossary!=archive.ReadGlossary())
                throw new MeetingError("生成期间逐字稿或术语参考已变化，请使用当前校对稿重新生成。");
            if (knowledge!=null) knowledge.Check();
            return new MeetingMinutes {Provider=profile.Service == Provider.DeepSeek ? "DeepSeek" : "GPT", Model=profile.Model,
                Generated=DateTimeOffset.Now.ToString("o"), TranscriptRevision=transcript.Revision, FromReviewedDraft=true,
                FormatVersion=MeetingMinutes.TopicFormat, Title=draft.Title, Overview=draft.Overview, Items=draft.Items,
                SkippedNotes=draft.SkippedNotes, ProjectName=knowledge!=null && knowledge.Linked ? knowledge.Project.Name : null,
                KnowledgeStamp=knowledge==null ? "" : knowledge.Stamp};
        }

        // Use the same field names for input and output. No local rendered documents belong in review requests.
        private static object ForReview(MinuteItem i)
        {
            return new {section=i.Section, subsection=i.Subsection, label=i.Label, category=i.Category, text=i.Text,
                owner=i.Owner, due=i.Due, sources=i.Sources};
        }

        private static string[] Recommended(MeetingTurn turn,ILookup<string,string> tentative)
        {
            if (turn.ManuallyConfirmed) return new string[0];
            return tentative[turn.Id].Where(t=>TermBank.Locate(turn.Text,t)>=0).Distinct().ToArray();
        }

        private static string Original(string title, IEnumerable<MeetingTurn> turns, Dictionary<string,string> names, ILookup<string,string> pending,
            ILookup<string,string> tentative)
        {
            var input = new StringBuilder().AppendLine(title);
            string speaker = null;
            foreach (var turn in turns)
            {
                if (speaker != turn.Speaker) { speaker = turn.Speaker; input.Append("发言来源 ").AppendLine(names[speaker]); }
                input.Append(turn.Id).Append(' ').AppendLine(turn.Text.Replace('\r',' ').Replace('\n',' '));
                var hints=Recommended(turn,tentative);
                if (hints.Length>0) input.Append("  推荐写法（仅供措辞） ").AppendLine(String.Join("、",hints));
                if (pending.Contains(turn.Id)) input.Append("  术语校对标记（待回听，勿作已确认事实） ").AppendLine(String.Join("、", pending[turn.Id].Distinct()));
            }
            return input.ToString();
        }

        private List<List<MeetingTurn>> Batch(IEnumerable<MeetingTurn> turns)
        {
            var chunks = new List<List<MeetingTurn>>();
            var current = new List<MeetingTurn>();
            int size = 0;
            foreach (var turn in turns)
            {
                int length = turn.Text.Length + turn.Id.Length + 3;
                if (current.Count > 0 && (size + length > 18000 || current.Count == chapterTurns))
                { chunks.Add(current); current = new List<MeetingTurn>(); size = 0; }
                current.Add(turn);
                size += length;
            }
            if (current.Count > 0) chunks.Add(current);
            return chunks;
        }

        private async Task<MinutesOutline> Request(string cache, ApiProfile profile, string task, string input,
            IEnumerable<string> sourceIds, string stage, Action<string> progress, CancellationToken token, bool audit = false,
            ILookup<string,string> pending = null, MeetingMaterialContext materials=null, Dictionary<string,MeetingTurn> turns=null)
        {
            token.ThrowIfCancellationRequested();
            var allowed = new HashSet<string>(sourceIds, StringComparer.Ordinal);
            string instructions = MinutesPrompts.Instructions + task;
            bool notes=audit && materials!=null && materials.Documents.Count>0;
            if (materials!=null && materials.Any)
            {
                instructions+=MeetingMaterialContext.Rules;
                input=materials.Attach(input);
                if (notes) instructions+=DocumentNote.Prompt;
            }
            Func<string,MinutesOutline> verify=raw=>{
                var doc=MeetingFiles.ResponseDocument(raw);
                var outline=Checked(doc,allowed,audit,pending);
                if (notes) outline.SkippedNotes=DocumentNote.Attach(Field(doc,"material_notes"),outline.Items,materials,turns);
                return outline;
            };
            string hash = MeetingFiles.Digest(Json.Encode(new[]{"topic-outline-v2", instructions, profile.Service.ToString(), profile.Model, input}));
            string path = Path.Combine(cache, hash + ".json");
            if (File.Exists(path))
            {
                try
                {
                    var cached=verify(File.ReadAllText(path, Encoding.UTF8));
                    progress("已复用本地结果 · "+stage);
                    return cached;
                }
                catch (InvalidDataException) { }
            }
            string correction = "";
            for (int attempt=0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                progress((attempt == 0 ? "正在" : "正在校正") + stage);
                string reply = await api.SendAsync(profile, instructions + correction, input, null, token,
                    audit ? "meeting_minutes_review" : "meeting_minutes", Schema(audit,notes), 600, "high").ConfigureAwait(false);
                MinutesOutline verified;
                try { verified = verify(reply); }
                catch (InvalidDataException ex)
                {
                    if (attempt != 0) throw new MeetingError(stage + "未通过校验。" + ex.Message + " 再点生成可复用已完成的部分。");
                    correction = " 上次结果未通过校验。" + ex.Message + " 请核对原文和出处后重写。";
                    continue;
                }
                token.ThrowIfCancellationRequested();
                Directory.CreateDirectory(cache);
                MeetingFiles.WriteText(path, reply);
                return verified;
            }
        }

        private static MinutesOutline Checked(object doc, HashSet<string> allowed, bool audit, ILookup<string,string> pending)
        {
            var items = Parse(doc, allowed);
            var draft = new MinutesOutline {Title = TextField(doc,"title"), Overview = TextField(doc,"overview"), Items = items};
            if (items.Count > 0 && (draft.Title.Length == 0 || draft.Overview.Length == 0))
                throw new InvalidDataException("请补充有原文依据的主题标题和概览。");
            if (items.Count == 0) { draft.Title = ""; draft.Overview = ""; }
            string lead = draft.Title + " " + draft.Overview;
            if (audit)
            {
                var uncertain = Field(doc,"uncertain_terms") as IList;
                if (uncertain == null) throw new InvalidDataException("缺少待核术语列表 uncertain_terms。");
                foreach (var value in uncertain)
                {
                    var term = value as string;
                    if (String.IsNullOrWhiteSpace(term)) throw new InvalidDataException("待核术语须填写原词。");
                    if (TerminologyClient.ContainsTerm(lead,term) || items.Any(i => i.Category != "question" && TerminologyClient.ContainsTerm(Assertion(i), term)))
                        throw new InvalidDataException("把待核术语写成了事实，请移出已确认的正文。");
                }
                if (pending != null && (pending.SelectMany(g => g).Distinct().Any(term => TerminologyClient.ContainsTerm(lead,term))
                    || items.Any(i => i.Category != "question" && i.Sources.SelectMany(id => pending[id])
                        .Any(term => TerminologyClient.ContainsTerm(Assertion(i), term)))))
                    throw new InvalidDataException("引用的发言含待回听术语，请保留疑点或改用已有依据的表述。");
            }
            return draft;
        }

        private static string Assertion(MinuteItem item)
        {
            return String.Join(" ", item.Section, item.Subsection, item.Label, item.Text, item.Owner, item.Due);
        }

        private static string TextField(object data, string key)
        {
            return ((Field(data,key) as string) ?? "").Trim();
        }

        private static object Schema(bool audit,bool notes)
        {
            var str = new { type = "string" };
            var row = new { type = "object", additionalProperties = false, required = new[] {"section","subsection","label","category","text","owner","due","sources"},
                properties = new { section=str, subsection=str, label=str, category = new { type = "string", @enum = MeetingMinutes.Categories }, text = str, owner = str, due = str,
                    sources = new { type = "array", items = str } } };
            var fields = new Dictionary<string,object> {{"title",str},{"overview",str},{"items",new {type="array",items=row}}};
            if (audit) fields.Add("uncertain_terms", new {type="array",items=str});
            if (notes) fields.Add("material_notes", DocumentNote.Schema());
            return new {type="object",additionalProperties=false,required=fields.Keys.ToArray(),properties=fields};
        }

        private static object Field(object value, string key)
        {
            var fields = value as IDictionary<string, object>;
            if (fields == null) return null;
            object found;
            if (fields.TryGetValue(key, out found)) return found;
            return fields.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value;
        }

        private static List<MinuteItem> Parse(object document, HashSet<string> allowed)
        {
            var entries = (Field(document, "items") ?? document) as IList;
            if (entries == null) throw new InvalidDataException("缺少 items 条目数组。");
            var output = new List<MinuteItem>();
            foreach (var entry in entries)
            {
                string category = ((Field(entry, "category") as string) ?? "").Trim().ToLowerInvariant();
                string statement = ((Field(entry, "text") as string) ?? "").Trim();
                if (!MeetingMinutes.Categories.Contains(category) || statement.Length == 0)
                    throw new InvalidDataException("条目缺少有效类别或正文。");
                string section = TextField(entry,"section"), label = TextField(entry,"label");
                if (section.Length == 0 || label.Length == 0) throw new InvalidDataException("事项缺少议题名称或小标题。");
                object refs = Field(entry, "sources");
                var references = refs as IList;
                if (refs is string) references = new[] { (string)refs };
                if (references == null || references.Count == 0) throw new InvalidDataException("条目缺少原文出处。");
                var ids = references.Cast<object>().Select(v => (v as string ?? "").Trim()).Distinct().ToList();
                if (ids.Any(id => !allowed.Contains(id))) throw new InvalidDataException("引用的发言 ID 不属于这批逐字稿。");
                output.Add(new MinuteItem { Section=section, Subsection=TextField(entry,"subsection"), Label=label,
                    Category = category, Text = statement, Sources = ids,
                    Owner = category == "action" ? ((Field(entry,"owner") as string) ?? "").Trim() : "",
                    Due = category == "action" ? ((Field(entry,"due") as string) ?? "").Trim() : "" });
            }
            return output;
        }
    }
}
