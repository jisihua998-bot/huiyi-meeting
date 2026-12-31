using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Huiyi
{
    internal static partial class Checks
    {
        private sealed class CandidateRecommendationsFixture : HttpMessageHandler
        {
            internal int Calls;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                var body=Json.Read(await request.Content.ReadAsStringAsync());
                var format=Json.Obj(Json.Obj(body,"text"),"format");
                var fields=Json.Obj(Json.Obj(format,"schema"),"properties");
                var item=Json.Obj(Json.Obj(fields,"candidates"),"items");
                Must(Json.Str(format,"name")=="meeting_term_candidates" && ((IList)item["required"]).Cast<string>().Contains("term"),
                    "Extraction did not request a spelling for every item in the original call.");
                var input=Json.Read(Json.Str(body,"input"));
                if (input.ContainsKey("meeting_input")) input=Json.Read(Json.Str(input,"meeting_input"));
                var requested=((IList)input["requested_terms"]).Cast<string>().ToList();
                Calls++;
                if (Calls==2)
                {
                    Must(requested.SequenceEqual(new[]{"云消息"}),"Terms not in this batch were sent to the provider.");
                    return MeetingResponse(Json.Encode(new {candidates=new[]{
                        new {id="T000221",heard="蓝次门",term="蓝刺门"},
                        new {id="T000221",heard="远成",term="远程"}
                    }}));
                }
                Must(Calls==1 && requested.SequenceEqual(new[]{"爱立新","S E P"}),"Missing requested terms, embedded substring or duplicate request.");
                return MeetingResponse(Json.Encode(new {candidates=new object[]{
                    new {id="T000001",heard="爱立新",term="爱立信"},
                    new {id="T000001",heard="S E P",term="SEP"},
                    new {id="T000001",heard="王明",term="王明"},
                    new {id="T000001",heard="康先生"},
                    new {id="T000001",heard="蓝次门",term="蓝次闷"},
                    new {id="T000002",heard="蓝次门",term="蓝刺门"},
                    new {id="T000001",heard="远成",term="远成"},
                    new {id="T000001",heard="12项",term="24项"},
                    new {id="T000001",heard="不能支持",term="支持"},
                    new {id="T000001",heard="明华",term="明桦"},
                    new {id="T000001",heard="art",term="ART"},
                    new {id="T000001",heard="不存在",term="不应显示"}
                }}));
            }
        }

        private static async Task CandidateRecommendationChecks(string root)
        {
            foreach (var service in new[]{Provider.OpenAI,Provider.DeepSeek})
            {
                var dir=Path.Combine(root,"recommendations-"+service);
                var fixture=new CandidateRecommendationsFixture();
                using (var http=new HttpClient(fixture))
                using (var archive=MeetingArchive.Create(dir,"术语推荐",new[]{new MeetingTrack {Id="mic",Label="Mic"}}))
                {
                    archive.FinalizeRecording(1000);
                    var draft=ExampleTranscript(221);
                    draft.Turns[0].Text="爱立新讨论 S E P，王明，康先生，蓝次门，远成，12项不能支持，明华，restart。";
                    draft.Turns[1].Text="提到蓝次门。";
                    draft.Turns[220].Text="蓝次门，远成，云消息。";
                    archive.ReplaceTranscript(draft);
                    var settings=new Preferences(Path.Combine(dir,"prefs.json"));
                    var bank=new TermBank(settings);
                    bank.Save(new BankTerm {Word="王明",Level=TermLevel.Fixed},null);
                    bank.Save(new BankTerm {Word="明华",Level=TermLevel.Disabled},null);
                    archive.Knowledge=new MeetingKnowledge(archive,settings);
                    var client=new TerminologyClient(new Translator(http,new Uri("https://fixture/open"),new Uri("https://fixture/deep")));
                    var requested=new[]{"爱立新","S E P","云消息","art","爱立新","无关内容"};
                    var profile=new ApiProfile(service,"fixture");
                    var rows=await client.RecommendationsAsync(archive,profile,s=>{},CancellationToken.None,requested);
                    var terms=rows.ToDictionary(r=>r.Heard,r=>r.Term);
                    Must(terms.Count==10 && terms["爱立新"]=="爱立信" && terms["S E P"]=="SEP" &&
                        terms["蓝次门"]=="蓝刺门" && terms["远成"]=="远程","Valid guess or cross-batch vote was lost.");
                    Must(new[]{"王明","康先生","12项","不能支持","明华","云消息"}.All(w=>terms[w]==w),
                        "Unchanged, legacy, protected or missing term lacks original fallback.");
                    Must(archive.Transcript==draft && draft.Proof==null && bank.Read().Count==2,
                        "Preview changed the transcript or stored an unapproved mishearing as a canonical term.");
                    var repeated=await client.RecommendationsAsync(archive,profile,s=>{},CancellationToken.None,requested);
                    Must(fixture.Calls==2 && repeated.All(r=>r.Term==terms[r.Heard]),"Recommendations bypassed the candidate cache.");
                }
            }
            Console.WriteLine("PASS  per-row terminology proposals, missing and unsafe fallbacks, cross-batch voting, scope and cache for both providers");
        }
    }
}
