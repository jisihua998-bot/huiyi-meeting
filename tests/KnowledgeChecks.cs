using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Huiyi
{
    internal static partial class Checks
    {
        private sealed class KnowledgeFixture : HttpMessageHandler
        {
            internal int Calls;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                var body=Json.Read(await request.Content.ReadAsStringAsync());
                var format=Json.Obj(Json.Obj(body,"text"),"format");
                string name=Json.Str(format,"name"), input=Json.Str(body,"input");
                if (name=="" || name=="meeting_captions")
                {
                    var packet=Json.Read(input);
                    Must(Json.Str(packet,"terminology").Contains("专利池") && !input.Contains("NDA") && !input.Contains("第一轮") &&
                        !input.Contains("报告底稿.txt") && !input.Contains("FerryPack"),"Unexpected information in live translation.");
                    if (name=="meeting_captions") return MeetingResponse(Json.Encode(new {captions=new[]{
                        new {english="Check the patent pool.",chinese="请核对专利池。"}
                    }}));
                    return MeetingResponse("Check the patent pool.");
                }
                Calls++;
                Must(request.Headers.Authorization.Parameter=="fixture" && request.RequestUri.Host=="fixture","Unexpected destination.");
                Must(input.Contains("报告底稿.txt") && input.Contains("暂定周五") && input.Contains("标准必要专利") &&
                    !input.Contains("保密协议") && !input.Contains("请勿发送") && !input.Contains("prefs.json"),
                    "Material selection or scope changed for "+name+" "+input);
                if (name=="meeting_terminology")
                {
                    Must(input.Contains("法锐包") && input.Contains("S E P"),"Proof did not receive raw turns.");
                    Must(Json.Encode(format).Contains("recognized_terms"),"Missing automatic vocabulary capture.");
                    return MeetingResponse(Json.Encode(new {recognized_terms=new[]{
                        new {id="T000001",word="专利池",translation="patent pool"},
                        new {id="T000001",word="无中生有",translation="unspoken"}
                    },findings=new[]{
                        new {id="T000001",heard="法锐包",term="FerryPack",occurrence=1,kind="check",reason="同音项目名",evidence="推测"},
                        new {id="T000001",heard="12项",term="24项",occurrence=1,kind="replace",reason="核对",evidence="D1"},
                        new {id="T000001",heard="不能",term="可以",occurrence=1,kind="check",reason="核对",evidence="D1"}
                    }}));
                }
                Must(input.Contains("FerryPack"),"Minutes did not see the reviewed spelling.");
                var item=new {section="项目评审",subsection="",label="报告提交日期",category="topic",
                    text="建议将标准必要专利报告的截止日期改为周一。",owner="",due="",sources=new[]{"T000001"}};
                if (name=="meeting_minutes")
                    return MeetingResponse(Json.Encode(new {title="报告评审纪要",overview="讨论报告的提交安排。",items=new[]{item}}));
                Must(name=="meeting_minutes_review" && Json.Encode(format).Contains("material_notes"),"Missing material note contract.");
                return MeetingResponse(Json.Encode(new {title="报告评审纪要",overview="讨论报告的提交安排。",items=new[]{item},uncertain_terms=new string[0],
                    material_notes=new[]{
                        new {item=1,document="D1",quote="截止日期暂定周五",turn="T000001",spoken="截止日期改为周一",kind="edit",note="提议将周五改为周一，待确认后更新。"},
                        new {item=1,document="D1",quote="原文没有这段",turn="T000001",spoken="截止日期改为周一",kind="comment",note="虚构资料"},
                        new {item=1,document="D1",quote="暂定周五",turn="T000001",spoken="当场表决通过",kind="edit",note="虚构发言"},
                        new {item=1,document="D99",quote="暂定周五",turn="T000001",spoken="改为周一",kind="edit",note="虚构文件"}
                    }}));
            }
        }
        private static void KnowledgeWindow(Window w)
        {
            w.WindowStartupLocation=WindowStartupLocation.Manual;
            w.Left=w.Top=-15000;
            w.ShowInTaskbar=false;
            w.ShowActivated=false;
            w.Show();
        }
        private static async Task KnowledgeChecks(string root, Provider provider)
        {
            string dir=Path.Combine(root,"Knowledge-"+provider), records=Path.Combine(dir,"records");
            Directory.CreateDirectory(dir);
            var settings=new Preferences(Path.Combine(dir,"prefs.json"));
            var profile=new ApiProfile(provider,"fixture");
            settings.Save(profile);
            var lib=new MaterialLibrary(settings.MaterialsRoot);
            var project=lib.Save(new MaterialProject {Name="报告评审",Background="本轮评审聚焦提交安排。",Terms="SEP = 标准必要专利\nNDA = 保密协议"});
            var token=CancellationToken.None;
            string path=Path.Combine(dir,"报告底稿.txt");
            const string original="标准必要专利报告截止日期暂定周五。";
            File.WriteAllText(path,original);
            project=lib.Import(project,path,null,token);
            lib.Select(project);
            var other=lib.Save(new MaterialProject {Name="另一项目",Terms="SEP = 请勿发送"});
            var bank=new TermBank(settings);
            var fixture=new KnowledgeFixture();
            var tracks=new[]{new MeetingTrack {Id="mic",Label="麦克风"}};
            string folder;
            using (var http=new HttpClient(fixture))
            {
                var api=new Translator(http,new Uri("https://fixture/open"),new Uri("https://fixture/deep")) {Bank=bank};
                var client=new MinutesClient(api);
                using (var meeting=MeetingArchive.Create(records,"第一轮评审",tracks))
                {
                    folder=meeting.Folder;
                    meeting.FinalizeRecording(80000);
                    var knowledge=meeting.Knowledge=new MeetingKnowledge(meeting,settings);
                    Must(!knowledge.Linked,"Silently attached active live project.");
                    knowledge.Bind(project.Id);
                    Must(knowledge.Context("请调整第一行。",1,token).Documents.Single().Text==original,"Explicit reference missed.");
                    string longText=new string('甲',12400)+" 请把截止日期改为周一。 "+new string('乙',52000);
                    Must(knowledge.Context(longText,1,token).Documents.Single().Text==original,"Revision between long transcript samples missed.");
                    var draft=ExampleTranscript(1);
                    var turn=draft.Turns.Single();
                    turn.StartMs=64200; turn.EndMs=72000;
                    turn.Text="法锐包的 S E P 标准必要专利报告，请把截止日期改为周一。12项不能删。另议专利池。";
                    meeting.ReplaceTranscript(draft);
                    Must(turn.Text.Contains("SEP") && turn.RawText.Contains("S E P") && knowledge.IndexWarning=="",
                        "Offline first pass, raw text or local index failed. "+knowledge.IndexWarning);
                    Must(File.ReadAllText(Path.Combine(meeting.Drafts,MeetingArchive.RawDraft)).Contains("法锐包"),"Missing original draft.");
                    var minutes=await client.GenerateAsync(meeting,profile,s=>{},token);
                    Must(fixture.Calls==3,"Unexpected extra requests.");
                    var updated=meeting.Transcript.Turns.Single();
                    Must(updated.Text.Contains("FerryPack") && updated.Text.Contains("12项不能删") && updated.RawText.Contains("法锐包"),
                        "Default adoption or protected quantities changed. "+updated.Text);
                    Must(bank.Hints("patent pool").Contains("专利池") && bank.Hints("unspoken")=="","Term capture lacked a source.");
                    Must((await api.RunAsync(profile,"请核对专利池。",true,null,token)).Contains("patent pool"),"Keyboard term lost.");
                    var caption=await api.CaptionsAsync(profile,"Check the patent pool.","",true,token);
                    Must(caption.Cues.Single().Chinese.Contains("专利池"),"Caption term lost.");
                    minutes.Save(meeting);
                    var stored=MeetingMinutes.Load(meeting,provider.ToString());
                    Must(stored.SkippedNotes==3 && stored.Items.Single().Documents.Single().Quoted=="截止日期暂定周五","Unsupported sources published.");
                    string md=File.ReadAllText(Path.Combine(meeting.Drafts,MeetingMinutes.DraftName(minutes.Provider)));
                    string link=Directory.GetFiles(Path.Combine(meeting.Drafts,"资料引用"),"*.txt").Single();
                    Must(md.Contains("./资料引用/"+Path.GetFileName(link)) && md.Contains("报告底稿.txt") && !md.Contains("虚构") &&
                        File.ReadAllText(link).Contains(original) && File.ReadAllText(path)==original,"Broken link or modified input document.");
                    string manual = md + "\n附记。";
                    string current = Path.Combine(meeting.Drafts, MeetingMinutes.DraftName(minutes.Provider));
                    File.WriteAllText(current, manual);
                    minutes.Save(meeting);
                    var history = Path.Combine(meeting.Folder, "历次稿件");
                    Must(Directory.GetFiles(history, "*.md").Any(p => File.ReadAllText(p) == manual) &&
                        File.ReadAllText(Path.Combine(history, "资料引用", Path.GetFileName(link))) == File.ReadAllText(link),
                        "Archived minutes lost manual edits or linked document excerpt.");
                    knowledge.Remember();
                    Must(knowledge.IndexWarning=="" && bank.Mentions().Count(m=>m.Heard=="法锐包" && m.Start==64200 && m.End==72000)==1,
                        "Duplicate mentions or missing times. "+knowledge.IndexWarning);
                    string rules="";
                    string request=api.WithTerms("{}", "法锐包",ref rules);
                    Must(request.Contains("FerryPack") && !request.Contains("第一轮") && !request.Contains("NDA") &&
                        bank.Reading("The SEP report",5).Contains("标准必要专利"),"Vocabulary missing or history in live prompts.");
                    lib.Select(other);
                    Must(bank.Hints("法锐包")=="" && bank.Hints("SEP").Contains("请勿发送"),"Cross-project leak.");
                }
                using (var reopened=MeetingArchive.Open(folder))
                {
                    var info=reopened.Knowledge=new MeetingKnowledge(reopened,settings);
                    Must(info.ProjectId==project.Id && info.Project.Name==project.Name,"Changed selection re-bound old meeting.");
                    lib.Select(project);
                    await client.GenerateAsync(reopened,profile,s=>{},token);
                    Must(fixture.Calls==3,"Unchanged project data bypassed cache.");
                }
                var desk=new MeetingDesk(settings,records,null,null,client,(w,s)=>false,LocalSpeechWorker.Installed());
                KnowledgeWindow(desk.Window);
                try
                {
                    Press((Button)desk.Window.FindName("OpenMeeting"));
                    var linkDialog=desk.Window.Dispatcher.InvokeAsync(new Func<Task>(async ()=>{
                        var link=Application.Current.Windows.OfType<Window>().First(w=>w.Owner==desk.Window);
                        try
                        {
                            await Task.Delay(70);
                            var projects=(ComboBox)link.FindName("Projects");
                            Must(((MaterialProject)projects.SelectedItem).Id==project.Id && ((RadioButton)link.FindName("This")).IsChecked==true,
                                "Wrong default project or meeting.");
                            Snap(link,Path.Combine(dir,"link.png"));
                            ((RadioButton)link.FindName("Next")).IsChecked=true;
                            projects.SelectedItem=projects.Items.OfType<MaterialProject>().Single(x=>x.Id==other.Id);
                            Press((Button)link.FindName("Apply"));
                        }
                        finally { if (link.IsVisible) link.Close(); }
                    }));
                    Press((Button)desk.Window.FindName("LinkProject"));
                    await linkDialog.Task.Unwrap();
                    Must(((TextBlock)desk.Window.FindName("ProjectLink")).Text.Contains(other.Name),"Missing one-shot project selection.");
                    ((TabItem)desk.Window.FindName("MinutesTab")).IsSelected=true;
                    await Task.Delay(100);
                    desk.Window.UpdateLayout();
                    Must(((TextBlock)desk.Window.FindName("ProjectLink")).Text.Contains(project.Name),"Missing project binding label.");
                    var note=Descendants<Expander>(desk.Window).Single(x=>x.DataContext is DocumentNote);
                    note.IsExpanded=true;
                    await Task.Delay(80);
                    Snap(desk.Window,Path.Combine(dir,"minutes.png"));
                }
                finally { desk.Window.Close(); }
                using (var next=MeetingArchive.Create(records,"第二轮评审",tracks))
                {
                    next.FinalizeRecording(32000);
                    var info=next.Knowledge=new MeetingKnowledge(next,settings);
                    info.Bind(project.Id);
                    var draft=ExampleTranscript(1);
                    draft.Turns[0].Text="请核对法锐包的 SEP 报告。";
                    draft.Turns[0].StartMs=14000; draft.Turns[0].EndMs=18300;
                    next.ReplaceTranscript(draft);
                    Must(next.Transcript.Turns.Single().Text.Contains("FerryPack") && bank.Mentions().Count(m=>m.Heard=="法锐包")==2,
                        "Recommendation was not reused in a later meeting.");
                    var ui=new BankDesk(settings,next);
                    KnowledgeWindow(ui.Window);
                    try
                    {
                        var words=(ListBox)ui.Window.FindName("Words");
                        words.SelectedItem=words.Items.Cast<BankTerm>().Single(t=>t.Word=="FerryPack");
                        Must(((ListBox)ui.Window.FindName("History")).Items.Count==2,"Wrong term history displayed.");
                        await Task.Delay(90);
                        Snap(ui.Window,Path.Combine(dir,"bank.png"));
                        ((TextBox)ui.Window.FindName("Meaning")).Text="项目代号";
                        ((ComboBox)ui.Window.FindName("Level")).SelectedIndex=(int)TermLevel.Fixed;
                        Press((Button)ui.Window.FindName("Save"));
                        Must(ui.Changed && bank.Hints("法锐包").Contains("项目代号"),"Could not edit the recommended term.");
                    }
                    finally { ui.Window.Close(); }
                    var sheet=new TermSheet(next,client.Terminology,settings,(w,s)=>false);
                    KnowledgeWindow(sheet.Window);
                    try
                    {
                        await Task.Delay(70);
                        Snap(sheet.Window,Path.Combine(dir,"terms.png"));
                        var fields=Descendants<TextBox>((ListBox)sheet.Window.FindName("Terms")).Where(t=>t.DataContext is TermRow).ToList();
                        Must(fields.Any(t=>t.Text=="FerryPack" && ((TermRow)t.DataContext).Heard=="法锐包") &&
                            fields.Any(t=>t.Text=="SEP") && !Descendants<TextBlock>(sheet.Window).Any(x=>x.Text.Contains("已沿用 FerryPack")),
                            "Recommended writing should be editable in the right column.");
                    }
                    finally { sheet.Window.Close(); }
                    var table=new TermTable(next);
                    table.Rows.Single(r=>r.Heard=="法锐包").Correction="LOCAL";
                    table.Save();
                    Must(table.Apply(true)==1 && next.Transcript.Turns.Single().Text.Contains("LOCAL") && bank.Hints("LOCAL")=="" &&
                        bank.Hints("法锐包").Contains("FerryPack"),"Meeting-only update leaked.");
                    var saved=bank.Read().Single(t=>t.Word=="FerryPack");
                    var observed=saved.Copy();
                    observed.Level=TermLevel.Observed; bank.Save(observed,saved);
                    info.Refresh();
                    Must(bank.Hints("法锐包")=="" && !info.MayAdopt("法锐包","FerryPack"),"Observed term used as advice.");
                    var disabled=observed.Copy();
                    disabled.Level=TermLevel.Disabled; bank.Save(disabled,observed);
                    info.Refresh();
                    info.Remember();
                    Must(bank.Hints("法锐包")=="" && bank.Mentions().Count(m=>m.TermId==disabled.Id)==2,"Disabled term active or history lost.");
                    bank.Save(new BankTerm {Word="Atlas",Aliases="阿特",Scope=project.Id},null);
                    bank.Save(new BankTerm {Word="Artes",Aliases="阿特",Scope=project.Id},null);
                    info.Refresh();
                    Must(!info.MayAdopt("阿特","Atlas"),"Ambiguous mapping applied.");
                    var pinned=bank.Read().Single(t=>t.Word=="Atlas");
                    var pinnedEdit=pinned.Copy(); pinnedEdit.Level=TermLevel.Fixed;
                    bank.Save(pinnedEdit,pinned); info.Refresh();
                    Must(info.MayAdopt("阿特","Atlas") && !info.MayAdopt("阿特","Artes"),"Fixed spelling lost priority.");
                    bank.Save(new BankTerm {Word="ASR",Meaning="自动语音识别",Level=TermLevel.Fixed},null);
                    lib.Select(other);
                    Must(bank.Hints("ASR").Contains("自动语音识别") && bank.Hints("ASRX")=="","Global term or word boundary failed.");
                    project.Background="更新后的说明";
                    lib.Save(project);
                    bool stale=false;
                    try { info.Check(); } catch (MeetingError) { stale=true; }
                    Must(stale,"Stale binding accepted.");
                }
            }
            Console.WriteLine("PASS  "+provider+" linked proof, automatic term adoption, history by segment, scope and grade, UI, verified document references and local snapshots");
        }
    }
}
