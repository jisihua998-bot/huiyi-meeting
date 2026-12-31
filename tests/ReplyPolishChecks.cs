using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Huiyi
{
    internal static partial class Checks
    {
        private sealed class ReplyPrivacyHandler : HttpMessageHandler
        {
            internal int Requests;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                Requests++;
                var body = Json.Read(await request.Content.ReadAsStringAsync());
                var data = Json.Read(Json.Str(body, "input"));
                Must(Json.Str(data, "wording") == "We cannot approve this yet." &&
                    Json.Str(data, "question") == "" && Json.Str(data, "source") == "" &&
                    Json.Str(data, "points") == "" && Json.Encode(data["earlier"]) == "[]" &&
                    !Json.Encode(body).Contains("private-42"), "Rewrite sent more than current wording.");
                return MeetingResponse("We can't approve this yet.");
            }
        }

        private static async Task ReplyPolishChecks(string root)
        {
            Must(MeetingReplies.LooksLikeQuestion("I'm wondering if you have the updated schedule") &&
                MeetingReplies.LooksLikeQuestion("Walk us through the process") &&
                !MeetingReplies.LooksLikeQuestion("We have the updated schedule."), "Indirect request detection failed.");

            var row = new CaptionRow { English = "private-42 question?", Label = "private-42 name" };
            var draft = new ReplyDraft(row) { Points = "private-42 notes", English = "We cannot approve this yet." };
            var earlier = new List<string> { "private-42 context" };
            var active = new ApiProfile(Provider.OpenAI, "fixture");
            var other = new ApiProfile(Provider.DeepSeek, "fixture");
            var plan = SuggestionPlan.Capture(draft, new[] { row }, active, null);
            Must(plan.Matches(draft, active) && !plan.Matches(draft, other), "Preview not tied to active service.");
            row.Chinese = "已更正的问题";
            Must(!plan.Matches(draft, active), "A corrected question reused the old preview.");

            var handler = new ReplyPrivacyHandler();
            using (var client = new HttpClient(handler))
            {
                var api = new Translator(client, new Uri("https://fixture/open"), new Uri("https://fixture/deep"));
                foreach (var mode in new[] { ReplyMode.Shorten, ReplyMode.Soften })
                    await MeetingReplies.Render(api, active, draft, mode, earlier, null, CancellationToken.None);
                bool canceled = false, switched = false;
                try { await MeetingReplies.Render(api, active, draft, ReplyMode.Compose, earlier, null, new CancellationToken(true)); }
                catch (OperationCanceledException) { canceled = true; }
                try { await plan.Generate(api, other, CancellationToken.None); }
                catch (MeetingError) { switched = true; }
                Must(canceled && switched && handler.Requests == 2, "Canceled or wrong-service call escaped.");
            }

            var source = new SuggestionSource { Id = "S1", Kind = "document", Text = "Change was −12.5 %." };
            Func<string,string,string,SuggestedReply> parse = (quote, wording, mode) =>
                SuggestionPlan.Parse(SuggestionPacket(source.Id, quote, wording, mode), new[] { source });
            Must(parse(source.Text, "It was -12.5%.", "supported").Status == "supported", "Valid figure rejected.");
            Must(parse("12.5 %", "It was 12.5%.", "supported").Evidence.Count == 0 &&
                parse("−12", "It was -12.", "supported").Evidence.Count == 0 &&
                parse(source.Text, "Did you mean 20%?", "clarify").Evidence.Count == 0,
                "Clipped figure or invented number slipped through.");
            source.Kind = "terminology";
            Must(parse(source.Text, "It was -12.5%.", "supported").Evidence.Count == 0,
                "Terminology was treated as factual evidence.");
            Console.WriteLine("PASS  meeting rewrite privacy, cancellations, stale previews and figure checks");
        }
    }
}
