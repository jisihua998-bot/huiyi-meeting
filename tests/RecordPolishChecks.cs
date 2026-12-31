using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;

namespace Huiyi
{
    internal static partial class Checks
    {
        private sealed class RecordPolishFixture : HttpMessageHandler
        {
            internal int Calls, Audits;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                var body=Json.Read(await request.Content.ReadAsStringAsync());
                string input=Json.Str(body,"input");
                var format=Json.Obj(Json.Obj(body,"text"),"format");
                bool audit=Json.Str(format,"name")=="meeting_minutes_review";
                string instructions=Json.Str(body,"instructions");
                Must(request.RequestUri.Host=="fixture" && !instructions.Contains("候选要点"),"Redundant synthesis of a single chapter.");
                Must(instructions.Contains("推荐") && instructions.Contains("撤回"),"Missing factual boundaries.");
                Calls++;
                if (audit)
                {
                    Audits++;
                    Must(input.Contains("推荐写法") && input.Contains("FerryPack") && !input.Contains("法锐包") &&
                        !input.Contains("Documents") && input.Contains("coverage"),"Audit lost recommendation markers or leaked raw aliases.");
                    var original=Json.Str(Json.Read(input),"original");
                    var hints=original.Split('\n').Single(line=>line.Contains("推荐写法"));
                    Must(hints.Contains("Atlas") && original.Contains("Acme") && !hints.Contains("Acme"),
                        "A reused guess became a fact or a fixed entry was labeled as tentative.");
                }
                if (!input.Contains("T000003")) return MeetingResponse("{\"title\":\"\",\"overview\":\"\",\"items\":[]}");
                var entry=new {section="交付计划",subsection="",label="建议时间",category="topic",owner="",due="",
                    text="周五交付仍待确认。",sources=new[]{"T000003"}};
                return MeetingResponse(Json.Encode(new {title="交付安排",overview="讨论交付时间。",items=new[]{entry},uncertain_terms=new string[0]}));
            }
        }

