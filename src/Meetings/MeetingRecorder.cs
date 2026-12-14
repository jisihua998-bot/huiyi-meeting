using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Huiyi
{
    internal sealed class MeetingRecorder
    {
        private readonly MeetingArchive archive;

        private readonly CancellationTokenSource stop = new CancellationTokenSource();

        private readonly long start = MeetingClock.Now;

        private long end;

        internal readonly Task Completion;
        internal long ElapsedMs
        {
            get
            {
                long stopped = Interlocked.Read(ref end);
                return Math.Max(0L, ((stopped == 0 ? MeetingClock.Now : stopped) - start) / 10000);
            }
        }

        internal MeetingRecorder(MeetingArchive archive, IList<RecordingTrack> inputs, Action<string> status, WaveCapture capture)
        {
            MeetingRecorder meetingRecorder = this;
            this.archive = archive;
            List<Task> list = new List<Task>();
            foreach (RecordingTrack input in inputs)
            {
                RecordingTrack selected = input;
                list.Add(Task.Factory.StartNew(delegate
                {
                    meetingRecorder.Record(selected, status, capture);
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
            }
            Completion = Finish(list);
        }

        internal void Stop()
        {
            if (Interlocked.CompareExchange(ref end, MeetingClock.Now, 0L) != 0)
            {
                return;
            }
            try
            {
                stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void Record(RecordingTrack input, Action<string> status, WaveCapture capture)
        {
            WaveTrackWriter writer = null;
            bool opened = false;
            try
            {
                capture(input.Source, delegate(WaveFormat format)
                {
                    writer = new WaveTrackWriter(archive.Folder, input.Track.Id, format, start);
                }, delegate(byte[] buffer, int frames, uint flags, ulong time)
                {
                    writer.Packet(buffer, frames, flags, time);
                }, delegate
                {
                    opened = true;
                    status("正在录制 " + input.Track.Label);
                }, stop.Token);
            }
            catch (OperationCanceledException)
            {
                if (!stop.IsCancellationRequested)
                {
                    throw;
                }
            }
            catch (Exception ex2)
            {
                input.Track.Error = ex2.Message;
                status(input.Track.Label + "录音中断。已保存收到的音频。");
            }
            finally
            {
                try
                {
                    if (writer != null)
                    {
                        using (writer)
                        {
                            long num = Interlocked.Read(ref end);
                            if (opened && num != 0 && string.IsNullOrEmpty(input.Track.Error))
                            {
                                writer.FillTo(num);
                            }
                        }
                    }
                }
                catch (Exception ex3)
                {
                    input.Track.Error = ex3.Message;
                    status(input.Track.Label + "写入失败。请检查磁盘。");
                }
            }
        }

        private async Task Finish(List<Task> tasks)
        {
            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
                long finish = Interlocked.Read(ref end);
                if (finish == 0)
                {
                    Interlocked.CompareExchange(ref end, MeetingClock.Now, 0L);
                }
                archive.FinalizeRecording(ElapsedMs);
            }
            finally
            {
                stop.Dispose();
            }
        }
    }
}
