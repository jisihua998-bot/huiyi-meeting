using System;
using System.Collections;
using System.Collections.Generic;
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
        private sealed class TermSheetFixture : HttpMessageHandler
        {
            internal int Extractions, Reviews;
            internal string LastReview;
            internal ApiProfile Profile;
            internal bool BatchTest, Replaced;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
            {
                var body = Json.Read(await req.Content.ReadAsStringAsync());
                string name=Json.Str(Json.Obj(Json.Obj(body,"text"),"format"),"name");
                Must(Json.Str(body,"model")==Profile.MeetingModel && req.RequestUri.AbsolutePath==
                    (Profile.Service==Provider.OpenAI ? "/open" : "/deep"), "Wrong term extraction service or model.");
                var input=Json.Read(Json.Str(body,"input"));
                var context=Json.Obj(input,"review");
                var previous=((IList)context["previous_draft"]).Cast<Dictionary<string,object>>().ToList();
                if (name=="meeting_term_candidates")
                {
                    Extractions++;
                    if (Replaced)
                    {
                        Must(previous.Count==1 && Json.Str(previous[0],"id")=="T000002" &&
                            Json.Str(previous[0],"text").Contains("Ericsson讨论 SEP") &&
                            !Json.Str(previous[0],"text").Contains("STATUS") && ((IList)context["confirmed_terms"]).Count==0,
                            "Re-transcription attached a prior turn by reused ID or silently copied old edits.");
                        return MeetingResponse("{\"candidates\":[]}");
                    }
                    if (BatchTest)
                    {
                        var ids=((IList)input["targets"]).Cast<Dictionary<string,object>>().Select(t=>Json.Str(t,"id")).ToArray();
                        Must(previous.Count==ids.Length && previous.All(t=>ids.Contains(Json.Str(t,"id"))) && ids.Length<=220,
                            "A review attached unrelated paragraphs of the previous transcript.");
                        return MeetingResponse("{\"candidates\":[]}");
                    }
                    if (Extractions==1) Must(previous.Count==0, "Invented a previous version.");
                    else Must(previous.Any(p=>Json.Str(p,"text").Contains("爱立信")),"Candidate extraction lost the last edited draft.");
                    return MeetingResponse(Json.Encode(new {candidates=new[]{
                        new {id="T000001",heard="爱立新",term="爱立芯"},new {id="T000002",heard="爱立新",term="爱立芯"},
                        new {id="T000001",heard="王明",term="王明"},new {id="T000001",heard="S E P",term="SEP"},
                        new {id="T000002",heard="AT",term="AT"},new {id="T000002",heard="凭空捏造",term="凭空捏造"},
                        new {id="T000003",heard="法兰德",term="FRAND"}
                    }}));
                }
                Must(name=="meeting_terminology","Unexpected term request.");
                Reviews++;
                LastReview=Json.Str(body,"input");
                Must(previous.Count==3 && Json.Str(previous[0],"text")=="王明在爱立信讨论 S E P，原文保留爱立新。" &&
                    ((IList)context["confirmed_terms"]).Count==1 && !LastReview.Contains("尚未应用"),
                    "Previous version, approved mapping or unsaved corrections mixed.");
                return MeetingResponse(Json.Encode(new {findings=new[]{
                    new {id="T000001",heard="爱立新",occurrence=1,kind="replace",term="错误覆盖",evidence="术语表",reason="fixture"},
                    new {id="T000001",heard="S E P",occurrence=1,kind="replace",term="SEP",evidence="拼写",reason="缩写"}
                }}));
            }
        }

        private static void CheckTermPrefill(string root)
        {
            string dir=Path.Combine(root,"prefill");
            var settings=new Preferences(Path.Combine(dir,"prefs.json"));
            var bank=new TermBank(settings);
            var tracks=new[]{new MeetingTrack{Id="mic",Label="Mic"}};
            using (var archive=MeetingArchive.Create(dir,"对照表兼容",tracks))
            {
                archive.FinalizeRecording(1000);
                archive.Knowledge=new MeetingKnowledge(archive,settings);
                var draft=ExampleTranscript(2);
                draft.Turns[0].Text="法兰德和 SXP，王明、甲方、爱立新。";
                draft.Turns[1].Text="法兰德与爱立新。";
                archive.ReplaceTranscript(draft);
                var sheet=new TermTable(archive);
                var name=sheet.Add("爱立新"); name.Hits[1].Use=false;
                sheet.Add("王明");
                sheet.Add("法兰德");
                sheet.Save();
                string path=Path.Combine(archive.Folder,"术语对照表.json");
                var legacy=MeetingFiles.Read<TermTable.SavedSheet>(path);
                MeetingFiles.WriteText(path,MeetingFiles.Encode(new {legacy.Source,
                    Rows=legacy.Rows.Select(r=>new {r.Heard,Correction=r.Heard=="王明" ? "王铭" : "",r.Skipped}).ToArray()}));
                sheet=new TermTable(archive);
                name=sheet.Rows.Single(r=>r.Heard=="爱立新");
                var person=sheet.Rows.Single(r=>r.Heard=="王明");
                Must(!person.Automatic && !sheet.Recommend(person,"王鸣") && person.Correction=="王铭" &&
                    !name.Hits[1].Use && sheet.Rows.All(r=>r.Correction.Length>0),"Legacy edits, exclusions or blank fields lost.");
                Must(sheet.Recommend(name,"爱立信") && sheet.Recommend(sheet.Rows.Single(r=>r.Heard=="SXP"),"SEP"),
                    "Existing rows could not receive suggestions.");
                var keep=sheet.Add("甲方");
                Must(keep.Correction=="甲方" && keep.Automatic,"Supplemented term was left blank.");
                sheet.Save();
                Must(archive.Transcript==draft && !bank.Read().Any(t=>t.Word=="爱立信"),"Saved proposal was already applied.");
                sheet=new TermTable(archive);
                Must(sheet.PendingCount==3 && sheet.Apply()==3 && archive.Transcript.Turns[0].Text=="法兰德和 SEP，王铭、甲方、爱立信。" &&
                    archive.Transcript.Turns[1].Text==draft.Turns[1].Text,"Unexpected auto-replacement scope.");
                Must(archive.Transcript.Proof.Findings.Count(f=>f.Manual)==1 &&
                    bank.Read().Single(t=>t.Word=="爱立信").Level==TermLevel.Suggested &&
                    bank.Read().Single(t=>t.Word=="王铭").Level==TermLevel.Fixed &&
                    !bank.Read().Any(t=>t.Word=="甲方"),"Prefill incorrectly confirmed a term.");
                var again=new TermTable(archive);
                int version=archive.Transcript.Revision;
                Must(again.PendingCount==0 && again.Apply()==0 && archive.Transcript.Revision==version,
                    "An unchanged sheet created a spurious revision.");
                again.Rows.Single(r=>r.Heard=="爱立新").Correction="爱立新";
                again.Save();
                Must(again.Apply(true)==1 && archive.Transcript.Turns[0].Text.EndsWith("爱立新。") &&
                    archive.Transcript.Turns[0].RawText==draft.Turns[0].Text,"Explicit restore or original transcript lost.");
            }
            using (var next=MeetingArchive.Create(dir,"次日",tracks))
            {
                next.FinalizeRecording(1000);
                next.Knowledge=new MeetingKnowledge(next,settings);
                var draft=ExampleTranscript(1);
                draft.Turns[0].Text="SXP 与爱立新。";
                next.ReplaceTranscript(draft);
                Must(draft.Turns[0].Text=="SEP 与爱立信。","Original acronym blocked the learned alias or one-off override leaked.");
            }
        }

        private static async Task TermSheetChecks(string root)
        {
            CheckTermPrefill(root);
            var tracks=new[]{new MeetingTrack{Id="mic",Label="Mic"}};
            foreach (var service in new[]{Provider.OpenAI,Provider.DeepSeek})
            {
                var prefs=new Preferences(Path.Combine(root,"terms-"+service+".json"));
                prefs.Save(new ApiProfile(service,"fixture",service==Provider.OpenAI ? "gpt-6-luna" : Preferences.DeepSeekModel,false,"gpt-6.2-sol"));
                var fixture=new TermSheetFixture {Profile=prefs.Active};
                using (var http=new HttpClient(fixture))
                {
                    var client=new TerminologyClient(new Translator(http,new Uri("https://fixture/open"),new Uri("https://fixture/deep")));
                    string folder;
                    using (var archive=MeetingArchive.Create(Path.Combine(root,"term-sheets"),"技术标准讨论",tracks))
                    {
                        folder=archive.Folder;
                        archive.FinalizeRecording(120000);
                        var draft=ExampleTranscript(3);
                        draft.Turns[0].Text="王明在爱立新讨论 S E P，原文保留爱立新。";
                        draft.Turns[1].Text="STATUS 由爱立新给出。";
                        draft.Turns[2].Text="法兰德的具体含义。";
                        draft.Turns[1].StartMs=61000; draft.Turns[1].EndMs=64500;
                        draft.Turns[2].StartMs=65000; draft.Turns[2].EndMs=68000;
                        archive.ReplaceTranscript(draft);
                        var window=new TermSheet(archive,client,prefs,(w,s)=>false).Window;
                        window.WindowStartupLocation=WindowStartupLocation.Manual;
                        window.Left=window.Top=-15000; window.ShowActivated=false;
                        window.Show();
                        var save=(Button)window.FindName("Save");
                        try
                        {
                            var list=(ListBox)window.FindName("Terms");
                            var apply=(Button)window.FindName("Update");
                            Must(fixture.Extractions==0,"Opening a term sheet sent data to the provider.");
                            Press((Button)window.FindName("Extract"));
                            for (int i=0; i<250 && !save.IsEnabled; i++) await Task.Delay(20);
                            var rows=list.Items.Cast<TermRow>().ToList();
                            Must(rows.Count(r=>r.Heard=="爱立新")==1 && rows.Any(r=>r.Heard=="王明") && rows.Any(r=>r.Heard=="法兰德")
                                && !rows.Any(r=>r.Heard=="AT" || r.Heard=="凭空捏造"), "Invalid candidate screen: "+((TextBlock)window.FindName("Status")).Text);
                            Must(rows.All(r=>r.Automatic && !String.IsNullOrWhiteSpace(r.Correction)) &&
                                rows.Single(r=>r.Heard=="S E P").Correction=="SEP" && rows.Single(r=>r.Heard=="王明").Correction=="王明",
                                "Missing proposal for existing acronym or new name.");
                            foreach (var skip in rows.Where(r=>r.Heard=="S E P" || r.Heard=="法兰德"))
                                skip.Hits.Single().Use=false;
                            var row=rows.Single(r=>r.Heard=="爱立新");
                            list.SelectedItem=row; list.ScrollIntoView(row); window.UpdateLayout();
                            var field=Descendants<TextBox>(list).Single(t=>t.DataContext==row);
                            Must(field.Text=="爱立芯" && Descendants<TextBox>(list).Any(t=>t.Text=="SEP"),
                                "AI proposal was not placed in the editable field.");
                            field.Text="爱立信";
                            var positions=(ListBox)window.FindName("Contexts");
                            window.UpdateLayout();
                            var boxes=Descendants<CheckBox>(positions).ToArray();
                            Must(boxes.Length==3 && row.Correction=="爱立信","Could not edit a candidate or locate all mentions.");
                            boxes[1].IsChecked=false; boxes[2].IsChecked=false;
                            Must(!apply.IsEnabled && !row.Hits[1].Use,"Unsaved changes could be applied.");
                            Press(save);
                            Must(archive.Transcript==draft && draft.Revision==1 && draft.Proof==null && apply.IsEnabled,
                                "Saving a table must not edit the transcript.");
                            Snap(window,Path.Combine(root,"term-sheet-"+service+".png"));
                            Press(apply);
                            Must(archive.Transcript.Turns[0].Text=="王明在爱立信讨论 S E P，原文保留爱立新。" &&
                                archive.Transcript.Turns[1].Text=="STATUS 由爱立新给出。" && fixture.Reviews==0,
                                "User replacement escaped the selected occurrences or required an API call.");
                            window.Width=660; window.Height=520;
                            await Task.Delay(80);
                            Snap(window,Path.Combine(root,"term-sheet-compact.png"));
                        }
                        finally { if (save.IsEnabled) Press(save); window.Close(); }
                    }
                    using (var archive=MeetingArchive.Open(folder))
                    {
                        var sheet=new TermTable(archive);
                        var company=sheet.Rows.Single(r=>r.Heard=="爱立新");
                        Must(company.Correction=="爱立信" && company.Hits.Count(h=>h.Use)==1 && sheet.Apply()==0,
                            "Saved choices changed on reopen or duplicate apply changed the transcript.");
                        sheet.Rows.Single(r=>r.Heard=="王明").Correction="尚未应用";
                        ExpectMeetingError(()=>sheet.Apply(),"Unsaved mapping was applied.");
                        sheet.Save();
                        MeetingFiles.WriteText(archive.GlossaryFile,"错误覆盖");
                        await client.EnsureAsync(archive,prefs.Active,s=>{},CancellationToken.None);
                        Must(archive.Transcript.Turns[0].Text=="王明在爱立信讨论 SEP，原文保留爱立新。" &&
                            archive.Transcript.Proof.Findings.Count(f=>f.Manual)==1,"Reproof overwrote the human correction or froze the entire turn.");
                        await client.CandidatesAsync(archive,prefs.Active,s=>{},CancellationToken.None);
                        var update=new TermTable(archive);
                        update.Rows.Single(r=>r.Heard=="王明").Correction="";
                        update.Rows.Single(r=>r.Heard=="爱立新").Correction="Ericsson";
                        update.Save();
                        Must(update.Apply()==1 && archive.Transcript.Turns[0].Text=="王明在Ericsson讨论 SEP，原文保留爱立新。" &&
                            File.ReadAllText(Path.Combine(archive.Drafts,MeetingArchive.RawDraft)).Contains("爱立新讨论 S E P") &&
                            File.ReadAllText(Path.Combine(archive.Drafts,MeetingArchive.ReviewedDraft)).Contains("Ericsson讨论 SEP") &&
                            Directory.GetFiles(Path.Combine(folder,"历次稿件"),"*校对逐字稿.txt").Length>0,
                            "Revising a pair lost an existing AI edit, original or history.");
                    }

                    using (var archive=MeetingArchive.Open(folder))
                    {
                        var next=ExampleTranscript(2);
                        next.Turns[0].StartMs=0; next.Turns[0].EndMs=1;
                        next.Turns[1].StartMs=1; next.Turns[1].EndMs=5000;
                        archive.ReplaceTranscript(next);
                        fixture.Replaced=true;
                        await client.CandidatesAsync(archive,prefs.Active,s=>{},CancellationToken.None);
                        Must(archive.Transcript.Proof==null && !new TermTable(archive).Rows.Any(r=>r.Heard=="爱立新"),
                            "Old term locations migrated to a different recording base.");
                        fixture.Replaced=false;
                    }
                    fixture.BatchTest=true;
                    using (var archive=MeetingArchive.Create(Path.Combine(root,"term-sheets"),"长稿",tracks))
                    {
                        archive.FinalizeRecording(1000);
                        var longDraft=ExampleTranscript(221);
                        longDraft.Proof=new TerminologyReview {Findings=new List<TermFinding>()};
                        archive.ReplaceTranscript(longDraft);
                        int calls=fixture.Extractions;
                        await client.CandidatesAsync(archive,prefs.Active,s=>{},CancellationToken.None);
                        await client.CandidatesAsync(archive,prefs.Active,s=>{},CancellationToken.None);
                        Must(fixture.Extractions==calls+2,"Long candidate extraction did not reuse verified batches.");
                    }
                }
            }
            using (var archive=MeetingArchive.Create(Path.Combine(root,"term-sheets"),"定位测试",tracks))
            {
                archive.FinalizeRecording(1000);
                var draft=ExampleTranscript(2);
                draft.Turns[0].Text="A B AC"; draft.Turns[1].Text="A"; draft.Turns[1].ManuallyConfirmed=true;
                archive.ReplaceTranscript(draft);
                var sheet=new TermTable(archive);
                sheet.Add("A").Correction="B"; sheet.Add("B").Correction="C";
                var overlap=sheet.Rows.Single(r=>r.Heard=="A B"); overlap.Correction="conflict";
                sheet.Save();
                ExpectMeetingError(()=>sheet.Apply(),"Overlapping replacements were accepted.");
                Must(archive.Transcript==draft,"Partial updates on conflict.");
                overlap.Correction="";
                sheet.Save();
                Must(sheet.Apply()==2 && archive.Transcript.Turns[0].Text=="B C AC" && archive.Transcript.Turns[1].Text=="A",
                    "Cascading edits, embedded word or manual turn changed.");
            }
            Console.WriteLine("PASS  two-column term editor, source checks, saved vs applied, scoped re-review, pinned edits, both models and cached long drafts");
        }
    }
}