        private static async Task RecordPolishChecks(string root)
        {
            Must(MeetingFiles.IsBundleName("译席-2.0.0-迁移包") && MeetingFiles.IsBundleName("会译-1.9.4-迁移包"),
                "Lost access to older recording locations.");
            Must(!TerminologyClient.SafeReplacement("can't send","can send") &&
                !TerminologyClient.SafeReplacement("企划","待确认：计划") &&
                TerminologyClient.SafeReplacement("爱立新","爱立信"),"Unsafe guess or rejected a legitimate name.");
            var ctx=new MeetingMaterialContext();
            ctx.Documents.Add(new MaterialExcerpt {Id="D1",File="议程2026.txt",Location="第 2 行",Text="预算120元。"});
            ctx.Documents.Add(new MaterialExcerpt {Id="D2",File="备用.txt",Location="第 3 行",Text="报价1,200元。"});
            var points=new List<MinuteItem>{new MinuteItem {Sources=new List<string>{"T1"}}};
            var turns=new Dictionary<string,MeetingTurn>{{"T1",new MeetingTurn{Id="T1",Text="暂不批准付款。"}}};
            var notes=new[]{
                new {item=1,document="D1",turn="T1",kind="comment",quote="预算120元",spoken="暂不批准付款",note="付款暂缓。"},
                new {item=1,document="D1",turn="T1",kind="comment",quote="20元",spoken="暂不批准付款",note="核对预算。"},
                new {item=1,document="D1",turn="T1",kind="edit",quote="预算120元",spoken="批准付款",note="批准付款。"},
                new {item=1,document="D1",turn="T1",kind="comment",quote="预算120元",spoken="暂不批准付款",note="核对第2行的预算120元。"},
                new {item=1,document="D1",turn="T1",kind="edit",quote="预算120元",spoken="暂不批准付款",note="改为2元。"},
                new {item=1,document="D1",turn="T1",kind="edit",quote="预算120元",spoken="暂不批准付款",note="改为2026元。"},
                new {item=1,document="D1",turn="T1",kind="edit",quote="预算120元",spoken="暂不批准付款",note="改为120万元。"},
                new {item=1,document="D2",turn="T1",kind="edit",quote="200元",spoken="暂不批准付款",note="核对报价。"},
                new {item=1,document="D2",turn="T1",kind="edit",quote="报价1,200元",spoken="暂不批准付款",note="改为200元。"},
                new {item=1,document="D1",turn="T1",kind="edit",quote="预算120元",spoken="暂不批准付款",note="改为800元。"}
            };
            var parsed=MeetingFiles.ResponseDocument(Json.Encode(notes)) as IList;
            Must(DocumentNote.Attach(parsed,points,ctx,turns)==notes.Length-2 &&
                points[0].Documents.Select(n=>n.Note).SequenceEqual(new[]{"付款暂缓。","核对第2行的预算120元。"}),
                "Clipped quote, stripped negation, metadata used as a value, or unsupported amount.");

            string dir=Directory.CreateDirectory(Path.Combine(root,"RecordPolish")).FullName;
            string records=Path.Combine(dir,"records");
            var prefs=new Preferences(Path.Combine(dir,"settings.json"));
            var profile=new ApiProfile(Provider.DeepSeek,"fixture");
            prefs.Save(profile);
            var fake=new RecordPolishFixture();
            using (var http=new HttpClient(fake))
            {
                var client=new MinutesClient(new Translator(http,new Uri("https://fixture/open"),new Uri("https://fixture/deep")),1,1);
                using (var archive=MeetingArchive.Create(records,"交付安排",new[]{new MeetingTrack{Id="mic",Label="麦克风"}}))
                {
                    archive.FinalizeRecording(60000);
                    var transcript=ExampleTranscript(5);
                    for (int i=0;i<5;i++)
                    {
                        var turn=transcript.Turns[i];
                        turn.StartMs=i*10000;
                        turn.EndMs=turn.StartMs+8000;
                        turn.Text=i==2 ? "法锐包建议阿特与艾克周五交付，还没有确认。" : "好，下一项。";
                    }
                    transcript.CaptureSource(false);
                    var reference=new MeetingKnowledge(archive,prefs);
                    reference.Terms.Add(new BankTerm {Word="Atlas",Aliases="阿特",Level=TermLevel.Suggested,Origin="校对推荐"});
                    reference.Terms.Add(new BankTerm {Word="Acme",Aliases="艾克",Level=TermLevel.Fixed,Origin="人工对照"});
                    var known=reference.Corrections(transcript.Turns,new List<TermFinding>());
                    transcript.Turns[2].Text=TermTable.Render(transcript.Turns[2].RawText,known).Replace("法锐包","FerryPack");
                    transcript.Proof=new TerminologyReview {Provider="DeepSeek",Model=profile.MeetingModel,Glossary="",Findings=new List<TermFinding>{
                        new TermFinding {Id="T000003",Heard="法锐包",Term="FerryPack",Occurrence=1,Applied=true,Evidence="模型推荐，非人工确认",Reason="按语境推测"}
                    }};
                    transcript.Proof.Findings.AddRange(known);
                    archive.ReplaceTranscript(transcript);
                    var progress=new List<string>();
                    var minutes=await client.GenerateReviewedAsync(archive,profile,progress.Add,CancellationToken.None);
                    minutes.Save(archive);
                    Must(fake.Calls==6 && fake.Audits==1,"Unexpected call count for sparse minutes.");
                    progress.Clear();
                    await client.GenerateReviewedAsync(archive,profile,progress.Add,CancellationToken.None);
                    Must(fake.Calls==6 && progress.Count(p=>p.Contains("复用"))==6,"Completed chapters billed twice.");
                }
                var desk=new MeetingDesk(prefs,records,null,null,client,(w,s)=>false,LocalSpeechWorker.Installed());
                var wdw=desk.Window;
                KnowledgeWindow(wdw);
                try
                {
                    Press((Button)wdw.FindName("OpenMeeting"));
                    ((TabItem)wdw.FindName("MinutesTab")).IsSelected=true;
                    var locate=(Button)wdw.FindName("LocateEvidence");
                    Must(locate.IsEnabled && !((Button)wdw.FindName("PlayEvidence")).IsEnabled,"Text-only evidence requires audio.");
                    Press(locate);
                    var list=(ListBox)wdw.FindName("Turns");
                    Must(list.SelectedIndex==2 && ((TabItem)wdw.FindName("TranscriptTab")).IsSelected,"Wrong evidence selected.");
                    var query=(TextBox)wdw.FindName("FindText");
                    var find=(Button)wdw.FindName("FindTurn");
                    query.Text="下一项"; Press(find);
                    Must(list.SelectedIndex==3,"Transcript search did not move to next match.");
                    query.Text="法锐包"; Press(find);
                    Must(list.SelectedIndex==2,"Search could not locate original ASR text.");
                    wdw.Width=720; wdw.Height=620;
                    await Task.Delay(70);
                    Snap(wdw,Path.Combine(dir,"locate.png"));
                    var panel=(Border)wdw.FindName("CapturePanel");
                    Must(!panel.IsVisible && list.ActualHeight>100,"Transcript was obscured by recording options.");
                    Press((Button)wdw.FindName("CaptureToggle"));
                    Must(panel.IsVisible && ((Button)wdw.FindName("Record")).IsVisible,"Recording options inaccessible.");
                }
                finally { wdw.Close(); }
            }
            Console.WriteLine("PASS  source navigation, raw search, recommended spelling provenance, quote boundaries, sparse minutes and cache reuse");
        }
    }
}
