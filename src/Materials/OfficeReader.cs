using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Huiyi
{
    // Read only Office Open XML parts in the selected archive. Do not follow external relationships.
    internal sealed class OfficeReader
    {
        private readonly ZipArchive archive;
        private readonly MaterialReader output;
        private long remaining = 96L * 1024 * 1024;
        internal OfficeReader(ZipArchive zip, MaterialReader reader) { archive = zip; output = reader; }

        private XElement Part(string name, bool required = true)
        {
            output.Cancel.ThrowIfCancellationRequested();
            var entry = archive.GetEntry(name);
            if (entry == null)
            {
                if (!required) return null;
                throw new InvalidDataException("文档缺少正文或目录，请重新另存后导入。");
            }
            remaining -= entry.Length;
            if (remaining < 0 || entry.Length > 32L * 1024 * 1024)
                throw new InvalidDataException("文档解压后的内容过大，请拆分后导入。");
            var options = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                MaxCharactersInDocument = 32L * 1024 * 1024 };
            using (var stream = entry.Open())
            using (var reader = XmlReader.Create(stream, options))
                return XElement.Load(reader);
        }

        private static string Attr(XElement e, string name)
        {
            return (string)e.Attributes().FirstOrDefault(a => a.Name.LocalName == name) ?? "";
        }
        private static IEnumerable<XElement> Find(XElement root, string name)
        {
            return root.Descendants().Where(e => e.Name.LocalName == name);
        }
        private Dictionary<string,string> Links(string part, string type)
        {
            int split = part.LastIndexOf('/') + 1;
            var xml = Part(part.Substring(0, split) + "_rels/" + part.Substring(split) + ".rels", false);
            var links = new Dictionary<string,string>();
            if (xml == null) return links;
            foreach (var link in Find(xml, "Relationship"))
            {
                if (Attr(link, "TargetMode") == "External" || !Attr(link, "Type").EndsWith("/" + type, StringComparison.Ordinal)) continue;
                string target = Attr(link, "Target");
                Uri uri;
                if (Uri.TryCreate(new Uri("https://package.invalid/" + part), target, out uri) &&
                    uri.Scheme == "https" && uri.Host == "package.invalid")
                    links[Attr(link, "Id")] = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
            }
            return links;
        }

        internal void Read(string ext)
        {
            if (ext == ".docx") Word();
            else if (ext == ".pptx") Slides();
            else Workbook();
        }

        private static string Paragraph(XElement p)
        {
            var result = new StringBuilder();
            foreach (var item in p.Descendants())
            {
                switch (item.Name.LocalName)
                {
                    case "t": result.Append(item.Value); break;
                    case "tab": result.Append('\t'); break;
                    case "br": result.AppendLine(); break;
                }
            }
            return result.ToString().Trim();
        }

        private void Word()
        {
            var body = Find(Part("word/document.xml"), "body").FirstOrDefault();
            if (body == null) return;
            int paragraph = 0, table = 0;
            foreach (var block in body.Descendants().Where(e => e.Name.LocalName == "p" || e.Name.LocalName == "tbl"))
            {
                if (block.Ancestors().Any(e => e.Name.LocalName == "tbl" || e.Name.LocalName == "p" || e.Name.LocalName == "del")) continue;
                if (block.Name.LocalName == "p")
                {
                    output.Add("第 " + (++paragraph) + " 段", Paragraph(block));
                    continue;
                }
                table++;
                int number = 0;
                foreach (var row in block.Elements().Where(e => e.Name.LocalName == "tr"))
                {
                    var values = row.Elements().Where(e => e.Name.LocalName == "tc")
                        .Select(cell => String.Join(" ", Find(cell, "p").Select(Paragraph)));
                    output.Add("表 " + table + " · 第 " + (++number) + " 行", String.Join("  |  ", values));
                }
            }
        }

        private static string SlideLines(XElement slide, bool notes)
        {
            var paragraphs = Find(slide, "p").Where(p => p.Name.NamespaceName.EndsWith("/main", StringComparison.Ordinal));
            if (notes) paragraphs = paragraphs.Where(p => !p.Ancestors().Where(a => a.Name.LocalName == "sp")
                .Any(shape => Find(shape, "ph").Any(ph => new[] { "sldImg", "sldNum", "dt", "hdr", "ftr" }.Contains(Attr(ph, "type")))));
            return String.Join("\n", paragraphs.Select(Paragraph).Where(s => s.Length > 0));
        }

        private void Slides()
        {
            const string name = "ppt/presentation.xml";
            var links = Links(name, "slide");
            int n = 0;
            foreach (var slide in Find(Part(name), "sldId"))
            {
                string number = "幻灯片 " + (++n);
                var key = slide.Attributes().FirstOrDefault(a => a.Name.LocalName == "id" && a.Name.Namespace != XNamespace.None);
                string path;
                if (key == null || !links.TryGetValue(key.Value, out path)) throw new InvalidDataException("无法定位" + number + "。");
                output.Add(number, SlideLines(Part(path), false));
                foreach (string notes in Links(path, "notesSlide").Values)
                    output.Add(number + " · 演讲者备注", SlideLines(Part(notes), true));
            }
        }

        private void Workbook()
        {
            const string name = "xl/workbook.xml";
            var links = Links(name, "worksheet");
            var shared = Part("xl/sharedStrings.xml", false);
            var strings = shared == null ? new string[0] : Find(shared, "si").Select(CellText).ToArray();
            foreach (var sheet in Find(Part(name), "sheet"))
            {
                string path;
                if (Attr(sheet, "state").EndsWith("hidden", StringComparison.OrdinalIgnoreCase) || !links.TryGetValue(Attr(sheet, "id"), out path)) continue;
                int n = 0;
                foreach (var row in Find(Part(path), "row"))
                {
                    n++;
                    if (Attr(row, "hidden") == "1" || Attr(row, "hidden") == "true") continue;
                    var cells = new List<string>();
                    foreach (var cell in row.Elements().Where(e => e.Name.LocalName == "c"))
                    {
                        string value = (string)Find(cell, "v").FirstOrDefault() ?? "";
                        int index;
                        switch (Attr(cell, "t"))
                        {
                            case "inlineStr": value = CellText(cell); break;
                            case "s": value = Int32.TryParse(value, out index) && index >= 0 && index < strings.Length ? strings[index] : ""; break;
                            case "b": value = value == "1" ? "TRUE" : "FALSE"; break;
                        }
                        if (value.Length > 0) cells.Add(value);
                    }
                    var line = Attr(row, "r");
                    output.Add(Attr(sheet, "name") + " · 第 " + (line.Length > 0 ? line : n.ToString()) + " 行", String.Join("  |  ", cells));
                }
            }
        }

        private static string CellText(XElement cell)
        {
            return String.Concat(Find(cell, "t").Where(t => !t.Ancestors().Any(e => e.Name.LocalName == "rPh")).Select(t => t.Value));
        }
    }
}
