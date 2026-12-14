using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Huiyi
{
    internal sealed class CloudMeetingTranscriber
    {
        private readonly LocalSpeechWorker worker;
        private readonly HttpClient client;
        internal CloudMeetingTranscriber(LocalSpeechWorker worker, HttpClient client)
        { this.worker = worker; this.client = client; }

        internal static string EngineName(Provider service)
        {
            return service == Provider.OpenAI ? "OpenAI " + AudioTranscription.OpenAIFileModel + " · 连续原声" : "DeepSeek ASR · 连续原声";
        }

        internal async Task<MeetingTranscript> RunAsync(MeetingArchive archive, ApiProfile profile, Action<string,double> progress, CancellationToken token)
        {
            if (profile.EffectiveKey.Length == 0)
                throw new MeetingError("云端转写需要在 API 设置中配置 " + profile.Service + " 密钥。");
            string workspace = Path.Combine(Path.GetTempPath(), "HuiyiSpeech-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workspace);
            try
            {
                await worker.PrepareCloudAsync(archive.Folder, workspace, (msg,p) => progress(msg, p * 0.15), token).ConfigureAwait(false);
                var turns = new List<MeetingTurn>();
                var speakers = new List<MeetingSpeaker>();
                var tracks = archive.Manifest.Tracks;
                for (int i = 0; i < tracks.Count; i++)
                {
                    var track = tracks[i];
                    string speaker = track.Id + ":cloud";
                    long end = Math.Max(1, archive.Manifest.DurationMs);
                    int slot = i;
                    foreach (var clip in MeetingAudioChunk.Read(workspace, track.Id, token))
                    {
                        token.ThrowIfCancellationRequested();
                        progress(profile.Service + " 正在转写" + track.Label + "  " + MeetingFiles.Time(clip.Start),
                            .15 + .85 * (slot + Math.Min(1, (double)clip.Start / end)) / tracks.Count);
                        string text;
                        try { text = await ReadOrRecognize(archive.Folder, profile, clip.Wav, token).ConfigureAwait(false); }
                        catch (Exception ex)
                        {
                            token.ThrowIfCancellationRequested();
                            throw new MeetingError(track.Label + " " + MeetingFiles.Time(clip.Start) + " 转写未完成。" +
                                MeetingError.Describe(ex) + " 重试会复用已识别的片段。");
                        }
                        if (text.Length > 0)
                            turns.Add(new MeetingTurn {Track = track.Id, Speaker = speaker, Text = Paragraphs(text),
                                StartMs = clip.Start, EndMs = clip.End});
                    }
                    if (turns.Any(t => t.Speaker == speaker))
                        speakers.Add(new MeetingSpeaker { Id = speaker, Name = track.Label });
                }
                var ordered = turns.OrderBy(t => t.StartMs).ThenBy(t => t.Track, StringComparer.Ordinal).ToList();
                var otherEnds = new Dictionary<string, MeetingTurn>();
                for (int i = 0; i < ordered.Count; i++)
                {
                    var turn = ordered[i];
                    turn.Id = "T" + (i+1).ToString("D6");
                    foreach (var other in otherEnds.Values)
                        if (other.Track != turn.Track && Math.Min(other.EndMs, turn.EndMs) - turn.StartMs > 120)
                            other.Overlap = turn.Overlap = true;
                    otherEnds[turn.Track] = turn;
                }
                var result = new MeetingTranscript {Revision = 1, Engine = EngineName(profile.Service), Turns = ordered, Speakers = speakers};
                result.Validate(archive.Manifest);
                return result;
            }
            finally { Directory.Delete(workspace, true); }
        }

        internal static string Paragraphs(string raw)
        {
            var text = new StringBuilder();
            int length = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];
                text.Append(ch);
                length = ch == '\n' ? 0 : length + 1;
                if (length < 100 || i == raw.Length - 1) continue;
                bool end = "。！？!?".IndexOf(ch) >= 0 || (ch == '.' && Char.IsWhiteSpace(raw[i+1]));
                if (end) { text.AppendLine(); length = 0; }
            }
            return text.ToString().Trim();
        }

        internal async Task<string> ReadOrRecognize(string meeting, ApiProfile profile, byte[] wav, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string folder = Path.Combine(meeting, "云端转写分段");
            // The flat cache in 1.4/1.5 contains only DeepSeek ASR. Keep those entries reusable.
            if (profile.Service == Provider.OpenAI) folder = Path.Combine(folder, "OpenAI-" + AudioTranscription.OpenAIFileModel);
            string hash;
            using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(wav)).Replace("-", "");
            string path = Path.Combine(folder, hash + ".json");
            if (File.Exists(path))
            {
                try
                {
                    var entry = Json.Read(File.ReadAllText(path, Encoding.UTF8));
                    object cached;
                    if (entry != null && entry.TryGetValue("text", out cached) && cached is string) return (string)cached;
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }
            string text = await AudioTranscription.MeetingAsync(client, profile, wav, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(folder);
            MeetingFiles.WriteText(path, Json.Encode(new { text = text }));
            return text;
        }
    }
}
