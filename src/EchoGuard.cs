using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Huiyi
{
    // One instance per playback/mic pair. Accessed only on the caption dispatcher.
    // Compare original ASR words, not the punctuation or sentence boundaries chosen by translation.
    internal sealed class EchoGuard
    {
        private sealed class Reference
        {
            internal SpeechStart Sound;
            internal string[] Words;
        }
        private readonly List<Reference> recent = new List<Reference>();
        private TaskCompletionSource<bool> updated = new TaskCompletionSource<bool>();
        internal readonly object Run = new object();

        internal static bool Candidate(SpeechStart mic)
        {
            return mic != null && (mic.HasPlayback || mic.OverlapsPlayback);
        }

        private static bool Concurrent(SpeechStart mic, SpeechStart speaker)
        {
            if (speaker.LastSound == 0 || mic.LastSound == 0)
                return Math.Abs((mic.At - speaker.At).TotalMilliseconds) <= 550;
            // Ignore short overlaps at a change of speaker. A real response may start
            // just before playback trails off; it must not count as a repeat.
            double overlap = (mic.End < speaker.End ? mic.End : speaker.End).Subtract(
                mic.At > speaker.At ? mic.At : speaker.At).TotalMilliseconds;
            return overlap >= 160 && mic.At < speaker.End;
        }

        private static bool Contains(List<string> source, string[] heard)
        {
            for (int start = 0; start + heard.Length <= source.Count; start++)
            {
                int j = 0;
                while (j < heard.Length && source[start + j] == heard[j]) j++;
                if (j == heard.Length)
                {
                    // Never treat loss of a negation as a harmless change of punctuation.
                    if (start > 0 && (source[start - 1] == "not" || source[start - 1] == "never" ||
                        source[start - 1].EndsWith("n't", StringComparison.Ordinal))) continue;
                    return true;
                }
            }
            return false;
        }

        internal bool Matches(SpeechStart mic, string text)
        {
            if (!Candidate(mic)) return false;
            string[] heard = CaptionBatch.EchoWords(text);
            if (heard.Length < (mic.HasPlayback ? 3 : 5)) return false;
            var words = new List<string>();
            foreach (var item in recent)
                if (Concurrent(mic, item.Sound)) words.AddRange(item.Words);
            if (Contains(words, heard)) return true;
            if (!mic.HasPlayback || heard.Length < 6) return false;
            // Allow differences in fillers and articles only, never numbers, polarity
            // or additional words from someone talking over the speaker.
            Func<string,bool> keep = w => w != "uh" && w != "um" && w != "the" && w != "a" && w != "an";
            var main = heard.Where(keep).ToArray();
            return main.Length >= 4 && Contains(words.Where(keep).ToList(), main);
        }

        // A longer pause threshold may put the leaked question and a genuine reply in
        // one mic turn. Only remove a full, verbatim playback prefix with a later tail.
        internal string ReplyOnly(SpeechStart mic, string text)
        {
            if (!Candidate(mic)) return text;
            var heard = CaptionBatch.EchoWords(text);
            foreach (var item in recent)
            {
                int count = item.Words.Length;
                if (count < (mic.HasPlayback ? 4 : 6) || count >= heard.Length ||
                    Math.Abs((mic.At - item.Sound.At).TotalMilliseconds) > 900 ||
                    (mic.End - item.Sound.End).TotalMilliseconds < 320 || !Concurrent(mic, item.Sound)) continue;
                if (item.Words.SequenceEqual(heard.Take(count)))
                    return CaptionBatch.AfterWords(text, count);
            }
            return text;
        }

        internal void Remember(SpeechStart sound, string text, ObservableCollection<CaptionRow> rows)
        {
            if (sound == null || String.IsNullOrWhiteSpace(text)) return;
            recent.Add(new Reference { Sound = sound, Words = CaptionBatch.EchoWords(text) });
            recent.Sort((a, b) => a.Sound.At.CompareTo(b.Sound.At));
            if (recent.Count > 32) recent.RemoveAt(0);

            // A segmented recognizer can return leaked mic audio before the playback
            // transcript arrives. Recheck only this run and only overlapping rows.
            for (int i = rows.Count - 1; i >= 0; i--)
            {
                var row = rows[i];
                if (row.At < sound.At.AddSeconds(-27)) break;
                if (row.PlaybackRun != Run || row.MicSound == null || !Concurrent(row.MicSound, sound)) continue;
                if (Matches(row.MicSound, row.English)) rows.RemoveAt(i);
                else if (row.Chinese.Length == 0)
                {
                    string reply = ReplyOnly(row.MicSound, row.English);
                    if (reply != row.English) { row.English = reply; row.MicSound = null; }
                }
            }
            var old = updated;
            updated = new TaskCompletionSource<bool>();
            old.TrySetResult(true);
        }

        internal async Task<bool> CheckAsync(SpeechStart mic, string text, CancellationToken token)
        {
            if (Matches(mic, text)) return true;
            // A bounded wait only for actual overlapping playback. No waiting for a
            // short acknowledgement, an ordinary reply, or a confirmed remote turn.
            if (!mic.OverlapsPlayback || CaptionBatch.WordCount(text) < (mic.HasPlayback ? 3 : 5) ||
                recent.Any(x => Concurrent(mic, x.Sound) && x.Sound.End >= mic.End)) return false;
            await Task.WhenAny(updated.Task, Task.Delay(1000, token));
            return Matches(mic, text);
        }
    }
}
