using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Huiyi
{
    internal static partial class Checks
    {
        private static async Task RoomEchoChecks()
        {
            var setup = LiveSettings.Default();
            setup.Inputs[0].Translate = false;
            setup.Inputs[1].Enabled = true;
            var feeds = setup.Resolve(LiveDevices());
            var rows = new ObservableCollection<CaptionRow>();
            var books = feeds.Select(x => new CaptionSession(rows, null, CancellationToken.None, Provider.OpenAI, x)).ToArray();
            var zero = DateTime.UtcNow;
            int number = 0;
            Action<int,int,int,string,bool> say = (lane, begin, duration, text, correlated) => {
                var current = feeds[lane];
                current.Starts.Enqueue(new SpeechStart {
                    At = zero.AddMilliseconds(begin), Order = current.Timeline.Next(),
                    LastSound = duration / 20, Audible = duration / 20,
                    Similar = correlated ? duration / 30 : 0, Alongside = lane == 1 ? duration / 20 : 0
                });
                string id = (++number).ToString();
                books[lane].Accept(new TurnEvent { Id = id, Kind = "order" });
                books[lane].Accept(new TurnEvent { Id = id, Kind = "final", Text = text });
            };
            say(0, 0, 5800, "Could we review the claims and decide on the next steps?", false);
            say(1, 100, 2100, "Could we review the claims?", true);
            say(1, 3100, 2100, "And decide on the next steps.", false);
            Must(rows.Count == 1 && rows[0].Channel == 0, "An echo split at a different point was retained.");

            say(0, 7000, 1800, "We will have the report", false);
            say(0, 9000, 2000, "ready by next Wednesday.", false);
            say(1, 7200, 3600, "We will have the report ready by next Wednesday!", true);
            Must(rows.Count == 3, "Merged mic echo was retained.");
            say(1, 13000, 1500, "Please review the latest version.", false);
            Must(rows.Count == 3, "A likely echo was displayed before the bounded wait.");
            say(0, 12900, 2000, "Please review the latest version.", false);
            await Task.Delay(30);
            Must(rows.Count == 4 && rows.All(x => x.Channel == 0), "Mic result arrived first and escaped reconciliation.");

            say(0, 16000, 3000, "Could we meet at 9:30 next Monday?", false);
            say(1, 16200, 2000, "Could we meet at 9:15 next Monday?", true);
            say(1, 16500, 1800, "Could we meet at 9:30 next Monday? I have a conflict.", true);
            say(1, 16900, 1200, "No.", false);
            say(1, 20100, 1800, "Could we meet at 9:30 next Monday?", false);
            say(0, 24000, 2100, "When is the next meeting?", false);
            say(1, 24100, 3600, "When is the next meeting? Friday at 10:30.", true);
            await Task.WhenAll(books.Select(x => x.EndSession()));
            Must(rows.Count == 11 && rows.Count(x => x.Channel == 1) == 5, "Deleted a correction, interruption, short reply or later repeat.");
            Must(rows.Last().English == "Friday at 10:30." && rows.Any(x => x.English.Contains("Monday? I have a conflict.")),
                "Mixed audio lost the answer or clipped an overlapping comment.");

            // Separate runs must not share playback words or retain a PCM reference in history.
            var next = setup.Resolve(LiveDevices());
            Must(!Object.ReferenceEquals(feeds[0].Echo, next[0].Echo) && !next[1].Echo.Captions.Matches(
                new SpeechStart { At = zero, LastSound = 100, Audible = 100, Alongside = 100, Similar = 100 },
                "Could we review the claims"), "Playback words leaked to the next meeting.");
            Console.WriteLine("PASS  room echo with mismatched boundaries, either result order, time corrections, interruptions and deliberate repeats");
        }

        private static async Task ContinuousCaptions()
        {
            var setup = LiveSettings.Default();
            setup.Inputs[1].Enabled = true;
            var feeds = setup.Resolve(LiveDevices());
            var rows = new ObservableCollection<CaptionRow>();
            var calls = new List<string>();
            var start = DateTime.UtcNow;
            var speaker = new CaptionSession(rows, (speech, earlier, finish, token) => {
                calls.Add(speech);
                var batch = new CaptionBatch();
                foreach (string line in Fixture.English.Take(2))
                    if (speech.Contains(line)) batch.Cues.Add(new CaptionCue { English = line, Chinese = "译文" });
                return Task.FromResult(batch);
            }, CancellationToken.None, Provider.OpenAI, feeds[0]);
            Action<string,string,int> order = (id, previous, seconds) => {
                feeds[0].Starts.Enqueue(new SpeechStart { At = start.AddSeconds(seconds), Order = feeds[0].Timeline.Next() });
                speaker.Accept(new TurnEvent { Kind = "order", Id = id, Previous = previous });
            };
            Action<string,int> final = (id, index) => speaker.Accept(new TurnEvent { Kind = "final", Id = id, Text = Fixture.English[index] });
            order("a", "", 0); order("b", "a", 3);
            final("b", 1); final("a", 0);
            Must(calls.Count == 1 && calls[0] == Fixture.English[0] + " " + Fixture.English[1] &&
                rows.Count == 2 && rows[1].At == start.AddSeconds(3), "Queued segments lost their shared request or capture times.");
            order("c", "b", 6);
            feeds[1].Timeline.Next(); // An intervening response is still being transcribed.
            order("d", "c", 10);
            final("d", 1); final("c", 0);
            Must(calls.Count == 3, "Two statements across an intervening answer were merged.");
            await speaker.EndSession();

            var mine = new CaptionSession(rows, null, CancellationToken.None, Provider.DeepSeek, feeds[1]);
            mine.Accept(new TurnEvent { Kind = "order", Id = "1" });
            mine.Accept(new TurnEvent { Kind = "final", Id = "1", Text = "I agree, and we'll" });
            Must(rows.Any(x => x.IsPreview && x.Channel == 1), "English-only unfinished fragment was prematurely committed.");
            mine.Accept(new TurnEvent { Kind = "order", Id = "2", Previous = "1" });
            mine.Accept(new TurnEvent { Kind = "final", Id = "2", Text = "review the new claims." });
            await mine.EndSession();
            Must(rows.Single(x => x.Channel == 1).English == "I agree, and we'll review the new claims.", "Lost english-only continuation.");
            Console.WriteLine("PASS  adjacent ASR batches, timestamps, intervening speaker and microphone-only clause continuation");
        }
    }
}
