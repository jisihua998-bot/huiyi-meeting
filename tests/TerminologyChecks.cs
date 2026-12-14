using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Huiyi
{
    internal static partial class Checks
    {
        private sealed class DraftFixture : HttpMessageHandler
        {
            internal MeetingArchive Archive;
            internal int ProofCalls, SummaryCalls, AuditCalls;
            internal bool BadAnchor = true, BadSummary, ConfirmedPass;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
            {
                var body = Json.Read(await req.Content.ReadAsStringAsync());
                var format = Json.Obj(Json.Obj(body, "text"), "format");
                string name = Json.Str(format, "name"), input = Json.Str(body, "input");
                Must(req.Headers.Authorization.Parameter == "fixture", "Unexpected draft credentials.");
                if (req.RequestUri.AbsolutePath == "/open")
                    Must(format.ContainsKey("strict") && (bool)format["strict"], "OpenAI draft schema lost strict mode.");
                string raw = Path.Combine(Archive.Drafts, MeetingArchive.RawDraft);
                string reviewed = Path.Combine(Archive.Drafts, MeetingArchive.ReviewedDraft);
                Must(File.Exists(raw) && File.ReadAllText(raw).Contains("法锐包"), "Original was not saved before contacting text API.");
                if (name == "meeting_terminology")
                {
                    ProofCalls++;
                    if (ConfirmedPass)
                    {
                        Must(input.Contains("Human verified") && input.Contains("\"editable\":false"), "Human-confirmed turn offered for rewrite.");
                        return MeetingResponse("{\"findings\":[]}");
                    }
                    Must(!File.Exists(reviewed) && !File.Exists(Path.Combine(Archive.Drafts,MeetingMinutes.DraftName("DeepSeek"))),
                        "Proof or minutes published before completing the proof stage.");
                    if (BadAnchor) return MeetingResponse(Json.Encode(new {findings=new[]{
                        new {id="T000001", heard="missing anchor", occurrence=1, kind="replace", term="FerryPack", evidence="术语表", reason="fixture"}}}));
                    return MeetingResponse(Json.Encode(new {findings=new[]{
                        new {id="T000001",heard="Wi Fi",occurrence=2,kind="replace",term="Wi-Fi",evidence="拼写",reason="标准连字符"},
                        new {id="T000001",heard="法锐包",occurrence=1,kind="replace",term="FerryPack",evidence="术语表",reason="本场项目名"},
                        new {id="T000002",heard="蓝刺门",occurrence=1,kind="replace",term="XGate",evidence="T000001",reason="候选写法"},
                        new {id="T000002",heard="12",occurrence=1,kind="replace",term="24",evidence="术语表",reason="数字冲突"},
                        new {id="T000003",heard="AT",occurrence=1,kind="replace",term="FerryPack",evidence="术语表",reason="单词内部"},
                        new {id="T000003",heard="not present",occurrence=1,kind="replace",term="present",evidence="术语表",reason="否定"},
                        new {id="T000003",heard="Pocket Fax",occurrence=1,kind="replace",term="PocketFACS",evidence="T000004",reason="随后明确拼写"}
                    }}));
                }
                Must(File.Exists(reviewed) && File.Exists(Path.Combine(Archive.Drafts, MeetingArchive.ProofNotes))
                    && File.ReadAllText(reviewed).Contains("FerryPack") && input.Contains("FerryPack") && !input.Contains("法锐包"),
                    "Minutes did not use the saved reviewed transcript.");
                Must(input.Contains("蓝刺门") && !input.Contains("XGate"), "Speculation leaked into the source supplied to minutes.");
                if (name == "meeting_minutes")
                {
                    SummaryCalls++;
                    if (BadSummary) return MeetingResponse("{}");
                    return MeetingResponse(Json.Encode(new {title="测试评审纪要",overview="讨论本轮评审的安排。",items=new[]{new {section="项目评审",subsection="",label="评审进展",category="topic",text="讨论 FerryPack",owner="",due="",sources=new[]{"T000001"}}}}));
                }
                Must(name == "meeting_minutes_review", "Unknown draft stage.");
                AuditCalls++;
                bool needRetry = !Json.Str(body,"instructions").Contains("上次结果");
                var item = new {section="项目评审",subsection="",label="评审进展",category="topic",text=needRetry ? "蓝刺门已经上线" : "讨论 FerryPack",owner="",due="",
                    sources=new[]{needRetry ? "T000002" : "T000001"}};
                return MeetingResponse(Json.Encode(new {title="测试评审纪要",overview="讨论本轮评审的安排。",uncertain_terms=new string[0],items=new[]{item}}));
            }
        }

        private sealed class ProofBatchFixture : HttpMessageHandler
        {
            internal int FirstBatch, LastBatch;
            internal bool AllowLast;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
            {
                var body = Json.Read(await req.Content.ReadAsStringAsync());
                var input = Json.Read(Json.Str(body,"input"));
                var targets = ((System.Collections.IList)input["targets"]).Cast<Dictionary<string,object>>().ToList();
                if (Json.Str(targets[0], "id") == "T000001") FirstBatch++;
                else
                {
                    LastBatch++;
                    if (!AllowLast) return MeetingResponse("{}");
                }
                return MeetingResponse("{\"findings\":[]}");
            }
        }

        private static async Task LegacyDraftRecovery(string root)
        {
            var tracks = new[]{new MeetingTrack {Id="mic",Label="QA"}};
            string folder;
            using (var old = MeetingArchive.Create(Path.Combine(root,"legacy"), "旧稿样本", tracks))
            {
                folder = old.Folder;
                old.FinalizeRecording(1000);
            }
            var source = ExampleTranscript(221);
            string original = Json.Encode(new {Revision=8, Engine="legacy", source.Speakers,
                Turns=source.Turns.Select(t => new {t.Id,t.Speaker,t.Text,t.Track,t.StartMs,t.EndMs,t.Overlap}).ToArray()});
            string path = Path.Combine(folder,"transcript.json");
            MeetingFiles.WriteText(path,original);
            MeetingFiles.WriteText(Path.Combine(folder,"逐字稿.txt"),"旧手工备忘");
            MeetingFiles.WriteText(Path.Combine(folder,"minutes-DeepSeek.json"),"bad old data");
            var fixture = new ProofBatchFixture();
            var profile = new ApiProfile(Provider.DeepSeek,"fixture");
            using (var http = new HttpClient(fixture))
            {
                var api = new TerminologyClient(new Translator(http,new Uri("https://fixture/open"),new Uri("https://fixture/deep")));
                using (var first = MeetingArchive.Open(folder))
                {
                    Must(!Directory.Exists(first.Drafts) && File.ReadAllText(path)==original, "Merely opening an older archive changed its records.");
                    try { await api.EnsureAsync(first,profile,s=>{},CancellationToken.None); throw new Exception("Broken review batch accepted."); }
                    catch (MeetingError) { }
                    Must(fixture.FirstBatch==1 && fixture.LastBatch==2 && first.Transcript.Proof==null && File.ReadAllText(path)==original
                        && File.ReadAllText(Path.Combine(first.Drafts,MeetingArchive.RawDraft)).Contains("旧版留存"), "Partial review modified legacy baseline.");
                }
                using (var resume = MeetingArchive.Open(folder))
                {
                    fixture.AllowLast=true;
                    await api.EnsureAsync(resume,profile,s=>{},CancellationToken.None);
                    Must(fixture.FirstBatch==1 && fixture.LastBatch==3 && resume.Transcript.Revision==9 && resume.Transcript.LegacySource
                        && File.Exists(Path.Combine(resume.Drafts,MeetingArchive.ReviewedDraft))
                        && Directory.GetFiles(Path.Combine(folder,"历次稿件"),"*逐字稿.txt").Any(p=>File.ReadAllText(p)=="旧手工备忘"),
                        "Resuming a legacy review lost prior work or left the corrected draft unpublished.");
                }
            }
        }

        private static async Task TerminologyChecks(string root)
        {
            await LegacyDraftRecovery(root);
            var profile = new ApiProfile(Provider.DeepSeek,"fixture");
            var token = CancellationToken.None;
            string library = Path.Combine(root,"drafts");
            var tracks = new[] {new MeetingTrack {Id="mic", Label="Test mic"}};
            const string title = "测试 / A: 同名?";
            string folder;
            var fixture = new DraftFixture();
            using (var http = new HttpClient(fixture))
            {
                var client = new MinutesClient(new Translator(http,new Uri("https://fixture/open"),new Uri("https://fixture/deep")));
                using (var archive = MeetingArchive.Create(library, title, tracks))
                using (var other = MeetingArchive.Create(library, title, tracks))
                {
                    folder = archive.Folder;
                    Must(Path.GetDirectoryName(folder) == library && Path.GetDirectoryName(other.Folder) == library
                        && folder != other.Folder && Path.GetFileName(folder).Contains("测试 A 同名"), "Same-name sessions were mixed or nested.");
                    fixture.Archive = archive;
                    var source = ExampleTranscript(4);
                    source.Turns[0].Text = "Wi Fi and Wi Fi. 法锐包进入评审。";
                    source.Turns[0].Overlap = true;
                    source.Turns[1].Text = "蓝刺门 12。";
                    source.Turns[2].Text = "STATUS not present; Pocket Fax.";
                    source.Turns[3].Text = "Correct spelling: PocketFACS.";
                    archive.FinalizeRecording(500);
                    archive.ReplaceTranscript(source);
                    MeetingFiles.WriteText(archive.GlossaryFile, "FerryPack\n24\npresent");
                    string raw = Path.Combine(archive.Drafts,MeetingArchive.RawDraft);
                    string reviewed = Path.Combine(archive.Drafts,MeetingArchive.ReviewedDraft);
                    string md = Path.Combine(archive.Drafts,MeetingMinutes.DraftName("DeepSeek"));
                    string original = File.ReadAllText(raw);
                    try { await client.GenerateAsync(archive,profile,s=>{},token); throw new Exception("Bad anchor accepted."); }
                    catch (MeetingError) { }
                    Must(archive.Transcript.Proof == null && fixture.ProofCalls==2 && fixture.SummaryCalls==0 && !File.Exists(reviewed),
                        "Minutes started after failed terminology or invalid change published.");
                    fixture.BadAnchor=false;
                    fixture.BadSummary=true;
                    try { await client.GenerateAsync(archive,profile,s=>{},token); throw new Exception("Invalid summary accepted."); }
                    catch (MeetingError) { }
                    var corrected = archive.Transcript;
                    Must(corrected.Proof.Findings.Count(f=>f.Applied)==3 && corrected.PendingTerms().Count()==4 &&
                        corrected.Turns[0].Text=="Wi Fi and Wi-Fi. FerryPack进入评审。" && corrected.Turns[1].Text==source.Turns[1].Text &&
                        corrected.Turns[2].Text=="STATUS not present; PocketFACS." && corrected.Turns[0].Overlap &&
                        corrected.Turns[0].StartMs==source.Turns[0].StartMs && corrected.Turns[0].Id==source.Turns[0].Id,
                        "Anchors, evidence, numeric/negation guard, or timing changed.");
                    Must(File.ReadAllText(raw)==original && File.ReadAllText(reviewed).Contains("待回听术语") && !File.Exists(md)
                        && !Directory.Exists(other.Drafts), "Drafts were mixed, overwritten or published early.");
                    fixture.BadSummary=false;
                    var minutes = await client.GenerateAsync(archive,profile,s=>{},token);
                    minutes.Save(archive);
                    Must(minutes.FromReviewedDraft && minutes.TranscriptRevision == corrected.Revision && fixture.ProofCalls==3 &&
                        fixture.AuditCalls==2 && File.ReadAllText(md).Contains("讨论 FerryPack"), "Minutes skipped fact review or reran proofreading.");
                    var second = await client.GenerateAsync(archive,new ApiProfile(Provider.OpenAI,"fixture"),s=>{},token);
                    second.Save(archive);
                    Must(second.Provider=="GPT" && File.Exists(Path.Combine(archive.Drafts,MeetingMinutes.DraftName("GPT")))
                        && fixture.ProofCalls==3, "Provider-specific minutes overwrote each other.");
                    File.WriteAllText(reviewed, "External margin note");
                    File.Delete(md);
                }
                using (var reopened=MeetingArchive.Open(folder))
                {
                    fixture.Archive=reopened;
                    string md=Path.Combine(reopened.Drafts,MeetingMinutes.DraftName("DeepSeek"));
                    Must(File.ReadAllText(md).Contains("FerryPack") &&
                        Directory.GetFiles(Path.Combine(folder,"历次稿件"),"*"+MeetingArchive.ReviewedDraft).Any(p=>File.ReadAllText(p)=="External margin note"),
                        "Reopen failed to recover missing exports or lost an external edit.");
                    var prior=reopened.Transcript;
                    var manual=prior.Turns[1].Copy(); manual.Text="Human verified"; manual.ManuallyConfirmed=true;
                    reopened.SaveTranscript(new MeetingTranscript {Revision=prior.Revision+1,Engine=prior.Engine,Speakers=prior.Speakers,Proof=prior.Proof,
                        Turns=prior.Turns.Select(t=>t.Id==manual.Id ? manual : t).ToList()});
                    Must(!File.Exists(md) && !reopened.Transcript.PendingTerms().Any(f=>f.Id==manual.Id),
                        "Stale minutes or resolved uncertainties remained current.");
                    MeetingFiles.WriteText(reopened.GlossaryFile,"FerryPack\nNewTerm");
                    fixture.ConfirmedPass=true;
                    await client.Terminology.EnsureAsync(reopened,profile,s=>{},token);
                    Must(reopened.Transcript.Turns[1].Text=="Human verified" && reopened.Transcript.Turns[1].RawText=="蓝刺门 12。"
                        && File.ReadAllText(Path.Combine(reopened.Drafts,MeetingArchive.RawDraft)).Contains("法锐包"), "Reproof overwrote original or human correction.");
                }
            }
            Console.WriteLine("PASS  isolated meeting folders, raw/review/minutes ordering, terminology evidence, retries, local exports and recovery");
        }
    }
}
