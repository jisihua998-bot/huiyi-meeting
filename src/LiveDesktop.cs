using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;

namespace Huiyi
{
    internal sealed partial class MainDesk
    {
        private sealed class Channel
        {
            internal LiveFeed Feed;
            internal IListeningSession Session;
            internal CancellationTokenSource Delay;
            internal bool Ready;
            internal string Problem = "";
        }
        private readonly List<Channel> active = new List<Channel>();
        private CancellationTokenSource loading;
        private string listeningService;

        private void StopChannels(bool abort)
        {
            if (loading != null) loading.Cancel();
            // A Stop can complete the very last task inline and clear the active list.
            foreach (var lane in active.ToArray())
            {
                if (lane.Delay != null) lane.Delay.Cancel();
                if (lane.Session == null) continue;
                if (abort) lane.Session.Abort(); else lane.Session.Stop();
            }
        }
        private void State(Channel lane, string text, bool ready)
        {
            lane.Ready = ready;
            if (closed) return;
            int i = lane.Feed.Index;
            Get<TextBlock>("State" + i).Text = text;
            if (!ready) Get<ProgressBar>("Meter" + i).Value = 0;
            int count = active.Count(x => x.Ready);
            Get<TextBlock>("MicStatus").Text = active.Any(x => x.Ready && x.Feed.Source.Microphone) ? "麦克风收音中" : "";
            listenNotice.Text = String.Join(Environment.NewLine, active.Where(x => x.Problem.Length > 0)
                .Select(x => "音源 " + (x.Feed.Index + 1) + " · " + x.Problem));
            if (!stopRequested)
                SetListeningState(listeningService + " · " + count + "/" + active.Count + " 路收音",
                    count > 0 ? "正在等待发言" : "正在打开音源", "字幕会标明音源与角色，可固定在会议应答栏查看。");
        }

        private async void ToggleListen()
        {
            if (busyListening)
            {
                if (stopRequested) return;
                stopRequested = true;
                StopAutomaticAdvice();
                listen.IsEnabled = false;
                SetListeningState("正在结束…", "正在结束听译", "正在接收最后一句的转写结果。");
                StopChannels(false);
                return;
            }
            bool onlyLocal = settings.Selected == Provider.DeepSeek && settings.LocalLiveSpeech &&
                !configuration.Inputs.Any(x => x.Enabled && x.Translate);
            if (!onlyLocal && !EnsureKey("开始听译")) return;
            var profile = settings.Active;
            bool local = profile.Service == Provider.DeepSeek && settings.LocalLiveSpeech;
            List<LiveFeed> feeds;
            try { feeds = configuration.Resolve(listDevices()); }
            catch (Exception ex)
            {
                listenNotice.Text = MeetingError.Describe(ex);
                SelectPanel(2, true);
                return;
            }
            busyListening = true; stopRequested = false;
            Get<Button>("MeetingConfig").IsEnabled = false;
            listen.Content = "停止听译"; listenNotice.Text = "";
            listen.BorderBrush = listen.Background = System.Windows.Media.Brushes.Firebrick;
            listeningService = local ? "本地 Whisper" : profile.Service.ToString();
            ClearFocus();
            StartReplyRun();
            LocalListening shared = null;
            try
            {
                foreach (var feed in feeds)
                {
                    active.Add(new Channel { Feed = feed });
                    Get<TextBlock>("Source" + feed.Index).ToolTip = feed.Source.Name +
                        (feed.Choice.Translate ? " · 英中双语" : " · 仅英文");
                }
                foreach (var lane in active) State(lane, local ? "加载中" : "连接中", false);
                if (local && newSession == null)
                {
                    loading = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
                    try { shared = new LocalListening(await LocalSpeechWorker.Installed().OpenLiveAsync(loading.Token)); }
                    finally { loading.Dispose(); loading = null; }
                }
                if (!closed && !stopRequested)
                    await Task.WhenAll(active.Select(lane => RunChannel(lane, profile, shared)));
            }
            catch (Exception ex)
            {
                if (!closed && !stopRequested) listenNotice.Text = MeetingError.Describe(ex);
            }
            finally
            {
                if (shared != null) shared.Dispose();
                active.Clear();
                busyListening = false;
                StopAutomaticAdvice();
                if (!closed)
                {
                    Get<Button>("MeetingConfig").IsEnabled = true;
                    listen.IsEnabled = true; listen.Content = "开始听译";
                    listen.ClearValue(Control.BackgroundProperty);
                    listen.ClearValue(Control.BorderBrushProperty);
                    ShowInputs();
                    SetListeningState("已停止", "听译已停止", "点击「开始听译」即可继续。");
                    if (listenNotice.Text.Length > 0)
                    {
                        SelectPanel(2, true);
                        if (rows.Count == 0) Get<TextBlock>("EmptyTitle").Text = "听译尚未收到字幕";
                    }
                }
            }
        }

