using System;
using System.Collections.Generic;
using System.Windows.Media;
using System.Windows.Threading;

namespace Huiyi
{
    internal sealed class MeetingPlayback
    {
        private readonly Action<double> position;

        private readonly Action<string> failure;

        private readonly DispatcherTimer timer;

        private MediaPlayer player;

        private List<MeetingAudioPart> parts;

        private int index;

        private double end;

        private bool opened;

        internal bool Playing
        {
            get
            {
                return player != null;
            }
        }

        internal MeetingPlayback(Action<double> position, Action<string> failure)
        {
            MeetingPlayback meetingPlayback = this;
            this.position = position;
            this.failure = failure;
            timer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(140.0)
            };
            DispatcherTimer dispatcherTimer = timer;
            EventHandler value = delegate
            {
                if (meetingPlayback.opened)
                {
                    double num = meetingPlayback.parts[meetingPlayback.index].StartMs + meetingPlayback.player.Position.TotalMilliseconds;
                    if (num >= meetingPlayback.end)
                    {
                        meetingPlayback.Stop();
                    }
                    position(Math.Min(num, meetingPlayback.end));
                }
            };
            dispatcherTimer.Tick += value;
        }

        internal void Play(List<MeetingAudioPart> audio, double start, double stopAt)
        {
            Stop();
            parts = audio;
            index = parts.FindIndex((MeetingAudioPart part) => part.EndMs > start);
            if (index < 0)
            {
                throw new MeetingError("这个时间点没有此音轨的录音。");
            }
            end = Math.Min(stopAt, parts[parts.Count - 1].EndMs);
            OpenPart(start);
        }

        private void OpenPart(double start)
        {
            MeetingAudioPart part = parts[index];
            MediaPlayer media = new MediaPlayer();
            player = media;
            opened = false;
            media.MediaOpened += delegate
            {
                if (player == media)
                {
                    media.Position = TimeSpan.FromMilliseconds(Math.Max(0.0, start - part.StartMs));
                    opened = true;
                    media.Play();
                    timer.Start();
                }
            };
            media.MediaFailed += delegate(object sender, ExceptionEventArgs e)
            {
                if (player == media)
                {
                    Stop();
                    failure("无法播放这段录音。" + e.ErrorException.Message);
                }
            };
            media.MediaEnded += delegate
            {
                if (player == media)
                {
                    Stop();
                    if (part.EndMs + 1.0 >= end || index + 1 >= parts.Count)
                    {
                        position(Math.Min(part.EndMs, end));
                    }
                    else
                    {
                        index++;
                        OpenPart(parts[index].StartMs);
                    }
                }
            };
            media.Open(new Uri(part.Path));
        }

        internal void Stop()
        {
            timer.Stop();
            MediaPlayer mediaPlayer = player;
            player = null;
            opened = false;
            if (mediaPlayer != null)
            {
                mediaPlayer.Close();
            }
        }
    }
}
