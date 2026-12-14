using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Huiyi
{
    internal static partial class Checks
    {
        private static void ThreeSegments(AudioSource source, Action<byte[]> frame, Action gap, Action ready, CancellationToken stop)
        {
            ready();
            for (int n = 0; n < 3; n++)
            {
                for (int i = 0; i < 20; i++) frame(Tone());
                gap();
            }
        }
        private static async Task DeepSeekFailureChecks()
        {
            using (var server = new Fixture())
            using (var http = new HttpClient(new HttpClientHandler { UseProxy = false }))
            {
                var events = new List<TurnEvent>();
                CaptureAudio silence = (source, frame, gap, ready, stop) => {
                    ready();
                    for (int i = 0; i < 100; i++) frame(new byte[960]);
                    gap();
                };
                using (var session = new DeepSeekListening(http, server.Asr, silence))
                    await session.RunAsync("deep-fixture-key", new AudioSource(), () => {}, d => {}, events.Add);
                Must(server.Uploads == 0 && events.Count == 0, "Silent audio was billed.");
                server.NextAsrStatus = 503;
                using (var session = new DeepSeekListening(http, server.Asr, ThreeSegments))
                    await session.RunAsync("deep-fixture-key", new AudioSource(), () => {}, d => {}, events.Add);
                Must(server.Uploads == 3 && events.Select(e => e.Kind).SequenceEqual(new[] {"order","failed","order","final","order","final"}) &&
                    events[2].Previous == events[0].Id && events[5].Text == Fixture.English[2], "Dropped or duplicated a segment around a temporary ASR failure.");
                events.Clear(); server.NextAsrStatus = 402;
                bool stopped = false;
                using (var session = new DeepSeekListening(http, server.Asr, ThreeSegments))
                {
                    try { await session.RunAsync("deep-fixture-key", new AudioSource(), () => {}, d => {}, events.Add); }
                    catch (MeetingError error) { stopped = error.Status == 402 && error.Message.Contains("余额"); }
                }
                Must(stopped && server.Uploads == 4 && events.Last().Kind == "failed" && server.OpenAIRequests == 0 && server.Connections == 0,
                    "Account error consumed more audio or sent it to another provider.");
                server.Check();
                Console.WriteLine("PASS  DeepSeek WAV uploads, silent input, recoverable ASR gaps and billing-error isolation");
            }
        }
    }
}
