using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;

namespace Huiyi
{
    internal sealed class SpeechStart
    {
        internal DateTime At;
        internal int Audible, Similar;
        internal bool HasPlayback { get { return Similar >= 6 && Similar * 4 >= Audible; } }
    }

    // Per source, per run. Record the speaking time before either provider can queue or reorder work.
    internal sealed class LiveFeed
    {
        internal readonly int Index;
        internal readonly LiveChoice Choice;
        internal readonly AudioSource Source;
        internal PlaybackReference Echo;
        internal readonly ConcurrentQueue<SpeechStart> Starts = new ConcurrentQueue<SpeechStart>();
        internal string Label { get { return Choice.Label + " · " + Choice.Kind + " " + (Index + 1); } }

        internal LiveFeed(int index, LiveChoice choice, AudioSource source)
        {
            Index = index; Choice = choice; Source = source; source.Live = this;
        }
        internal SpeechStart NextStart()
        {
            SpeechStart start;
            return Starts.TryDequeue(out start) ? start : new SpeechStart { At = DateTime.UtcNow };
        }

        internal void Capture(CaptureAudio capture, Action<byte[]> push, Action gap, Action ready,
            System.Threading.CancellationToken stop)
        {
            if (Echo == null) { capture(Source, push, gap, ready, stop); return; }
            if (!Source.Microphone)
            {
                capture(Source, x => { Echo.Remember(x); push(x); }, gap, ready, stop);
                return;
            }
            // Let the loopback thread deliver its packets even if the input driver runs slightly ahead.
            var delayed = new Queue<byte[]>();
            Action emit = () => push(Echo.Reduce(delayed.Dequeue()));
            Action flush = () => { while (delayed.Count > 0) emit(); };
            capture(Source, data => {
                delayed.Enqueue(data);
                if (delayed.Count > 2) emit();
            }, () => { flush(); gap(); }, ready, stop);
            flush();
        }
    }

    // A short, in-memory far-end reference, only for a loopback/mic pair. Do not gate
    // the whole mic when the other person is speaking: interruptions must remain audible.
    internal sealed class PlaybackReference
    {
        internal readonly object Run = new object();
        internal bool Similar { get; private set; }
        private const int Frame = 480;
        private readonly short[] recent = new short[Frame * 18], snapshot = new short[Frame * 18], mic = new short[Frame];
        private readonly Stopwatch age = new Stopwatch();
        private int length;
        internal void Remember(byte[] pcm)
        {
            if (pcm.Length != Frame * 2) return;
            lock (recent)
            {
                if (age.ElapsedMilliseconds > 100) length = 0;
                if (length == recent.Length)
                {
                    length -= Frame;
                    Array.Copy(recent, Frame, recent, 0, length);
                }
                Buffer.BlockCopy(pcm, 0, recent, length * 2, pcm.Length);
                length += Frame;
                age.Restart();
            }
        }
        // Called by one microphone thread. Search all sample offsets using a sparse
        // normalized correlation, then verify the peak against the full frame.
        internal byte[] Reduce(byte[] pcm)
        {
            Similar = false;
            if (pcm.Length != Frame * 2) return pcm;
            int count;
            lock (recent)
            {
                if (length == 0 || age.ElapsedMilliseconds > 360) return pcm;
                count = length;
                Array.Copy(recent, snapshot, count);
            }
            Buffer.BlockCopy(pcm, 0, mic, 0, pcm.Length);
            double energy = 0;
            for (int i = 0; i < Frame; i++) energy += mic[i] * mic[i];
            if (energy < 30 * 30 * Frame) return pcm;
            int best = -1;
            double peak = 0;
            for (int start = count - Frame; start >= 0; start--)
            {
                double dot = 0, power = 0;
                for (int j = 0; j < Frame; j += 10)
                {
                    int sample = snapshot[start + j];
                    dot += sample * mic[j]; power += sample * sample;
                }
                double score = dot * dot / (power + 1);
                if (score > peak) { best = start; peak = score; }
            }
            if (best < 0) return pcm;
            double cross = 0, reference = 0;
            for (int i = 0; i < Frame; i++)
            {
                int sample = snapshot[best + i];
                cross += sample * mic[i]; reference += sample * sample;
            }
            // Weak, repeated correlations can flag leakage. Subtraction needs stronger evidence.
            if (reference < 45 * 45 * Frame) return pcm;
            double coherence = cross * cross / (reference * energy);
            Similar = coherence >= 0.20;
            if (coherence < 0.40) return pcm;
            double scale = cross / reference;
            if (Math.Abs(scale) > 3) return pcm;
            var clean = new byte[pcm.Length];
            for (int i = 0; i < Frame; i++)
            {
                int value = (int)Math.Max(-32768, Math.Min(32767, mic[i] - scale * snapshot[best + i]));
                clean[2 * i] = (byte)value;
                clean[2 * i + 1] = (byte)(value >> 8);
            }
            return clean;
        }
    }
}
