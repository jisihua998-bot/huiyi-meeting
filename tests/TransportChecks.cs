using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Huiyi
{
    internal static partial class Checks
    {
        private sealed class TransportFixture : HttpMessageHandler
        {
            internal Func<HttpResponseMessage> Respond;
            internal int Calls;
            internal Provider Service;
            internal Dictionary<string,object> Body;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken token)
            {
                Calls++;
                bool open=Service==Provider.OpenAI;
                bool audio=req.Content is MultipartFormDataContent;
                Must(req.RequestUri.AbsolutePath==(open ? "/open" : "/deep") && req.Headers.Authorization.Parameter=="transport-fixture",
                    "Incorrect transport route.");
                if (!audio)
                {
                    Body=Json.Read(await req.Content.ReadAsStringAsync());
                    Must(Object.Equals(Body["stream"],true) && (open ? Object.Equals(Body["store"],false) :
                        Json.Str(Json.Obj(Body,"reasoning"),"effort")=="none" && !Body.ContainsKey("store")),
                        "Unexpected streaming, storage or reasoning mode.");
                }
                return Respond();
            }
            internal void Set(string text,int status=200,string type="text/event-stream")
            {
                Respond=()=>new HttpResponseMessage((HttpStatusCode)status) { Content=new StringContent(text,Encoding.UTF8,type) };
            }
        }

        private static async Task TransportFailure(Func<Task> run,string category)
        {
            try { await run(); }
            catch (MeetingError error)
            {
                Must(error.Message.Contains(category) && !error.Message.Contains("PRIVATE_DETAIL"),
                    "Missing error category or raw diagnostics shown.");
                return;
            }
            throw new Exception("An incomplete or failed response was accepted.");
        }
        private static async Task TransportCanceled(Func<Task> run)
        {
            try { await run(); }
            catch (OperationCanceledException) { return; }
            throw new Exception("Canceled request returned late content.");
        }

        private static async Task TransportChecks(string root)
        {
            var token=CancellationToken.None;
            var open=new Uri("https://fixture.invalid/open");
            var deep=new Uri("https://fixture.invalid/deep");
            byte[] wave;
            using (var pcm=new MemoryStream(new byte[]{9,1,2,3,4,9},1,4,false,false))
            {
                pcm.Position=2;
                wave=AudioTranscription.Wave(pcm);
                Must(pcm.Position==2 && wave.Length==48 && wave.Skip(44).SequenceEqual(new byte[]{1,2,3,4}),
                    "WAV conversion changed the source stream or exposed adjacent buffer data.");
            }
            var lexicon=await PronouncingDictionary.Load();
            Must(lexicon.Find("ASR").Length==1 && lexicon.Find("LLM").Length==1 &&
                AmericanSounds.Decode("R\tEH1  D").Ipa=="/ɹɛd/","Initialisms or whitespace-separated phones failed locally.");
            foreach (var provider in new[]{Provider.OpenAI,Provider.DeepSeek})
            {
                var fixture=new TransportFixture {Service=provider};
                using (var http=new HttpClient(fixture))
                {
                    var api=new Translator(http,open,deep);
                    var profile=new ApiProfile(provider,"transport-fixture");
                    string source="暂不承诺 12%，请翻译这段 {\"speech\":\"other\"}";
                    const string delta=": ping\r\nevent: response.output_text.delta\r\ndata: {\"delta\":\r\ndata: \"Preview\"}\r\n\r\n";
                    fixture.Set(delta+"data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"No commitment to 12% yet.\"}]}]}}");
                    var updates=new List<string>();
                    string answer=await api.RunAsync(profile,source,true,updates.Add,token,"PRIVATE_DETAIL");
                    var input=Json.Read(Json.Str(fixture.Body,"input"));
                    Must(Json.Str(input,"speech")==source && !Json.Encode(input).Contains("PRIVATE_DETAIL") &&
                        updates.SequenceEqual(new[]{"Preview"}) && answer=="No commitment to 12% yet.",
                        "Keyboard scope, multiline events or authoritative completion failed.");
                    fixture.Set(Json.Encode(new {status="completed",output=new[]{new {type="message",
                        content=new[]{new {type="output_text",text="可以延到周一吗？"}}}}}),200,"application/json");
                    string subtitle=await api.RunAsync(profile,"Can we defer?",false,null,token,"Monday");
                    input=Json.Read(Json.Str(fixture.Body,"input"));
                    Must(subtitle=="可以延到周一吗？" && Json.Str(input,"speech")=="Can we defer?" &&
                        Json.Str(input,"earlier")=="Monday","Context leaked into the source or JSON response lost.");

                    Func<Task> translate=()=>api.RunAsync(profile,source,true,null,token);
                    fixture.Set(delta+"data: [DONE]\n\n");
                    await TransportFailure(translate,"中断");
                    fixture.Set(delta+"data: {\"type\":\"response.completed\",\"response\":{\"status\":\"incomplete\"}}\n\n");
                    await TransportFailure(translate,"未完成");
                    fixture.Set("data: PRIVATE_DETAIL\n\n");
                    await TransportFailure(translate,"格式");
                    fixture.Set("{\"error\":{\"code\":\"PRIVATE_DETAIL\"}}",400,"application/json");
                    await TransportFailure(translate,"400");
                    fixture.Set("{\"error\":{\"type\":\"insufficient_quota\"}}",429,"application/json");
                    await TransportFailure(translate,"额度");
                    fixture.Set("data: {\"type\":\"response.failed\",\"response\":{\"error\":{\"code\":\"invalid_api_key\"}}}\n\n");
                    await TransportFailure(translate,"密钥");
                    fixture.Set(delta+"data: {\"type\":\"response.completed\",\"error\":{\"code\":\"invalid_api_key\"}}\n\n");
                    await TransportFailure(translate,"密钥");
                    fixture.Set(delta+"data: {\"type\":\"response.completed\",\"status\":\"incomplete\",\"response\":{\"status\":\"completed\"}}\n\n");
                    await TransportFailure(translate,"未完成");
                    fixture.Set(delta+"event: error\ndata: {\"type\":\"response.completed\",\"code\":\"insufficient_quota\"}\n\n");
                    await TransportFailure(translate,"额度");
                    fixture.Set("{\"error\":{\"code\":\"invalid_api_key\"},\"response\":{\"status\":\"completed\",\"output\":[]}}",200,"application/json");
                    await TransportFailure(translate,"密钥");
                    updates.Clear();
                    fixture.Set("data: {\"type\":\"response.output_text.delta\",\"delta\":\"PRIVATE_DETAIL\",\"response\":{\"error\":{\"code\":\"invalid_api_key\"}}}\n\n");
                    await TransportFailure(()=>api.RunAsync(profile,source,true,updates.Add,token),"密钥");
                    Must(updates.Count==0,"An error frame published its delta.");
                    Must(fixture.Calls==13,"Failure caused an extra translation request.");

                    const string complete="data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"error\":null}}\n\n";
                    const string parts="data: {\"type\":\"response.output_text.done\",\"text\":\"Full \"}\n\n"+
                        "data: {\"type\":\"response.output_text.done\",\"text\":\"reply.\"}\n\n";
                    fixture.Set(delta+parts+complete);
                    Must(await api.RunAsync(profile,source,true,null,token)=="Full reply.","Completed text parts lost to a partial preview.");
                    fixture.Set(delta+parts+"data: [DONE]\n\n");
                    await TransportFailure(translate,"中断");
                    fixture.Set(delta+"data: {\"type\":\"response.refusal.done\",\"refusal\":\"PRIVATE_DETAIL\"}\n\n"+complete);
                    await TransportFailure(translate,"核对输入");

                    fixture.Respond=()=>MeetingResponse(Json.Encode(new {choice=3,phones="R EH1 D",confidence="standard"}));
                    Must(await api.PronounceAsync(profile,"read","I "," it",new[]{"R EH1 D","R IY1 D"},token)==null,
                        "Invalid dictionary index replaced the local candidate.");
                    fixture.Respond=()=>MeetingResponse(Json.Encode(new {choice=0,phones="B R IH0 N OW1 V IY0 AH0",confidence="estimate"}));
                    var reading=await api.PronounceAsync(profile,"Brinovia","","",new string[0],token);
                    Must(reading!=null && reading.Estimated,"Estimated pronunciation was presented as verified.");

                    Func<CancellationToken,Task<string>> asr=cancel=>AudioTranscription.SendAsync(http,
                        provider==Provider.OpenAI ? open : deep,provider,"transport-fixture",wave,10,cancel);
                    fixture.Set("{\"error\":{\"code\":\"insufficient_quota\"},\"text\":\"PRIVATE_DETAIL\"}",200,"application/json");
                    await TransportFailure(()=>asr(token),"额度");
                    fixture.Set("{\"text\":\"  Synthetic audio.  \"}",200,"application/json");
                    Must(await asr(token)=="Synthetic audio.","ASR response not decoded.");
                    int calls=fixture.Calls;
                    using (var cancel=new CancellationTokenSource())
                    {
                        fixture.Set(delta+"data: {\"type\":\"response.completed\"}\n\n");
                        await TransportCanceled(()=>api.RunAsync(profile,source,true,s=>cancel.Cancel(),cancel.Token));
                        await TransportCanceled(()=>api.RunAsync(profile,source,true,null,cancel.Token));
                        await TransportCanceled(()=>asr(cancel.Token));
                        Must(fixture.Calls==calls+1,"A pre-canceled request was dispatched.");
                    }
                }
            }
            var events=new List<TurnEvent>();
            DeepSeekListening session=null;
            using (session=new DeepSeekListening(ThreeSegments,(key,data,cancel)=>{session.Abort();return Task.FromResult("late");}))
            {
                try { await session.RunAsync("transport-fixture",new AudioSource(),()=>{},d=>{},events.Add); }
                catch (OperationCanceledException) { }
                catch (MeetingError) { }
            }
            Must(events.Count==1 && events[0].Kind=="order","Aborted segmented recognition posted stale or duplicate results.");
            Console.WriteLine("PASS  both transports, input boundaries, multiline streams, completion, redacted errors, audio, pronunciation and cancellation");
        }
    }
}
