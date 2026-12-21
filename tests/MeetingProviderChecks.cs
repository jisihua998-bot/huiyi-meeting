using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Huiyi
{
    internal static partial class Checks
    {
        private sealed class FileSpeechFixture : HttpMessageHandler
        {
            internal int Calls;
            internal bool Fail;
            internal byte[] Expected;
            internal string DeepKey = "deep-fixture";
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
            {
                Calls++;
                bool open = req.RequestUri.Host == "api.openai.com";
                Must(req.Method == HttpMethod.Post && req.RequestUri.AbsoluteUri == (open ?
                    "https://api.openai.com/v1/audio/transcriptions" : "https://api.deepseek.com/v1/tools/asr"), "Wrong file transcription endpoint.");
                Must(req.Headers.Authorization.Scheme == "Bearer" && req.Headers.Authorization.Parameter == (open ? "open-fixture" : DeepKey),
                    "File transcription key crossed providers.");
                var form = (MultipartFormDataContent)req.Content;
                var fields = form.ToDictionary(f => f.Headers.ContentDisposition.Name.Trim('"'));
                Must(fields.Count == (open ? 2 : 1) && fields["file"].Headers.ContentType.MediaType == "audio/wav" &&
                    (await fields["file"].ReadAsByteArrayAsync()).SequenceEqual(Expected), "Voice file changed before upload.");
                if (open) Must(await fields["model"].ReadAsStringAsync() == "gpt-transcribe", "File request used a text or realtime model.");
                string response = Fail ? "{\"error\":{\"code\":\"insufficient_quota\"}}" : Json.Encode(new {text=open ? "OpenAI transcript" : "DeepSeek transcript"});
                return new HttpResponseMessage(Fail ? (HttpStatusCode)429 : HttpStatusCode.OK) {
                    Content=new StringContent(response,Encoding.UTF8,"application/json")};
            }
        }

        private sealed class OutlineFixture : HttpMessageHandler
        {
            internal readonly List<string> Models = new List<string>();
            internal readonly Dictionary<string,string> Prompts = new Dictionary<string,string>();
            internal int Audits;
            internal int ProofCalls;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
            {
                var data = Json.Read(await req.Content.ReadAsStringAsync());
                Models.Add(Json.Str(data,"model"));
                var format = Json.Obj(Json.Obj(data,"text"),"format");
                string name = Json.Str(format,"name");
                if (name == "meeting_terminology") { ProofCalls++; return MeetingResponse("{\"findings\":[]}"); }
                string instructions=Json.Str(data,"instructions");
                string previous;
                bool retry = instructions.Contains("上次结果");
                if (!retry)
                {
                    if (Prompts.TryGetValue(name,out previous)) Must(previous==instructions, "Providers received different editorial instructions.");
                    else Prompts.Add(name,instructions);
                }
                var schema = Json.Obj(Json.Obj(format,"schema"),"properties");
                var row = Json.Obj(Json.Obj(Json.Obj(schema,"items"),"items"),"properties");
                Must(schema.ContainsKey("overview") && schema.ContainsKey("title") && row.ContainsKey("section") && row.ContainsKey("label")
                    && row.ContainsKey("subsection") && instructions.Contains("不连续") && instructions.Contains("并列") && instructions.Contains("会后安排"),
                    "Structured response disagrees with the editorial brief.");
                bool audit = name=="meeting_minutes_review";
                if (audit) Audits++;
                string overview = audit && !retry ? "未经证实的标签" : "会议比较开放时段和预约签到的安排。";
                var items = new List<object>();
                // Deliberately put follow-up first. The local renderer must place it at the end.
                items.Add(new {section="会后安排",subsection="",label="核对开放时段",category="action",text="核对场地时段后再答复。",owner="",due="",sources=new[]{"T000020"}});
                for (int i=1; i<20; i++)
                    items.Add(new {section=i<=10 ? "场地安排" : "预约签到",subsection=i<=10 ? "开放时段" : "",
                        label="议程 "+i,category="topic",text="保留第 "+i+" 个讨论事项。",owner="",due="",
                        sources=i==1 ? new[]{"T000001","T000002","T000004"} : new[]{"T"+i.ToString("D6")}});
                var reply = new Dictionary<string,object>{{"title","场地与预约会议纪要"},{"overview",overview},{"items",items}};
                if (audit) reply.Add("uncertain_terms",new[]{"未经证实的标签"});
                return MeetingResponse(Json.Encode(reply));
            }
        }

        private static async Task MeetingProviderChecks(string root)
        {
            var open = new ApiProfile(Provider.OpenAI,"open-fixture","gpt-6-luna",false,"gpt-6.2-sol");
            var deep = new ApiProfile(Provider.DeepSeek,"deep-fixture");
            string cacheDir=Path.Combine(root,"speech-services","云端转写分段");
            Directory.CreateDirectory(cacheDir);
            string meeting=Path.GetDirectoryName(cacheDir);
            byte[] wav;
            using (var pcm=new MemoryStream()) { pcm.WriteByte(12); pcm.WriteByte(1); wav=AudioTranscription.Wave(pcm); }
            string digest;
            using (var sha=SHA256.Create()) digest=BitConverter.ToString(sha.ComputeHash(wav)).Replace("-","");
            MeetingFiles.WriteText(Path.Combine(cacheDir,digest+".json"),Json.Encode(new {text="legacy DeepSeek"}));
            var token=CancellationToken.None;
            var fake=new FileSpeechFixture {Expected=wav};
            using (var http=new HttpClient(fake))
            {
                var speech=new CloudMeetingTranscriber(null,http);
                Must(await speech.ReadOrRecognize(meeting,deep,wav,token)=="legacy DeepSeek" && fake.Calls==0, "DeepSeek legacy cache was billed again.");
                fake.Fail=true;
                try { await speech.ReadOrRecognize(meeting,open,wav,token); throw new Exception("OpenAI error replaced with another service."); }
                catch (MeetingError e) { Must(e.Message.Contains("额度"),"File API lost the quota error code."); }
                fake.Fail=false;
                Must(await speech.ReadOrRecognize(meeting,open,wav,token)=="OpenAI transcript" &&
                    await speech.ReadOrRecognize(meeting,open,wav,token)=="OpenAI transcript" && fake.Calls==2, "OpenAI cache was shared or not reused.");
                string fresh=Directory.CreateDirectory(Path.Combine(root,"fresh-speech")).FullName;
                Must(await speech.ReadOrRecognize(fresh,deep,wav,token)=="DeepSeek transcript" && fake.Calls==3, "New DeepSeek uploads failed.");
            }
            var fixture=new OutlineFixture();
            using (var http=new HttpClient(fixture))
            using (var archive=MeetingArchive.Create(Path.Combine(root,"outlines"),"导入样本",new[]{new MeetingTrack{Id="file",Label="导入录音"}}))
            {
                archive.FinalizeRecording(240000);
                var transcript=ExampleTranscript(20);
                for (int i=0;i<transcript.Turns.Count;i++)
                {
                    var turn=transcript.Turns[i];
                    turn.Track="file"; turn.StartMs=i*10000; turn.EndMs=turn.StartMs+10000;
                    turn.Text="讨论第 "+(i+1)+" 个场地开放或预约事项。";
                }
                archive.ReplaceTranscript(transcript);
                var writer=new MinutesClient(new Translator(http,new Uri("https://fixture/open"),new Uri("https://fixture/deep")));
                foreach (var service in new[]{open,deep})
                {
                    fixture.Models.Clear();
                    var result=await writer.GenerateAsync(archive,service,s=>{},token);
                    Must(result.Model==service.MeetingModel && fixture.Models.Count>0 && fixture.Models.All(m=>m==service.MeetingModel),
                        "Proofreading, minutes, audits and retries must use the meeting model.");
                    if (service.Service==Provider.OpenAI)
                    {
                        Must(archive.Transcript.Proof.Model==open.MeetingModel,"Wrong model recorded on the proof.");
                        var changedLive = new ApiProfile(Provider.OpenAI,open.Key,"gpt-5.4",false,open.MeetingModel);
                        fixture.Models.Clear();
                        await writer.Terminology.EnsureAsync(archive,changedLive,s=>{},token,true);
                        await writer.GenerateAsync(archive,changedLive,s=>{},token);
                        Must(fixture.Models.Count==0,"Changing only the live model invalidated the meeting cache.");
                    }
                    result.Save(archive);
                    string md=File.ReadAllText(Path.Combine(archive.Drafts,MeetingMinutes.DraftName(result.Provider)));
                    Must(result.Items.Count==20 && result.FormatVersion==MeetingMinutes.TopicFormat && md.StartsWith("# 场地与预约会议纪要")
                        && md.Contains("导入时间") && md.Contains("录音时长  00:04:00") && md.Contains("## 场地安排")
                        && md.Contains("### 开放时段") && md.Contains("**议程 1**　00:00:00–00:00:20、00:00:30–00:00:40")
                        && md.LastIndexOf("## 会后安排",StringComparison.Ordinal)>md.LastIndexOf("## 预约签到",StringComparison.Ordinal)
                        && !md.Contains("未经证实的标签"), "Outline omitted content, invented timing, or lost reality checks.");
                }
                Must(fixture.Audits==4 && fixture.Prompts.Count==2 && fixture.ProofCalls==1,"Both providers did not review the same corrected transcript.");
                await writer.Terminology.EnsureAsync(archive,deep,s=>{},token,true);
                await writer.Terminology.EnsureAsync(archive,deep,s=>{},token,true);
                Must(archive.Transcript.Proof.Provider=="DeepSeek" && fixture.ProofCalls==2, "Explicit reviewer switch was ignored or billed twice.");
                var changedMeeting = new ApiProfile(Provider.OpenAI,open.Key,open.Model,false,"gpt-6.1-terra");
                fixture.Models.Clear();
                await writer.Terminology.EnsureAsync(archive,changedMeeting,s=>{},token,true);
                await writer.GenerateAsync(archive,changedMeeting,s=>{},token);
                Must(fixture.ProofCalls==3 && fixture.Audits==6 && fixture.Models.All(m=>m==changedMeeting.MeetingModel),
                    "Switching the meeting model reused cached results from another model.");
            }
            if (!String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HUIYI_MEETING_ENGINE")))
                await ImportedRecordingChecks(root, token);
            Console.WriteLine("PASS  provider-pinned file uploads, legacy resume, shared outline, detailed multi-topic export and evidence ranges");
        }

        private static async Task ImportedRecordingChecks(string root, CancellationToken token)
        {
            string media = Path.Combine(root,"synthetic-meeting.wav");
            var samples = new byte[48000];
            for (int i=1; i<samples.Length; i+=2) samples[i] = (byte)(4 + i%7);
            using (var pcm = new MemoryStream())
            {
                pcm.Write(samples,0,samples.Length);
                File.WriteAllBytes(media,AudioTranscription.Wave(pcm));
            }
            var worker = LocalSpeechWorker.Installed();
            foreach (var service in new[]{Provider.OpenAI, Provider.DeepSeek})
            using (var archive = await MeetingImport.RunAsync(Path.Combine(root,"import-pipelines"),"同名导入",media,worker,(s,p)=>{},token))
            {
                var voice = new FileSpeechFixture {DeepKey="fixture", Expected=MeetingAudioChunk.Read(archive.Folder,"file",token).Single().Wav};
                var text = new MinutesFixture {Service=service};
                using (var voiceHttp = new HttpClient(voice))
                using (var textHttp = new HttpClient(text))
                {
                    var profile = new ApiProfile(service,service==Provider.OpenAI ? "open-fixture" : "fixture");
                    var speech = new CloudMeetingTranscriber(worker,voiceHttp);
                    archive.ReplaceTranscript(await speech.RunAsync(archive,profile,(s,p)=>{},token));
                    var writer = new MinutesClient(new Translator(textHttp,new Uri("https://fixture/open"),new Uri("https://fixture/deep")));
                    var result = await writer.GenerateAsync(archive,profile,s=>{},token);
                    result.Save(archive);
                    Must(voice.Calls==1 && text.ProofCalls==1 && text.Calls==2 && archive.Transcript.Engine==CloudMeetingTranscriber.EngineName(service)
                        && File.ReadAllText(Path.Combine(archive.Drafts,MeetingArchive.RawDraft)).Contains(service+" transcript")
                        && File.Exists(Path.Combine(archive.Drafts,MeetingArchive.ReviewedDraft)) && archive.Transcript.Proof.Provider==service.ToString()
                        && File.ReadAllText(Path.Combine(archive.Drafts,MeetingMinutes.DraftName(result.Provider))).Contains("[打开录音](../file-00000.wav)"),
                        "An imported file did not complete the real preparation, draft and minutes pipeline.");
                }
            }
            Console.WriteLine("PASS  imported synthetic recordings through the bundled decoder, chunker and both complete provider pipelines");
        }
    }
}