        private IListeningSession OpenChannel(Provider provider, LocalListening shared)
        {
            if (newSession != null) return newSession(provider);
            if (shared != null) return shared.CreateSession();
            if (provider == Provider.OpenAI) return new Listening();
            return new DeepSeekListening();
        }

        private async Task RunChannel(Channel lane, ApiProfile profile, LocalListening shared)
        {
            var feed = lane.Feed;
            var meter = Get<ProgressBar>("Meter" + feed.Index);
            bool segmented = profile.Service == Provider.DeepSeek;
            var draining = new List<Task>();
            try
            {
                for (int attempt = 0; attempt < 3 && !stopRequested; attempt++)
                {
                    var session = OpenChannel(profile.Service, shared);
                    lane.Session = session;
                    SpeechStart unused;
                    while (feed.Starts.TryDequeue(out unused)) { }
                    var book = new CaptionSession(rows, (speech, earlier, finish, token) =>
                        translator.CaptionsAsync(profile, speech, earlier, finish, token, feed.Choice.Ask), shutdown.Token, profile.Service, feed);
                    Exception failure = null;
                    Task lastEvent = Task.FromResult(true);
                    try
                    {
                        await session.RunAsync(profile.EffectiveKey, feed.Source, () => OnUI(delegate {
                            if (lane.Session != session || stopRequested) return;
                            State(lane, "收音中", true);
                        }), rms => OnUI(delegate {
                            if (lane.Session != session) return;
                            if (rms > 0.006) book.HeardSpeech();
                            meter.Value = Math.Min(100, Math.Sqrt(rms) * 240);
                        }), evt => {
                            lastEvent = OnUI(delegate {
                                book.Accept(evt);
                                if (segmented && lane.Session == session && !stopRequested)
                                    State(lane, evt.Kind == "order" ? "识别中" : "收音中", true);
                            });
                        });
                    }
                    catch (Exception ex) { failure = ex; }
                    bool opened = session.HasOpened;
                    lane.Session = null; session.Dispose();
                    // A final transcript can still be queued on the dispatcher after capture stops.
                    if (!closed) await lastEvent;
                    draining.Add(book.EndSession());
                    if (closed || failure == null || (stopRequested && !opened)) break;
                    bool transient = failure is IOException || failure is WebSocketException;
                    if (segmented || stopRequested || attempt == 2 || !transient || (!opened && attempt == 0))
                    {
                        lane.Problem = MeetingError.Describe(failure);
                        break;
                    }
                    lane.Problem = "连接曾中断，间隔内的发言可能需要重说。";
                    State(lane, "重连中", false);
                    lane.Delay = new CancellationTokenSource();
                    try { await Task.Delay(800 * (attempt + 1), lane.Delay.Token); }
                    catch (OperationCanceledException) { }
                    finally { lane.Delay.Dispose(); lane.Delay = null; }
                }
            }
            catch (Exception ex) { if (!closed) lane.Problem = MeetingError.Describe(ex); }
            finally
            {
                State(lane, lane.Problem.Length > 0 ? "已中断" : "已停止", false);
            }
            if (!closed) await Task.WhenAll(draining);
        }
    }
}
