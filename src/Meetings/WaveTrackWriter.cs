using System;
using System.IO;

namespace Huiyi
{
    internal sealed class WaveTrackWriter : IDisposable
    {
        private readonly string folder;

        private readonly string track;

        private readonly WaveFormat format;

        private readonly long origin;

        private readonly long framesPerPart;

        private long totalFrames;

        private long lastCheckpoint;

        private int index;

        private WavePart part;

        internal WaveTrackWriter(string folder, string track, WaveFormat format, long origin)
        {
            this.folder = folder;
            this.track = track;
            this.format = format;
            this.origin = origin;
            framesPerPart = Math.Min(600L * (long)format.Rate, 1000000000L / (long)format.BlockAlign);
        }

        internal void Packet(byte[] data, int frames, uint flags, ulong qpc)
        {
            if (frames > 0)
            {
                long now = MeetingClock.Now;
                long num = (long)qpc;
                if ((flags & 4u) != 0 || num <= 0 || num > now + 20000)
                {
                    num = now - 10000000L * (long)frames / format.Rate;
                }
                long num2 = (long)Math.Round((double)(num - origin) * ((double)format.Rate / 10000000.0));
                long num3 = num2 - totalFrames;
                long num4 = ((totalFrames != 0) ? Math.Max(1, format.Rate * 2 / 1000) : 0);
                if (num3 > num4)
                {
                    Append(null, 0, num3);
                }
                int num5 = (int)((num3 < -num4) ? Math.Min(-num3, frames) : 0);
                Append(((flags & 2u) != 0) ? null : data, num5, frames - num5);
                if (part != null && now - lastCheckpoint >= 20000000)
                {
                    part.Checkpoint();
                    lastCheckpoint = now;
                }
            }
        }

        internal void FillTo(long end)
        {
            long num = (long)Math.Round((double)(end - origin) * ((double)format.Rate / 10000000.0));
            if (num > totalFrames)
            {
                Append(null, 0, num - totalFrames);
            }
        }

        private void Append(byte[] samples, int sourceFrame, long frames)
        {
            while (frames > 0)
            {
                if (part == null)
                {
                    part = new WavePart(Path.Combine(folder, track + "-" + index++.ToString("D5") + ".wav"), format);
                }
                long num = framesPerPart - totalFrames % framesPerPart;
                int num2 = (int)Math.Min(num, frames);
                int offset = ((samples != null) ? (sourceFrame * format.BlockAlign) : 0);
                part.Write(samples, offset, num2 * format.BlockAlign);
                sourceFrame += num2;
                totalFrames += num2;
                frames -= num2;
                if (num2 == num)
                {
                    ClosePart();
                }
            }
        }

        private void ClosePart()
        {
            WavePart wavePart = part;
            part = null;
            if (wavePart != null)
            {
                wavePart.Dispose();
            }
        }

        public void Dispose()
        {
            ClosePart();
        }
    }
}
