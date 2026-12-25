using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Huiyi
{
    // Device packets can end at any sample. The phase carries across packets, including at 44.1 kHz.
    internal sealed class PcmConverter
    {
        private const int OutputRate = 24000;
        private readonly int rate, channels, bits, sampleBytes;
        private readonly bool floating;
        private readonly Action<byte[]> output;
        private int phase, index;
        private double sum;
        private byte[] frame = new byte[960]; // 20 ms of mono PCM16
        public readonly int BlockAlign;
        public PcmConverter(int rate, int channels, int bits, int align, bool floating, Action<byte[]> output)
        {
            if (rate < 8000 || rate > 384000 || channels < 1 || align < channels * (bits / 8) ||
                (floating ? bits != 32 && bits != 64 : bits != 8 && bits != 16 && bits != 24 && bits != 32))
                throw new MeetingError("此音频设备的采样格式暂不支持，请选择其他设备。");
            this.rate = rate; this.channels = channels; this.bits = bits;
            this.sampleBytes = bits / 8; this.BlockAlign = align; this.floating = floating; this.output = output;
        }
        public static PcmConverter FromWaveFormat(IntPtr p, Action<byte[]> output)
        {
            int tag = (ushort)Marshal.ReadInt16(p, 0);
            if (tag == 65534 && Marshal.ReadInt16(p, 16) >= 22)
                tag = Marshal.ReadInt32(p, 24); // KSDATAFORMAT_SUBTYPE_PCM / IEEE_FLOAT
            if (tag != 1 && tag != 3) throw new MeetingError("设备没有提供 PCM 音频，请更换音源。");
            return new PcmConverter(Marshal.ReadInt32(p, 4), Marshal.ReadInt16(p, 2), Marshal.ReadInt16(p, 14),
                Marshal.ReadInt16(p, 12), tag == 3, output);
        }
        private double Sample(byte[] data, int i)
        {
            if (floating) return bits == 32 ? BitConverter.ToSingle(data, i) : BitConverter.ToDouble(data, i);
            if (bits == 16) return BitConverter.ToInt16(data, i) / 32768.0;
            if (bits == 8) return (data[i] - 128) / 128.0;
            if (bits == 32) return BitConverter.ToInt32(data, i) / 2147483648.0;
            return ((data[i] << 8) | (data[i + 1] << 16) | (data[i + 2] << 24)) / 2147483648.0;
        }
        public void Push(byte[] data, int count)
        {
            for (int i = 0; i < count; i++)
            {
                double sample = 0;
                int offset = i * BlockAlign;
                for (int c = 0; c < channels; c++) sample += Sample(data, offset + c * sampleBytes);
                sample /= channels;
                int remaining = OutputRate;
                while (remaining > 0)
                {
                    int weight = Math.Min(rate - phase, remaining);
                    sum += sample * weight;
                    phase += weight;
                    remaining -= weight;
                    if (phase != rate) continue;
                    var pcm = (short)Math.Max(-32768, Math.Min(32767, Math.Round(sum * 32768 / rate)));
                    frame[index++] = (byte)pcm;
                    frame[index++] = (byte)(pcm >> 8);
                    phase = 0;
                    sum = 0;
                    if (index == frame.Length) GiveFrame();
                }
            }
        }
        private void GiveFrame()
        {
            var complete = frame;
            frame = new byte[960];
            index = 0;
            output(complete);
        }
        public void Flush()
        {
            if (index > 0) GiveFrame();
            phase = 0;
            sum = 0;
        }
    }

    internal sealed class SpeechGate
    {
        internal const int PauseMilliseconds = 2200;
        private readonly int pause;
        private readonly Action<byte[]> send;
        private readonly Queue<byte[]> lead = new Queue<byte[]>();
        private readonly List<byte> batch = new List<byte>(3840);
        private int voiced, quiet, valley, frames;
        private double noise = 0.0007, speechLevel;
        private bool talking;
        public double LastLevel { get; private set; }
        public SpeechGate(Action<byte[]> send, int pause = PauseMilliseconds)
        {
            this.send = send;
            this.pause = pause;
        }

        internal static void Capture(CaptureAudio capture, AudioSource source, Action<byte[]> send, Action ready,
            Action<double> meter, CancellationToken stop)
        {
            var gate = new SpeechGate(send, source.Live == null ? PauseMilliseconds : source.Live.PauseMilliseconds);
            var clock = Stopwatch.StartNew();
            SpeechStart turn = null;
            Action<byte[]> accept = data => {
                bool wasTalking = gate.talking;
                gate.Push(data);
                if (!wasTalking && gate.talking && source.Live != null)
                {
                    turn = new SpeechStart {
                        At = DateTime.UtcNow.AddMilliseconds(source.Microphone && source.Live.Echo != null ? -60 : -20),
                        Order = source.Live.Timeline.Next()
                    };
                    source.Live.Starts.Enqueue(turn);
                }
                if (gate.talking && turn != null)
                {
                    turn.Frames++;
                    if (gate.LastLevel > 0.0018)
                    {
                        turn.LastSound = turn.Frames;
                        turn.Audible++;
                        if (source.Microphone && source.Live.Echo != null)
                        {
                            if (source.Live.Echo.Similar) turn.Similar++;
                            if (source.Live.Echo.Playing) turn.Alongside++;
                        }
                    }
                }
                if (clock.ElapsedMilliseconds >= 120) { meter(gate.LastLevel); clock.Restart(); }
            };
            Action gap = () => { gate.Finish(); meter(0); };
            if (source.Live == null) capture(source, accept, gap, ready, stop);
            else source.Live.Capture(capture, accept, gap, ready, stop);
            gate.Finish(); // A normal stop may end during speech, before the next silent gap.
        }

        public void Push(byte[] data)
        {
            double squares = 0;
            for (int i = 0; i < data.Length; i += 2)
            {
                double sample = BitConverter.ToInt16(data, i) / 32768.0;
                squares += sample * sample;
            }
            LastLevel = Math.Sqrt(squares / (data.Length / 2));
            double threshold = Math.Max(0.0018, Math.Min(0.026, noise * (talking ? 2 : 3.5)));
            bool sound = LastLevel > threshold;
            if (!talking)
            {
                lead.Enqueue(data);
                if (lead.Count > 8) lead.Dequeue();
                if (!sound) noise += 0.025 * (LastLevel - noise);
                voiced = sound ? voiced + 1 : 0;
                if (voiced < 2) return;
                talking = true;
                while (lead.Count > 0) Append(lead.Dequeue());
            }
            else Append(data);
            quiet = sound ? 0 : quiet + 1;
            // In continuous narration look for a short low-energy gap between words.
            // Audio transport boundaries do not establish subtitle sentence boundaries.
            speechLevel = Math.Max(LastLevel, speechLevel * 0.987);
            double valleyLevel = Math.Max(threshold, Math.Min(0.016, speechLevel * 0.07));
            valley = LastLevel < valleyLevel ? valley + 1 : 0;
            // Only shorten the wait close to the transport limit. Don't turn a breath
            // into a new utterance halfway through a long question.
            int valleyMs = frames >= 1100 ? 700 : 1200;
            if (quiet * 20 >= pause || (frames >= 900 && valley * 20 >= valleyMs) || frames >= 1250) Finish();
        }
        private void Append(byte[] frame)
        {
            frames++;
            batch.AddRange(frame);
            if (batch.Count >= 3840) SendBatch();
        }
        private void SendBatch()
        {
            if (batch.Count == 0) return;
            send(batch.ToArray());
            batch.Clear();
        }
        public void Finish()
        {
            if (talking)
            {
                while (frames < 6) Append(new byte[960]);
                SendBatch();
                send(null); // Ordered after all audio for this turn.
            }
            talking = false;
            voiced = quiet = valley = frames = 0;
            LastLevel = speechLevel = 0;
            lead.Clear();
        }
    }
}
