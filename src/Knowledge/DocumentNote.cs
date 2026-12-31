using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Huiyi
{
    // A model can only select supplied excerpts and actual turns. Paths and labels are always local.
    internal sealed class DocumentNote
    {
        public string Kind { get; set; }
        public string Note { get; set; }
        public string Turn { get; set; }
        public string Spoken { get; set; }
        public string Quoted { get; set; }
        public MaterialExcerpt Document { get; set; }
        internal string Label { get { return Kind=="edit" ? "修改建议" : Kind=="comment" ? "批注" : "资料引用"; } }
        internal string Source { get { return Document.File+" · "+Document.Location; } }
        public string Heading { get { return Label+"  ·  "+Source; } }
        public string Excerpt { get { return Document.Text; } }
        internal const string Prompt=" 另返回顶层 material_notes 数组。逐项核对会上实际讨论的文件，给出可直接用来修订或批注的中文说明。"+
            "每项给出 item（对应输出 items 序号，从 1 开始）、document（所给 D 编号）、quote（资料中的一段连续原文）、"+
            "turn（该事项 sources 内的发言 ID）、spoken（该发言中直接支持注释的连续原话）、"+
            "kind（edit 表示会上提出的改法、comment 表示批注或待核、reference 表示一般引用）、note（建议改哪里、如何改，保留提议、暂缓、否决和已决定的区别）。"+
            "引文逐字保留否定、限定和完整的数字、单位、型号，不可只截取局部反转原意。建议中的数值和单位须来自该发言或资料原文，文件名及页码、行号只用于定位。"+
            "不得自行编写会上未提及的改法，不可把建议说成已修改。无匹配返回空数组。每条引文 2 至 500 个字符。";
        internal static object Schema()
        {
            var str=new {type="string"};
            return new {type="array",items=new {type="object",additionalProperties=false,
                required=new[]{"item","document","quote","turn","spoken","kind","note"},
                properties=new {item=new {type="integer"},document=str,quote=str,turn=str,spoken=str,note=str,
                    kind=new {type="string",@enum=new[]{"edit","comment","reference"}}}}};
        }
        private static string Flat(string text) { return Regex.Replace(text ?? "",@"\s+"," ").Trim(); }
        // Keep signs, thousands separators and units with their value. A source location is never an amount.
        private static readonly Regex Value = new Regex(
            @"(?:(?<![a-zA-Z\d])[-−])?(?:[$￥¥€£]\s*)?(?:\d{1,3}(?:,\d{3})+(?!\d)|\d+)(?:\.\d+)*" +
            @"(?:\s*(?:[%％‰]|个百分点|(?:万亿|千万|百万|十万|亿|万|千)?(?:美元|欧元|日元|港元|元|人|台|件|项|份|吨)|" +
            @"万亿|千万|百万|十万|亿|万|千|年|月|日|天|周|小时|分钟|毫秒|秒|公里|米|公斤|克|" +
            @"(?i:USD|CNY|RMB|EUR|GHz|MHz|kHz|Hz|Mbps|Gbps|GB|MB|kg|km|ms)(?![a-z])))?");
        private static readonly Regex Location = new Regex(@"第\s*\d+\s*[行页段张]|(?:幻灯片|表|片段)\s*\d+(?!\d)");

        private static bool Matches(string text,string quote)
        {
            if (quote.Length<2 || quote.Length>500) return false;
            text=Flat(text);
            var values=Value.Matches(text).Cast<Match>().ToList();
            int at=0;
            // Reject a fragment cut from the middle of a word, value, or explicitly negated phrase.
            while ((at=text.IndexOf(quote,at,StringComparison.Ordinal))>=0)
            {
                int end=at+quote.Length;
                bool partial=values.Any(v=>(v.Index<at && at<v.Index+v.Length) || (v.Index<end && end<v.Index+v.Length));
                if (!partial && TermTable.Whole(text,quote,at) &&
                    !Regex.IsMatch(text.Substring(Math.Max(0,at-12), Math.Min(at,12)),
                        @"(?:不|没有|尚未|未|不得|不要|不能|禁止|不予|勿|\b(?:not|no|never|cannot|without)\s+|n['’]t\s+)$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant))
                    return true;
                at++;
            }
            return false;
        }

        private static string Compact(Match value)
        {
            return Regex.Replace(value.Value,@"[\s,]","").Replace('−','-').Replace('％','%').Replace('￥','¥');
        }

        private static bool ValuesSupported(string note,string speech,MaterialExcerpt doc)
        {
            var locations=new HashSet<string>(Location.Matches(doc.Location ?? "").Cast<Match>().Select(Compact));
            note=Location.Replace(note,m=>locations.Contains(Compact(m)) ? " " : m.Value);
            var present=new HashSet<string>(Value.Matches(speech).Cast<Match>().Select(Compact));
            present.UnionWith(Value.Matches(doc.Text).Cast<Match>().Select(Compact));
            return Value.Matches(note).Cast<Match>().All(m=>present.Contains(Compact(m)));
        }

        internal static int Attach(object value, List<MinuteItem> items, MeetingMaterialContext context,
            Dictionary<string,MeetingTurn> turns)
        {
            var rows=value as IList;
            if (rows==null) return 1;
            int skipped=0;
            foreach (var entry in rows)
            {
                var row=entry as Dictionary<string,object>;
                object raw;
                int index;
                MeetingTurn turn;
                var doc=context.Documents.FirstOrDefault(d=>d.Id==Json.Str(row,"document"));
                string kind=Json.Str(row,"kind"), speech=Flat(Json.Str(row,"spoken")), quote=Flat(Json.Str(row,"quote")), note=Flat(Json.Str(row,"note"));
                if (row==null || doc==null || !row.TryGetValue("item",out raw) || !Int32.TryParse(Convert.ToString(raw),out index) ||
                    index<1 || index>items.Count || !turns.TryGetValue(Json.Str(row,"turn"),out turn) || !items[index-1].Sources.Contains(turn.Id) ||
                    !Matches(doc.Text,quote) || !Matches(turn.Text,speech) || !new[]{"edit","comment","reference"}.Contains(kind) ||
                    note.Length==0 || note.Length>700 ||
                    !ValuesSupported(note,turn.Text,doc)) { skipped++; continue; }
                var item=items[index-1];
                if (item.Documents==null) item.Documents=new List<DocumentNote>();
                if (!item.Documents.Any(x=>x.Document.Id==doc.Id && x.Note==note && x.Turn==turn.Id))
                    item.Documents.Add(new DocumentNote { Document=doc, Turn=turn.Id, Kind=kind, Note=note, Spoken=speech, Quoted=quote });
            }
            return skipped;
        }

        private static string Escape(string value)
        {
            return Regex.Replace(Flat(value),@"([\\\[\]*_<>|"+((char)96)+@"])","\\$1");
        }
        internal void Publish(MeetingArchive archive, MeetingTurn turn, StringBuilder output,string audioRoot)
        {
            string folder=Path.Combine(archive.Drafts,"资料引用");
            Directory.CreateDirectory(folder);
            string content=Source+"\n"+Label+"    "+Note+"\n\n会议原话  "+turn.TimeLabel+"  "+Spoken+
                "\n\n资料引文\n"+Quoted+"\n\n关联原文片段\n"+Document.Text+"\n\n原文件 SHA-256  "+Document.Hash+"\n";
            string name=MeetingFiles.Digest(content).Substring(0,24)+".txt";
            archive.WriteChanged(Path.Combine(folder,name),content);
            string relative=audioRoot=="../" ? "./资料引用/" : "./稿件/资料引用/";
            output.Append("> **").Append(Label).Append("**　[").Append(Escape(Source)).Append("](")
                .Append(relative).Append(name).Append(")　").AppendLine(Escape(Note))
                .Append("> \n> 文件原文　").AppendLine(Escape(Quoted))
                .Append("> \n> 会议原话　").Append(turn.TimeLabel).Append("　").AppendLine(Escape(Spoken)).AppendLine();
        }
    }
}
