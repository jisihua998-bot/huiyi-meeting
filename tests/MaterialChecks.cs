using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Huiyi
{
    internal static partial class Checks
    {
        private static void MaterialZip(string path, params string[] entries)
        {
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
                for (int i = 0; i < entries.Length; i += 2)
                    using (var writer = new StreamWriter(zip.CreateEntry(entries[i]).Open(), new UTF8Encoding(false)))
                        writer.Write(entries[i + 1]);
        }
        private static void SampleOffice(string folder)
        {
            const string rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            const string p = "http://schemas.openxmlformats.org/presentationml/2006/main";
            const string a = "http://schemas.openxmlformats.org/drawingml/2006/main";
            const string start = "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'>";
            const string slide = "<p:sld xmlns:p='" + p + "' xmlns:a='" + a + "'><p:sp><a:p><a:r><a:t>";
            const string end = "</a:t></a:r></a:p></p:sp></p:sld>";
            MaterialZip(Path.Combine(folder, "评审材料.pptx"),
                "ppt/presentation.xml", "<p:presentation xmlns:p='" + p + "' xmlns:r='" + rel + "'><p:sldIdLst>" +
                    "<p:sldId id='257' r:id='rId2'/><p:sldId id='256' r:id='rId1'/></p:sldIdLst></p:presentation>",
                "ppt/_rels/presentation.xml.rels", start +
                    "<Relationship Id='rId1' Type='" + rel + "/slide' Target='slides/slide1.xml'/>" +
                    "<Relationship Id='rId2' Type='" + rel + "/slide' Target='slides/slide2.xml'/></Relationships>",
                "ppt/slides/slide1.xml", slide + "下一步安排 · 周五同步核对结果" + end,
                "ppt/slides/slide2.xml", slide + "SEP review</a:t></a:r></a:p><a:p><a:r><a:t>Evidence for TS 38.331" + end,
                "ppt/slides/_rels/slide2.xml.rels", start +
                    "<Relationship Id='n1' Type='" + rel + "/notesSlide' Target='../notesSlides/notesSlide1.xml'/>" +
                    "<Relationship Id='n2' Type='" + rel + "/notesSlide' TargetMode='External' Target='https://example.invalid/never.xml'/></Relationships>",
                "ppt/notesSlides/notesSlide1.xml", slide + "标准必要专利的比对范围限于示例条款。请先确认采用的规范版本，再逐项复核。" + end);
            MaterialZip(Path.Combine(folder, "项目说明.docx"), "word/document.xml",
                "<w:document xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><w:body>" +
                "<w:p><w:r><w:t>项目</w:t></w:r><w:r><w:t>起点</w:t></w:r></w:p>" +
                "<w:tbl><w:tr><w:tc><w:p><w:r><w:t>标准必要专利</w:t></w:r></w:p></w:tc>" +
                "<w:tc><w:p><w:r><w:t>初步分析</w:t></w:r></w:p></w:tc></w:tr></w:tbl>" +
                "<w:p><w:del><w:r><w:delText>过期</w:delText></w:r></w:del><w:r><w:t>复核时间</w:t></w:r></w:p></w:body></w:document>");
            MaterialZip(Path.Combine(folder, "对照表.xlsx"),
                "xl/workbook.xml", "<workbook xmlns:r='" + rel + "'><sheets><sheet name='条款' r:id='r1'/>" +
                    "<sheet name='隐藏' state='veryHidden' r:id='r2'/></sheets></workbook>",
                "xl/_rels/workbook.xml.rels", start + "<Relationship Id='r1' Type='" + rel + "/worksheet' Target='worksheets/sheet3.xml'/>" +
                    "<Relationship Id='r2' Type='" + rel + "/worksheet' Target='worksheets/sheet1.xml'/></Relationships>",
                "xl/sharedStrings.xml", "<sst><si><r><t>TS </t></r><r><t>38.331</t></r></si></sst>",
                "xl/worksheets/sheet3.xml", "<worksheet><sheetData><row r='16'><c t='s'><v>0</v></c><c t='inlineStr'><is><t>标准必要专利</t></is></c>" +
                    "<c><f>2+2</f><v>4</v></c></row><row r='17' hidden='1'><c><v>123</v></c></row></sheetData></worksheet>");
        }

        private static void SamplePdf(string path, bool blank)
        {
            string content = blank ? "" : "BT /F1 16 Tf 60 700 Td (Scope of SEP review) Tj ET";
            string[] objects = { "<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>",
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 600 800] /Resources <<>> >>",
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 600 800] /Resources << /Font << /F1 5 0 R >> >> /Contents 6 0 R >>",
                "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
                "<< /Length " + content.Length + " >>\nstream\n" + content + "\nendstream" };
            var file = new StringBuilder("%PDF-1.4\n");
            var offsets = new StringBuilder("xref\n0 7\n0000000000 65535 f \n");
            for (int i = 0; i < objects.Length; i++)
            {
                offsets.Append(file.Length.ToString("D10") + " 00000 n \n");
                file.Append((i + 1) + " 0 obj\n" + objects[i] + "\nendobj\n");
            }
            string end = "trailer\n<< /Size 7 /Root 1 0 R >>\nstartxref\n" + file.Length + "\n%%EOF\n";
            File.WriteAllText(path, file.ToString() + offsets + end, Encoding.ASCII);
        }

        private static void RejectMaterial(Action operation, string message)
        {
            try { operation(); }
            catch (IOException) { return; }
            catch (InvalidDataException) { return; }
            catch (System.Xml.XmlException) { return; }
            throw new Exception(message);
        }

        private static void MaterialStorageChecks(string dir)
        {
            SampleOffice(dir);
            var token = CancellationToken.None;
            Func<string,MaterialReader> load = name => MaterialReader.Read(Path.Combine(dir, name), token);
            var slides = load("评审材料.pptx").Parts;
            Must(slides.Count == 3 && slides[0].Text.Contains("SEP review") && slides[1].Location == "幻灯片 1 · 演讲者备注" &&
                slides[1].Text.Contains("规范") && slides[2].Location == "幻灯片 2", "Slides, notes relation or presentation order.");
            var word = load("项目说明.docx").Parts;
            Must(word.Count == 3 && word[0].Text == "项目起点" && word[1].Text.Contains("初步分析") &&
                word[1].Location == "表 1 · 第 1 行" && word[2].Text == "复核时间", "Word paragraphs, revisions or tables.");
            var book = load("对照表.xlsx").Parts.Single();
            Must(book.Location == "条款 · 第 16 行" && book.Text == "TS 38.331  |  标准必要专利  |  4", "Workbook mapping or cell contents.");
            SamplePdf(Path.Combine(dir, "范围.pdf"), false);
            SamplePdf(Path.Combine(dir, "空白.pdf"), true);
            var pdf = load("范围.pdf");
            Must(pdf.Parts.Single().Text.Contains("SEP review") && pdf.Parts[0].Location == "第 2 页" && pdf.EmptyPages == 1,
                "Embedded PDF reader or page locations.");
            RejectMaterial(() => load("空白.pdf"), "Empty PDF accepted.");
            MaterialZip(Path.Combine(dir, "异常.docx"), "word/document.xml", "<!DOCTYPE doc [<!ENTITY x 'unsafe'>]><doc>&x;</doc>");
            RejectMaterial(() => load("异常.docx"), "DTD was accepted.");
            const string oldText = "第一行\n\n第二行 旧稿证据";
            string text = Path.Combine(dir, "草稿.txt");
            File.WriteAllText(text, oldText, Encoding.GetEncoding(936));
            Must(load("草稿.txt").Parts[1].Location == "第 3 行" && load("草稿.txt").Parts[1].Text.Contains("旧稿证据"), "Legacy Chinese text.");
            File.WriteAllText(Path.Combine(dir, "notes.md"), new string('Z', 949) + "🙂" + new string('a', 1300), Encoding.Unicode);
            Must(load("notes.md").Parts.Count == 3 && load("notes.md").Parts[1].Text.StartsWith("🙂"), "Long paragraph split.");
            var store = new MaterialLibrary(Path.Combine(dir, "Storage"));
            var first = store.Save(new MaterialProject { Name = "项目一", Terms = "evidence = 证据\nSEP = 标准必要专利" });
            store.Select(first);
            RejectMaterial(() => store.Load("../"), "Invalid project id accepted.");
            RejectMaterial(() => store.Save(new MaterialProject { Name = "项目一" }), "Duplicate project.");
            var updated = store.Import(first, text, null, token);
            RejectMaterial(() => store.Save(first), "Stale revision overwrote a file.");
            RejectMaterial(() => store.Import(updated, text, null, token), "Duplicate content.");
            string detached = Path.Combine(dir, "移走.txt");
            File.Move(text, detached);
            Func<MaterialProject,string,int> hits = (project, term) => MaterialSearch.Find(store, project, term, token).Matches;
            Must(hits(updated, "evidence") == 2 && hits(updated, "旧稿") == 1, "Local search or bilingual term expansion.");
            Must(hits(store.Save(new MaterialProject { Name = "项目二" }), "旧稿") == 0, "Cross-project match.");
            updated = store.Change(updated, updated.Files[0], updated.Files[0].Toggle());
            Must(hits(updated, "旧稿") == 0, "Disabled document still searched.");
            File.WriteAllText(text, "新版条款\nSeptember");
            RejectMaterial(() => store.Import(updated, text, null, token), "Same-name document overwritten implicitly.");
            RejectMaterial(() => store.Import(updated, Path.Combine(dir, "空白.pdf"), updated.Files[0], token), "Unreadable replacement.");
            Must(store.Read(updated, updated.Files[0])[1].Text.Contains("旧稿"), "Failed import discarded old version.");
            updated = store.Import(updated, text, updated.Files[0], token);
            Must(updated.Files[0].Excluded, "Replacing enabled an excluded document.");
            updated = store.Change(updated, updated.Files[0], updated.Files[0].Toggle());
            Must(hits(updated, "新版条款") == 1 && hits(updated, "旧稿") == 0 && hits(updated,"SEP") == 1, "Replacement or short acronym boundary.");
            string extract = Path.Combine(dir, "Storage", updated.Id, updated.Files[0].Id + ".json");
            using (File.Open(extract, FileMode.Open, FileAccess.Read, FileShare.Read))
                RejectMaterial(() => store.Change(updated, updated.Files[0], null), "Removal of locked copy.");
            Must(store.Load(updated.Id).Revision == updated.Revision && hits(updated, "新版条款") == 1, "Unable to restore locked extract.");
            Must(!File.ReadAllText(Path.Combine(dir, "Storage", updated.Id, "project.json")).Contains("新版条款"), "Manifest includes cached text.");
            updated = store.Change(updated, updated.Files[0], null);
            Must(File.ReadAllText(text).Contains("新版") && File.ReadAllText(detached, Encoding.GetEncoding(936)) == oldText &&
                store.Load(store.ActiveId()).Files.Count == 0, "Source changed after removing extract.");
            string unknown = Path.Combine(dir, "Storage", updated.Id, "do-not-remove.txt");
            File.WriteAllText(unknown, "test");
            RejectMaterial(() => store.Recycle(updated, folder => { throw new Exception("Unexpected recycle"); }), "Unmanaged file allowed.");
            File.Delete(unknown);
            string recycled = null;
            store.Recycle(updated, folder => recycled = folder);
            Must(recycled == Path.GetDirectoryName(unknown) && store.ActiveId() == "", "Recycled wrong folder or left active choice.");
            var csv = Path.Combine(dir, "large.csv");
            File.WriteAllLines(csv, Enumerable.Range(1, 10000).Select(n => "row" + n + ",演示数据,technical review,TS 38.331,confirm scope of the sample"), Encoding.UTF8);
            var large = store.Save(new MaterialProject { Name = "一万条" });
            large = store.Import(large, csv, null, token);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var many = MaterialSearch.Find(store, large, "Could you confirm the scope of TS 38.331?", token);
            long firstMs = timer.ElapsedMilliseconds;
            timer.Restart();
            var second = MaterialSearch.Find(store, large, "Could you confirm the scope of TS 38.331?", token);
            Must(many.Matches == 10000 && second.Hits.Count == 60 && hits(large, "row8472") == 1, "Result cap or numeric ID.");
            Console.WriteLine("PASS  10000-row CSV local lookup, first {0} ms, repeat plus exact ID {1} ms", firstMs, timer.ElapsedMilliseconds);
            try { store.Import(large, text, null, new CancellationToken(true)); throw new Exception("Ignored cancellation."); }
            catch (OperationCanceledException) { Must(store.Load(large.Id).Files.Count == 1, "Partial canceled import."); }
            Console.WriteLine("PASS  Office relationships, speaker notes, PDF pages, text encodings, local project isolation, deduplication, update and removal");
        }

        private static void ShowMaterialsOffscreen(MaterialsDesk panel)
        {
            var w = panel.Window;
            w.WindowStartupLocation = WindowStartupLocation.Manual;
            w.Left = -15000; w.Top = -15000; w.ShowInTaskbar = false; w.ShowActivated = false;
            w.Show();
        }

        private static async Task MaterialChecks(string root)
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, "Materials")).FullName;
            await Task.Run(() => MaterialStorageChecks(dir));
            string label = "";
            var path = Path.Combine(dir, "Projects");
            var panel = new MaterialsDesk(path, () => "Can you explain the scope of the SEP review? 标准必要专利的比对范围是什么？", name => label = name);
            ShowMaterialsOffscreen(panel);
            var w = panel.Window;
            Func<string,TextBox> box = name => (TextBox)w.FindName(name);
            Func<string,Button> action = name => (Button)w.FindName(name);
            var list = (ListBox)w.FindName("Files");
            var results = (ListBox)w.FindName("Results");
            var picker = (ComboBox)w.FindName("ProjectPicker");
            var library = new MaterialLibrary(path);
            using (var server = new Fixture())
            try
            {
                w.Width = 1030; w.Height = 722;
                Snap(w, Path.Combine(dir, "empty.png"));
                box("ProjectName").Text = "标准必要专利 · 技术交流";
                box("Background").Text = "与技术团队核对分析范围和规范版本。今天先确认待核实的条款，周五同步进展。";
                box("Terms").Text = "SEP = 标准必要专利\nclaim chart = 权利要求对照表";
                box("Limits").Text = "只讨论技术比对。授权范围和报价由商务团队另行确认。";
                Press(action("SaveProject"));
                string id = library.ActiveId();
                Must(id != "" && label.Contains("技术交流") && picker.Items.Count == 1, "Could not activate new project.");
                string[] inputs = { "项目说明.docx", "评审材料.pptx", "对照表.xlsx", "异常.docx", "范围.pdf", "空白.pdf" };
                await panel.Import(inputs.Select(x => Path.Combine(dir, x)).ToArray(), null);
                Must(list.Items.Count == 4 && action("Details").IsVisible && library.Load(id).Files.Count == 4, "Mixed import did not isolate bad files.");
                list.SelectedIndex = 1;
                await Until(() => box("Preview").Text.Contains("TS 38.331"), "slide preview", server);
                Press(action("Next"));
                Must(box("Preview").Text.Contains("示例条款"), "Missing notes preview.");
                Snap(w, Path.Combine(dir, "files.png"));
                Press(action("Toggle"));
                Must(library.Load(id).Files[1].Excluded, "Disable action.");
                Press(action("Toggle"));
                box("Query").Text = "38.331";
                Press(action("Search"));
                await Until(() => action("Search").IsEnabled, "technical lookup", server);
                await Task.Delay(50);
                Must(box("Preview").SelectedText == "38.331", "Highlight offset after a slide line break.");
                Press(action("UseQuestion"));
                await Until(() => action("Search").IsEnabled, "search by question", server);
                Must(results.Items.Count >= 4 && box("Query").Text.Contains("SEP") && box("Preview").Text.Length > 0, "Question lookup.");
                await Task.Delay(60);
                Must(box("Preview").SelectedText.Length > 0, "Question search highlight missing.");
                Snap(w, Path.Combine(dir, "search.png"));
                w.Width = 760; w.Height = 520; await Task.Delay(60);
                Snap(w, Path.Combine(dir, "narrow.png"));
                Press(action("BackToFiles"));
                await Until(() => box("Preview").Text.Contains("TS 38.331"), "return to file preview", server);
                Snap(w, Path.Combine(dir, "narrow-files.png"));
                Press(action("NewProject"));
                Must(list.Items.Count == 0 && label == "" && library.ActiveId() == "" && box("Preview").Text == "", "Previous project leaked into new project.");
                box("ProjectName").Text = "另一个项目";
                Press(action("SaveProject"));
                picker.SelectedItem = picker.Items.Cast<MaterialProject>().Single(x => x.Id == id);
                Must(list.Items.Count == 4 && label.Contains("技术交流") && library.ActiveId() == id, "Switching projects.");
                box("ProjectName").Text = "更新项目";
                Press(action("SaveProject"));
                Must(library.Load(id).Name == label && label == "更新项目", "Rename lost project.");
                Press(action("Detach"));
                Must(library.ActiveId() == "" && list.Items.Count == 0 && picker.Items.Count == 2, "Detach did not preserve project.");
                Must(server.Requests == 0, "Unexpected service request.");
                Console.WriteLine("PASS  Materials window, mixed batch, local lookup, preview navigation, toggle, switch, rename and detach");
            }
            finally { w.Close(); }
        }

        private static async Task CheckQuestionLookup(MainDesk desk, Preferences settings, Fixture server)
        {
            int requests = server.Requests;
            var library = new MaterialLibrary(settings.MaterialsRoot);
            var project = library.Save(new MaterialProject { Name = "示例项目", Background = "deadline 仅供本地检索", Limits = "local-only-42" });
            library.Select(project);
            var panel = desk.PrepareMaterials();
            ShowMaterialsOffscreen(panel);
            try
            {
                Press((Button)desk.Window.FindName("FindMaterials"));
                var w = panel.Window;
                await Until(() => ((Button)w.FindName("Search")).IsEnabled, "local lookup from reply panel", server);
                Must(((TextBox)w.FindName("Preview")).Text.Contains("仅供本地检索") &&
                    ((TextBox)w.FindName("Query")).Text.Contains(Fixture.English[0]) &&
                    server.Requests == requests, "Question lookup failed, or triggered a request.");
            }
            finally { panel.Window.Close(); }
        }
    }
}
