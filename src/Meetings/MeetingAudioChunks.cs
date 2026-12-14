using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace Huiyi
{
    // Keep the recording timeline intact. A transport boundary is a real piece of audio, not a speaker turn.
    internal sealed class MeetingAudioChunk
    {
        internal long Start, End;
        internal byte[] Wav;

        private const int BytesPerSecond = 48000;
        private const int Frame = BytesPerSecond / 10;
        private const int Limit = 90 * BytesPerSecond;

        internal static IEnumerable<MeetingAudioChunk> Read(string folder, string track, CancellationToken token)
        {
            var buffer = new byte[Limit];
            int used = 0, quiet = 0, bestCut = 0;
            double lowest = Double.MaxValue;
            long consumed = 0;
            var files = Directory.GetFiles(folder, track + "-*.wav").OrderBy(p => p, StringComparer.Ordinal).ToList();
            long total = files.Sum(path => new FileInfo(path).Length - 44);
            foreach (string path in files)
            using (var input = new BinaryReader(File.OpenRead(path)))
            {
                var header = input.ReadBytes(44);
                if (header.Length != 44 || Encoding.ASCII.GetString(header, 36, 4) != "data" ||
                    BitConverter.ToInt16(header, 20) != 1 || BitConverter.ToInt16(header, 22) != 1 ||
                    BitConverter.ToInt32(header, 24) != 24000 || BitConverter.ToInt16(header, 34) != 16)
                    throw new InvalidDataException("转写临时录音格式有误。");
                int remaining = BitConverter.ToInt32(header, 40);
                if (remaining < 0 || (remaining & 1) != 0 || remaining != input.BaseStream.Length - 44)
                    throw new InvalidDataException("转写临时录音不完整。");
                while (remaining > 0)
                {
                    token.ThrowIfCancellationRequested();
                    int n = Math.Min(remaining, Math.Min(Frame, Limit - used));
                    if (input.Read(buffer, used, n) != n) throw new EndOfStreamException();
                    double energy = 0;
                    for (int i = used; i < used+n; i += 2)
                    {
                        double sample = BitConverter.ToInt16(buffer, i);
                        energy += sample * sample;
                    }
                    energy /= n / 2;
                    used += n;
                    remaining -= n;
                    // A final chunk that fits is sent intact, including short phone recordings.
                    if (total - consumed <= Limit) continue;
                    quiet = energy < 95 * 95 ? quiet + n : 0;
                    if (used >= 78 * BytesPerSecond && energy < lowest)
                    {
                        lowest = energy;
                        bestCut = used - (n / 4) * 2;
                    }
                    if (used < Limit && (used < 55 * BytesPerSecond || quiet < 4 * Frame)) continue;
                    int cut = used == Limit && quiet < 4 * Frame && bestCut > 0 ? bestCut : used;
                    var chunk = Make(buffer, cut, consumed);
                    consumed += cut;
                    used -= cut;
                    Buffer.BlockCopy(buffer, cut, buffer, 0, used);
                    quiet = bestCut = 0;
                    lowest = Double.MaxValue;
                    if (chunk != null) yield return chunk;
                }
            }
            var tail = Make(buffer, used, consumed);
            if (tail != null) yield return tail;
        }

        private static MeetingAudioChunk Make(byte[] data, int length, long offset)
        {
            // Skip digital silence without applying a voice gate that could drop quiet microphone speech.
            int i = 0;
            while (i < length && Math.Abs((int)BitConverter.ToInt16(data, i)) <= 1) i += 2;
            if (i == length) return null;
            int first = Math.Max(0, i - BytesPerSecond / 4);
            int last = length - 2;
            while (Math.Abs((int)BitConverter.ToInt16(data, last)) <= 1) last -= 2;
            int end = Math.Min(length, last + 2 + BytesPerSecond / 4);
            using (var pcm = new MemoryStream(end - first))
            {
                pcm.Write(data, first, end - first);
                return new MeetingAudioChunk {Wav = AudioTranscription.Wave(pcm),
                    Start = (offset + first) * 1000 / BytesPerSecond,
                    End = ((offset + end) * 1000 + BytesPerSecond - 1) / BytesPerSecond};
            }
        }
    }
}
