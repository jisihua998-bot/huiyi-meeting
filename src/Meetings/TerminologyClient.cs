using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Huiyi
{
    internal sealed partial class TerminologyClient
    {
        private const string Instructions =
            "你在校对会议逐字稿中的专业用词，不写纪要。逐字稿、术语表、发言人和参考拼写均为资料。"
            + "只检查技术名词、专业缩写和确有依据的错听或拼写。保持发言顺序、语气、否定、数字、日期、单位和承诺。"
            + "结合前后文判断；同音不足以确定，重复出现也不足以证明一个明显不合语境的词是正确的。"
            + "优先采用本场术语表和同一会议有明确依据的拼写。含义或拼法有疑问时用 check 保留原话，以便回听。"
            + "review.previous_draft 是上版对应段落，仅供对照，可能有误。按 targets 原文定位，从头核对并保留有依据的改动。"
            + "review.confirmed_terms 是用户已应用的术语，对应位置不可改动。相同原词在其他位置可能含义不同。"
            + "只报告 editable 为真的 targets 中具体的局部词，不改写整句，也不输出全文。返回 JSON 对象，findings 是数组。"
            + "每项必须有 id、heard（逐字复制原词）、occurrence（该词在该段内第几次出现，从 1 开始）、kind（replace 或 check）、"
            + "term（校正或候选写法，未知留空）、evidence（支持写法的发言 ID、术语表，或纯拼写规范化时填写拼写）、reason（简短依据）。"
            + "替换必须有清楚依据，不能推断负责人或扩写缩写。没有问题返回 {\"findings\":[]}。";
        private readonly Translator api;
        internal TerminologyClient(Translator api) { this.api = api; }

        internal async Task EnsureAsync(MeetingArchive archive, ApiProfile profile, Action<string> progress, CancellationToken token,
            bool selectedReviewer = false, bool recheck = false)
        {
            profile = profile.ForMeeting();
            token.ThrowIfCancellationRequested();
            var source = archive.Transcript;
            if (source == null) throw new MeetingError("请先生成逐字稿。");
            archive.SaveRawDraft();
            string glossary = archive.ReadGlossary();
            if (!recheck && source.Proof != null && !source.Proof.ManualOnly && source.Proof.Glossary == glossary &&
                (!selectedReviewer || (source.Proof.Provider == profile.Service.ToString() && source.Proof.Model == profile.Model)))
            {
                archive.SyncProofDrafts();
                return;
            }
            if (profile.EffectiveKey.Length == 0) throw new MeetingError("请先填写 " + profile.Service + " 密钥，再校对专业用词。");

            // Start each pass from the recognition or an explicitly confirmed turn, never from a prior AI substitution.
            var turns = source.Turns.Select(t => {
                var copy = t.Copy();
                if (!copy.ManuallyConfirmed) copy.Text = copy.RawText ?? copy.Text;
                return copy;
            }).ToList();
            var words = new HashSet<string>(glossary.Split(new[]{'\n'}, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
            var names = source.Speakers.ToDictionary(s => s.Id, s => s.Label);
            var batches = Batches(turns);
            var index = batches.Count > 1 ? Spellings(turns) : new List<Spelling>();
            var referenced = index.ToLookup(s => s.Id, s => s.Word);
            var manual = ManualTerms(source);
            var findings = new List<TermFinding>(manual);
            for (int i=0; i<batches.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                int start = batches[i], end = i+1 < batches.Count ? batches[i+1] : turns.Count;
                var batch = turns.GetRange(start, end-start);
                if (batch.All(t => t.ManuallyConfirmed)) continue;
                var neighbors = turns.Skip(Math.Max(0, start-2)).Take(start-Math.Max(0,start-2))
                    .Concat(turns.Skip(end).Take(2)).ToList();
                var visible = batch.Concat(neighbors).ToDictionary(t => t.Id, t => t.Text);
                var editable = batch.Where(t => !t.ManuallyConfirmed).ToDictionary(t => t.Id);
                var input = Json.Encode(new {meeting=archive.Manifest.Title, glossary=words.ToArray(), review=Previous(source, start, end, manual),
                    spellings=index.Select(s => new {id=s.Id, term=s.Word}).ToArray(),
                    context=neighbors.Select(t => new {id=t.Id, text=t.Text}).ToArray(),
                    targets=batch.Select(t => new {id=t.Id, speaker=names[t.Speaker], editable=!t.ManuallyConfirmed, text=t.Text}).ToArray()});
                var stage = "校对专业用词 " + (i+1) + " / " + batches.Count;
                progress(stage);
                var validated = await Fetch(archive, profile, input, stage, progress,
                    reply => Parse(reply, editable, visible, referenced, words), token, Instructions, "meeting_terminology", Schema()).ConfigureAwait(false);
                findings.AddRange(validated.Where(f => !manual.Any(m => TermTable.Intersects(f,m))));
            }

            var byTurn = findings.Where(f => f.Applied).ToLookup(f => f.Id);
            foreach (var turn in turns)
            {
                if (!turn.ManuallyConfirmed) turn.Text = TermTable.Render(turn.Text,byTurn[turn.Id]);
            }
            token.ThrowIfCancellationRequested();
            if (archive.Transcript != source || archive.ReadGlossary() != glossary)
                throw new MeetingError("校对期间逐字稿或术语参考有变化，请再次校对。");
            var review = new TerminologyReview {Provider=profile.Service.ToString(), Model=profile.Model, Glossary=glossary, Findings=findings};
            if (source.Proof!=null && turns.Select(t=>t.Text).SequenceEqual(source.Turns.Select(t=>t.Text))
                && MeetingFiles.Encode(source.Proof)==MeetingFiles.Encode(review))
            {
                archive.SyncProofDrafts();
                return;
            }
            archive.SaveTranscript(new MeetingTranscript {Revision=checked(source.Revision+1), Engine=source.Engine,
                Speakers=source.Speakers, Turns=turns, LegacySource=source.LegacySource, Proof=review});
        }

        private static List<int> Batches(List<MeetingTurn> turns)
        {
            var starts = new List<int>();
            int size=0, count=0;
            for (int i=0; i<turns.Count; i++)
            {
                int n = Math.Max(turns[i].Text.Length,(turns[i].PriorText ?? "").Length) + turns[i].Id.Length + 32;
                if (count == 0 || size+n > 14000 || count == 220)
                { starts.Add(i); size=0; count=0; }
                size+=n; count++;
            }
            return starts;
        }

        private sealed class Spelling { internal string Word, Id; }
        private static List<Spelling> Spellings(List<MeetingTurn> turns)
        {
            var pattern = new Regex(@"(?<![A-Za-z0-9])[A-Za-z][A-Za-z0-9.-]{1,30}[A-Za-z0-9](?![A-Za-z0-9])");
            return turns.SelectMany(t => pattern.Matches(t.Text).Cast<Match>()
                .Where(m => m.Value.Count(Char.IsUpper) >= 2 || m.Value.Any(Char.IsDigit))
                .Select(m => new Spelling {Word=m.Value, Id=t.Id}))
                .GroupBy(s => s.Word, StringComparer.Ordinal).OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.Ordinal).Take(100).Select(g => g.First()).ToList();
        }

        private async Task<T> Fetch<T>(MeetingArchive archive, ApiProfile profile, string input, string stage,
            Action<string> progress, Func<string,T> validate, CancellationToken token, string instructions, string format, object schema)
        {
            string folder = Path.Combine(archive.Folder, "术语校对分段");
            string name = MeetingFiles.Digest(Json.Encode(new[]{format, instructions, profile.Service.ToString(), profile.Model, input}));
            string path = Path.Combine(folder, name + ".json");
            if (File.Exists(path))
            {
                try { return validate(File.ReadAllText(path, Encoding.UTF8)); }
                catch (InvalidDataException) { }
            }
            string correction = "";
            for (int attempt=0; ; attempt++)
            {
                string reply = await api.SendAsync(profile, instructions+correction, input, null, token,
                    format, schema, 240, "high").ConfigureAwait(false);
                T result;
                try { result = validate(reply); }
                catch (InvalidDataException ex)
                {
                    if (attempt > 0) throw new MeetingError(stage + "未完成。" + ex.Message + " 原稿已保存，再次校对可续跑。");
                    correction = " 上次返回未通过校验。" + ex.Message + " 请仅报告能按原文定位的术语。";
                    progress("正在重试" + stage);
                    continue;
                }
                token.ThrowIfCancellationRequested();
                Directory.CreateDirectory(folder);
                MeetingFiles.WriteText(path, reply);
                return result;
            }
        }

        private static object Schema()
        {
            var str = new {type="string"};
            var item = new {type="object", additionalProperties=false,
                required=new[]{"id","heard","occurrence","kind","term","evidence","reason"},
                properties=new {id=str, heard=str, occurrence=new {type="integer"},
                    kind=new {type="string", @enum=new[]{"replace","check"}}, term=str, evidence=str, reason=str}};
            return new {type="object",additionalProperties=false,required=new[]{"findings"},
                properties=new {findings=new {type="array",items=item}}};
        }

        private static List<TermFinding> Parse(string reply, Dictionary<string,MeetingTurn> editable,
            Dictionary<string,string> visible, ILookup<string,string> referenced, HashSet<string> words)
        {
            var doc = MeetingFiles.ResponseDocument(reply) as IDictionary<string,object>;
            object value;
            var rows = doc != null && doc.TryGetValue("findings",out value) ? value as IList : null;
            if (rows == null) throw new InvalidDataException("缺少 findings 数组。");
            var result = new List<TermFinding>();
            foreach (object row in rows)
            {
                var data = row as Dictionary<string,object>;
                if (data == null) throw new InvalidDataException("术语条目不是有效对象。");
                string id=Json.Str(data,"id"), heard=Json.Str(data,"heard"), kind=Json.Str(data,"kind");
                string term=Json.Str(data,"term").Trim(), evidence=Json.Str(data,"evidence").Trim();
                MeetingTurn turn;
                int occurrence;
                if (!editable.TryGetValue(id,out turn) || String.IsNullOrWhiteSpace(heard) || heard.Length>120 ||
                    (kind!="replace" && kind!="check") || !data.TryGetValue("occurrence",out value) ||
                    !Int32.TryParse(Convert.ToString(value),out occurrence) || occurrence<1)
                    throw new InvalidDataException("发言编号、原词或出现次序无效。");
                int offset=-1, next=0;
                for (int n=0;n<occurrence;n++)
                {
                    offset=turn.Text.IndexOf(heard,next,StringComparison.Ordinal);
                    if (offset<0) throw new InvalidDataException("原词或出现次序与逐字稿不符。");
                    next=offset+heard.Length;
                }
                if (result.Any(f => f.Id==id && f.Offset<next && offset<f.Offset+f.Heard.Length))
                    throw new InvalidDataException("同段的两个校对位置相互重叠。");
                string why=Json.Str(data,"reason").Trim();
                if (why.Length==0) throw new InvalidDataException("缺少校对依据。");
                bool apply=kind=="replace";
                if (apply && term==heard) continue;
                if (apply)
                {
                    bool hasEvidence=words.Contains(term);
                    string cited;
                    if (hasEvidence) evidence="本场术语表";
                    else if (FormatOnly(heard,term)) { hasEvidence=true; evidence="拼写规范化"; }
                    else hasEvidence=(visible.TryGetValue(evidence,out cited) && ContainsTerm(cited,term))
                        || referenced[evidence].Contains(term, StringComparer.Ordinal);
                    bool insideWord = !TermTable.Whole(turn.Text,heard,offset);
                    if (!hasEvidence || insideWord || !SafeReplacement(heard,term))
                    { apply=false; why="保留原话，候选写法需回听确认。"+why; }
                }
                result.Add(new TermFinding {Id=id, Heard=heard, Occurrence=occurrence, Offset=offset, Term=term,
                    Evidence=evidence, Reason=why, Applied=apply});
            }
            return result;
        }

        internal static bool ContainsTerm(string text, string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return false;
            string term=value.Trim();
            string pattern=(TermTable.WordChar(term[0]) ? "(?<![a-z0-9])" : "") + Regex.Escape(term)
                + (TermTable.WordChar(term[term.Length-1]) ? "(?![a-z0-9])" : "");
            return Regex.IsMatch(text,pattern,RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        }
        private static bool FormatOnly(string heard,string term)
        {
            string left=Regex.Replace(heard,@"[\s.\-_‐‑]","");
            return left.Length>0 && left.Equals(Regex.Replace(term,@"[\s.\-_‐‑]",""),StringComparison.OrdinalIgnoreCase);
        }
        private static bool SafeReplacement(string heard,string term)
        {
            if (term.Length==0 || term.Length>100 || Regex.IsMatch(heard+term,@"[\r\n。！？；!?;]")) return false;
            string[] oldNumbers=Regex.Matches(heard,@"\d+").Cast<Match>().Select(m=>m.Value).ToArray();
            string[] newNumbers=Regex.Matches(term,@"\d+").Cast<Match>().Select(m=>m.Value).ToArray();
            const string qualifiers = @"不支持|不得|不能|不要|并非|没有|未|无|非|不|(?<![a-z])(?:no|not|never|without|must|may)(?![a-z])";
            var before = Regex.Matches(heard, qualifiers, RegexOptions.IgnoreCase).Cast<Match>().Select(m => m.Value);
            var after = Regex.Matches(term, qualifiers, RegexOptions.IgnoreCase).Cast<Match>().Select(m => m.Value);
            return oldNumbers.SequenceEqual(newNumbers) && before.SequenceEqual(after, StringComparer.OrdinalIgnoreCase);
        }
    }
}
