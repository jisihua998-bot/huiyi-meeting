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
        private static bool Matches(string text,string quote)
        {
            return quote.Length>=2 && quote.Length<=500 && Flat(text).Contains(quote);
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
                    note.Length==0 || note.Length>700) { skipped++; continue; }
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
