using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Huiyi
{
    internal static partial class Checks
    {
        private static List<AudioSource> LiveDevices()
        {
            return new List<AudioSource> {
                new AudioSource { Name = "电脑播放声 · 默认设备", DefaultId = "speakers" },
                new AudioSource { Name = "麦克风 · 默认设备", Microphone = true, DefaultId = "mic1" },
                new AudioSource { Name = "麦克风 · 会议室", Microphone = true, Id = "mic1" },
                new AudioSource { Name = "麦克风 · 耳机", Microphone = true, Id = "mic2" }
            };
        }
        private static void InvalidInputs(LiveSettings setup)
        {
            try { setup.Resolve(LiveDevices()); }
            catch (MeetingError) { return; }
            throw new Exception("Invalid sources were accepted.");
        }
        private static void AudioChoices(string dir)
        {
            string path = Path.Combine(dir, "live.json"), notice;
            var setup = LiveSettings.Load(path, out notice);
            Must(setup.PauseMilliseconds == 2200, "Unexpected default pause.");
            File.WriteAllText(path, MeetingFiles.Encode(new { Inputs = setup.Inputs }));
            setup = LiveSettings.Load(path, out notice);
            Must(notice == "" && setup.PauseMilliseconds == 2200, "Unable to migrate the initial 1.9.0 audio settings.");
            setup.PauseMilliseconds = 3000;
            var feeds = setup.Resolve(LiveDevices());
            Must(feeds.Count == 1 && !feeds[0].Source.Microphone && feeds[0].Source.Id == "speakers", "A new install opened a mic.");
            setup.Inputs[0].Enabled = false;
            InvalidInputs(setup);
            setup.Inputs[1].Enabled = true;
            setup.Inputs[1].Role = LiveRole.Unassigned;
            setup.Save(path);
            setup = LiveSettings.Load(path, out notice);
            feeds = setup.Resolve(LiveDevices());
            Must(feeds.Single().Source.Microphone && feeds[0].Label.Contains("未分角色") && !feeds[0].Choice.Translate &&
                feeds[0].PauseMilliseconds == 3000, "Standalone mic lost its role, pause or device.");
            setup.Inputs[0].Enabled = setup.Inputs[0].Microphone = true;
            InvalidInputs(setup);
            setup.Inputs[0].DeviceId = "mic1";
            InvalidInputs(setup);
            setup.Inputs[0].DeviceId = "unplugged";
            InvalidInputs(setup);
            setup.Inputs[0].DeviceId = "mic2";
            feeds = setup.Resolve(LiveDevices());
            Must(feeds.Count == 2 && feeds.All(x => x.Echo == null), "Two independent microphones shared an echo reference.");
            File.WriteAllText(path, "invalid");
            Must(!LiveSettings.Load(path, out notice).Inputs[1].Enabled && notice.Length > 0, "Corrupt settings silently opened the microphone.");
        }

        private static byte[] Samples(Func<int, int> sample)
        {
            byte[] result = new byte[960];
            for (int i = 0; i < 480; i++)
            {
                int value = sample(i);
                result[i * 2] = (byte)value;
                result[i * 2 + 1] = (byte)(value >> 8);
            }
            return result;
        }
        private static void EchoChecks()
        {
            var inputs = LiveSettings.Default();
            inputs.Inputs[1].Enabled = true;
            var feeds = inputs.Resolve(LiveDevices());
            var play = feeds[0]; var mic = feeds[1];
            var random = new Random(192);
            var reference = Enumerable.Range(0, 480 * 26).Select(i => random.Next(-7000, 7000) * 2).ToArray();
            for (int f = 0; f < 26; f++)
                play.Echo.Remember(Samples(j => reference[f * 480 + j]));
            int offset = reference.Length - 480 - 3791;
            var echo = Samples(i => reference[offset + i] / 2);
            int late = reference.Length - 480 - 10241;
            var room = Samples(i => reference[late + i] / 2 + reference[late + i - 727] / 4);
            var cleared = mic.Echo.Reduce(room);
            double after = Enumerable.Range(0, 480).Average(i => Math.Abs((int)BitConverter.ToInt16(cleared, i * 2)));
            Must(after < 300, "A second reflection or a long output delay survived projection: " + after);
            Must(mic.Echo.Reduce(echo).All(x => x == 0), "Non-frame aligned echo did not cancel.");
            var own = Samples(i => (int)(2100 * Math.Sin(i * Math.PI / 20)));
            var mixed = Samples(i => reference[offset + i] / 2 + BitConverter.ToInt16(own, i * 2));
            var result = mic.Echo.Reduce(mixed);
            double error = Enumerable.Range(0, 480).Average(i => Math.Abs(BitConverter.ToInt16(own, i * 2) - BitConverter.ToInt16(result, i * 2)));
            Must(error < 180 && mic.Echo.Reduce(own).SequenceEqual(own), "Near-end speech was muted during double talk.");
            int commits = 0, bytes = 0;
            CaptureAudio capture = (device, frame, gap, ready, token) => {
                for (int i = 0; i < 14; i++) frame(echo);
                gap();
                for (int i = 0; i < 10; i++) frame(own);
            };
            SpeechGate.Capture(capture, mic.Source, b => { if (b == null) commits++; else bytes += b.Length; }, () => {}, level => {}, CancellationToken.None);
            Must(commits == 1 && bytes == 9600, "Echo triggered ASR or the delayed final syllable was lost.");
            Console.WriteLine("PASS  safe playback default, two microphones, missing and duplicate devices, delayed echo, overlapping speech and flush");
        }

        private static async Task EchoCaptions()
        {
            var config = LiveSettings.Default();
            config.Inputs[0].Translate = false;
            config.Inputs[1].Enabled = true;
            var feeds = config.Resolve(LiveDevices());
            var rows = new ObservableCollection<CaptionRow>();
            var books = feeds.Select(x => new CaptionSession(rows, null, CancellationToken.None, Provider.OpenAI, x)).ToArray();
            DateTime zero = DateTime.UtcNow;
            int number = 0;
            Action<int,int,string,bool> say = (i, ms, text, overlap) => {
                string id = (++number).ToString();
                feeds[i].Starts.Enqueue(new SpeechStart { At = zero.AddMilliseconds(ms), Audible = 40, Similar = overlap ? 20 : 0 });
                books[i].Accept(new TurnEvent { Kind = "order", Id = id });
                books[i].Accept(new TurnEvent { Kind = "final", Id = id, Text = text });
            };
            say(0, 0, "Can we meet at 9:30?", false);
            say(1, 150, "can we meet at 9:30", true);
            say(1, 2100, "How about next Wednesday?", true);
            say(0, 2000, "How about next Wednesday?", false);
            Must(rows.Count == 2 && rows.All(x => x.Channel == 0), "Leaked speaker audio duplicated in either arrival order.");
            say(1, 3100, "How about next Wednesday?", true);
            say(0, 5000, "Can we meet at 9:30?", false);
            say(1, 5070, "Can we meet at 9:15?", true);
            say(0, 7100, "Yes.", false);
            say(1, 7200, "Yes.", true);
            say(0, 8400, "Let me check the schedule.", false);
            say(1, 8500, "Let me check the schedule.", false);
            await Task.WhenAll(books.Select(x => x.EndSession()));
            Must(rows.Count == 9 && rows.Count(x => x.Channel == 1) == 4,
                "Lost a short reply, repeated wording, independent speech or time correction.");
            Console.WriteLine("PASS  echo corroboration in either result order, genuine repeats, short replies and conflicting times");
        }

        private sealed class ControlledChannel : IListeningSession
        {
            internal AudioSource Device;
            private Action<TurnEvent> send;
            private readonly TaskCompletionSource<bool> done = new TaskCompletionSource<bool>();
            public bool HasOpened { get { return Device != null; } }
            public Task RunAsync(string key, AudioSource source, Action ready, Action<double> meter, Action<TurnEvent> publish)
            {
                Device = source; send = publish; ready(); meter(0.12);
                return done.Task;
            }
            internal void Say(string text, DateTime time, string id = "same", string previous = "")
            {
                Device.Live.Starts.Enqueue(new SpeechStart { At = time });
                send(new TurnEvent { Kind = "order", Id = id, Previous = previous });
                send(new TurnEvent { Kind = "final", Id = id, Text = text });
            }
            internal void Disconnect() { done.TrySetException(new MeetingError("设备已断开")); }
            public void Stop() { done.TrySetResult(true); }
            public void Abort() { done.TrySetCanceled(); }
            public void Dispose() { }
        }
        private static void Offscreen(Window w)
        {
            w.WindowStartupLocation = WindowStartupLocation.Manual;
            w.Left = -15000; w.Top = -15000; w.ShowInTaskbar = false; w.ShowActivated = false;
            // Fake frames and programmatic drafts need no keyboard focus or active system IME.
            ((TextBox)w.FindName("Input")).Focusable = false;
            ((TextBox)w.FindName("ReplyPoints")).Focusable = false;
            ((TextBox)w.FindName("ReplyEnglish")).Focusable = false;
            w.Show();
        }

        private static async Task DualDesk(string root)
        {
            string dir = Path.Combine(root, "Live");
            Directory.CreateDirectory(dir);
            AudioChoices(dir); EchoChecks(); await EchoCaptions();
            await RoomEchoChecks();
            await ContinuousCaptions();
            using (var server = new Fixture())
            using (var http = new HttpClient(new HttpClientHandler { UseProxy = false }))
            {
                var settings = new Preferences(Path.Combine(dir, "prefs.json"));
                settings.Save(new ApiProfile(Provider.DeepSeek, "deep-fixture-key"));
                var sessions = new List<ControlledChannel>();
                var api = new Translator(http, server.Responses, server.DeepResponses);
                var desk = new MainDesk(settings, api, p => { var s = new ControlledChannel(); sessions.Add(s); return s; }, null, LiveDevices);
                var w = desk.Window;
                Offscreen(w);
                try
                {
                    var input = (TextBox)w.FindName("Input");
                    var config = (Button)w.FindName("MeetingConfig");
                    var listen = (Button)w.FindName("Listen");
                    var list = (ListBox)w.FindName("Captions");
                    var rows = (ObservableCollection<CaptionRow>)list.ItemsSource;
                    var focus = (Grid)w.FindName("Focus0");
                    var mine = (Grid)w.FindName("Focus1");
                    var centre = (Border)w.FindName("AnswerCard");
                    var left = (Border)w.FindName("WriteCard");
                    var right = (Border)w.FindName("ListenCard");
                    var open = w.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(delegate {
                        var dialog = Application.Current.Windows.OfType<Window>().Single(x => x.Owner == w);
                        try
                        {
                            Press((Button)dialog.FindName("Room"));
                            var pause = (ComboBox)dialog.FindName("Pause");
                            Must(pause.SelectedIndex == 1, "The default pause should be 2.2s.");
                            pause.SelectedIndex = 2;
                            Must(((ComboBox)dialog.FindName("Role1")).SelectedIndex == 2 && ((CheckBox)dialog.FindName("Enabled0")).IsChecked == false, "Room role was guessed.");
                            Press((Button)dialog.FindName("Dual"));
                            ((ComboBox)dialog.FindName("Device1")).SelectedIndex = 0;
                            Press((Button)dialog.FindName("Save"));
                            Must(((TextBlock)dialog.FindName("Problem")).Text.Length > 0, "Duplicate device accepted in UI.");
                            Press((Button)dialog.FindName("Dual"));
                            Must(pause.SelectedIndex == 2, "Device presets changed the pause.");
                            pause.SelectedIndex = 1;
                            Snap(dialog, Path.Combine(dir, "config.png"));
                            Press((Button)dialog.FindName("Save"));
                        }
                        finally { if (dialog.IsVisible) dialog.Close(); }
                    }));
                    Press(config); await open.Task;
                    string notice;
                    var saved = LiveSettings.Load(settings.LivePath, out notice);
                    Must(saved.Inputs.All(x => x.Enabled) && !saved.Inputs[1].Translate, "Two-channel preset was not saved.");
                    w.Width = 1270; w.Height = 730;
                    await Task.Delay(70); w.UpdateLayout();
                    Must(left.ActualWidth >= 270 && centre.ActualWidth > left.ActualWidth && Grid.GetColumn(right) == 4, "Three columns in wrong order.");
                    input.Text = "确认一下，截止日期是周五对吗？";
                    Press((Button)w.FindName("Translate"));
                    await Until(() => ((TextBlock)w.FindName("Spoken")).Text == Fixture.Written, "independent typed draft", server);
                    Press((Button)w.FindName("AnswerTab")); w.UpdateLayout();
                    Must(!centre.IsVisible && Grid.GetColumn(right) == 2, "Hiding the middle panel left an empty column.");
                    Press((Button)w.FindName("AnswerTab"));
                    Press(listen);
                    Must(sessions.Count == 2 && !config.IsEnabled, "Dual live sessions did not start.");
                    DateTime first = DateTime.UtcNow;
                    const string answer = "We can have it ready by Friday.";
                    sessions[1].Say(answer, first.AddSeconds(2));
                    await Until(() => rows.Count == 1 && !rows[0].IsPreview, "my caption before remote completion", server);
                    Must(server.Requests == 1 && rows[0].Chinese == "", "Transcription-only triggered a translation request.");
                    sessions[0].Say(Fixture.English[0], first);
                    await Until(() => rows.Count == 2 && rows[0].Chinese == Fixture.Chinese[0], "sorted two-channel captions", server);
                    Must(rows[1].English == answer && rows[1].Label.Contains("我方") && rows[0].Label.Contains("对方") &&
                        focus.DataContext == rows[0] && mine.DataContext == rows[1], "Late ASR, duplicate IDs or role mapping broke the timeline.");
                    Must(((TextBlock)w.FindName("MicStatus")).Text.Length > 0 && ((ProgressBar)w.FindName("Meter0")).Value > 0 &&
                        ((ProgressBar)w.FindName("Meter1")).Value > 0, "Missing independent audio status.");
                    Snap(w, Path.Combine(dir, "dual.png"));
                    var pin = Descendants<Button>(list).First(b => Object.Equals(b.Tag, "FocusCaption") && b.DataContext == rows[0]);
                    Press(pin);
                    sessions[0].Say(Fixture.English[1], first.AddSeconds(4), "two", "same");
                    await Until(() => rows.Count == 3 && rows[2].Chinese == Fixture.Chinese[1], "second remote caption", server);
                    Must(focus.DataContext == rows[0], "New subtitles replaced the pinned quote.");
                    Press((Button)w.FindName("FollowLatest"));
                    Must(focus.DataContext == rows[2], "Cannot return to live subtitles.");
                    w.Width = 450; w.Height = 485; await Task.Delay(80);
                    Press((Button)w.FindName("AnswerTab"));
                    Snap(w, Path.Combine(dir, "small.png"));
                    Must(centre.IsVisible && !right.IsVisible && !left.IsVisible && listen.IsVisible &&
                        input.Text.StartsWith("确认一下") && mine.DataContext == rows[1], "Compact view lost the mic, draft or stop button.");
                    sessions[0].Disconnect();
                    await Until(() => ((TextBlock)w.FindName("ListenNotice")).Text.Contains("设备已断开"), "independent channel failure", server);
                    sessions[1].Say(Fixture.English[1], first.AddSeconds(7), "two", "same");
                    Press(listen);
                    await Until(() => config.IsEnabled && rows.Count == 4, "flush surviving channel", server);
                    Must(rows[3].English == rows[2].English && rows[3].Chinese == "" && rows[3].Channel == 1 &&
                        !((TextBlock)w.FindName("MicStatus")).Text.Contains("收音中"), "User repeating a phrase was lost.");
                    Press(listen);
                    Must(focus.DataContext == null && mine.DataContext == null && rows.Count == 4, "New listening run inherited stale focus.");
                    Press(listen);
                    await Until(() => config.IsEnabled, "immediate restart and stop", server);
                    server.Check();
                    Console.WriteLine("PASS  dual settings, labels, independent ASR/translation, delayed replies, frozen caption, compact mode, partial failure and restart");
                }
                finally { w.Close(); }
            }
        }

        private static async Task SharedWhisper()
        {
            string engine = Environment.GetEnvironmentVariable("HUIYI_MEETING_ENGINE");
            if (String.IsNullOrWhiteSpace(engine) || !File.Exists(Path.Combine(engine, "models", "whisper-small", "model.bin"))) return;
            var python = new LocalSpeechWorker(engine, Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "meeting_worker.py"));
            var settings = LiveSettings.Default();
            settings.Inputs[0].Microphone = settings.Inputs[1].Enabled = true;
            settings.Inputs[0].DeviceId = "mic2";
            var pair = settings.Resolve(LiveDevices());
            var a = new List<TurnEvent>(); var b = new List<TurnEvent>();
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(80)))
            using (var shared = new LocalListening(await python.OpenLiveAsync(timeout.Token)))
            using (var first = shared.CreateSession(ThreeSegments))
            using (var second = shared.CreateSession(ThreeSegments))
            using (timeout.Token.Register(first.Abort))
            using (timeout.Token.Register(second.Abort))
            {
                await Task.WhenAll(first.RunAsync("", pair[0].Source, () => {}, d => {}, a.Add),
                    second.RunAsync("", pair[1].Source, () => {}, d => {}, b.Add));
                foreach (var group in new[] { a, b })
                    Must(group.Count == 6 && group.Count(x => x.Kind == "final") == 3, "Shared Whisper lost a reply.");
            }
            Console.WriteLine("PASS  one installed offline Whisper worker, independent synthetic inputs and six matched replies");
        }

        // Both streams pass through the actual speech gate and provider transports on loopback.
        private static async Task DualTransport(string root, Provider service)
        {
            string dir = Path.Combine(root, "live-" + service);
            Directory.CreateDirectory(dir);
            using (var server = new Fixture())
            using (var http = new HttpClient(new HttpClientHandler { UseProxy = false }))
            {
                bool deep = service == Provider.DeepSeek;
                var settings = new Preferences(Path.Combine(dir, "config.json"));
                settings.Save(new ApiProfile(service, deep ? "deep-fixture-key" : "fixture-key"));
                var setup = LiveSettings.Default();
                setup.Inputs[0].Translate = false;
                setup.Inputs[1].Enabled = true;
                setup.Save(settings.LivePath);
                CaptureAudio audio = (source, frame, gap, ready, token) => {
                    var tone = source.Microphone ? Samples(j => (int)(5000 * Math.Sin(j * Math.PI / 15))) : Tone();
                    ready();
                    for (int turn = 0; turn < 3; turn++)
                    {
                        for (int i = 0; i < 20; i++) frame(tone);
                        if (turn < 2) gap();
                    }
                    token.WaitHandle.WaitOne();
                };
                var desk = new MainDesk(settings, new Translator(http, server.Responses, server.DeepResponses),
                    p => deep ? (IListeningSession)new DeepSeekListening(http, server.Asr, audio) :
                        new Listening(server.Realtime, audio), null, LiveDevices);
                var w = desk.Window;
                Offscreen(w);
                try
                {
                    var rows = (ObservableCollection<CaptionRow>)((ListBox)w.FindName("Captions")).ItemsSource;
                    var listen = (Button)w.FindName("Listen");
                    Press(listen);
                    await Until(() => rows.Count(x => !x.IsPreview) == 4, "two active " + service + " transports", server);
                    Press(listen);
                    await Until(() => rows.Count == 6 && listen.IsEnabled, "two final " + service + " turns", server);
                    Must(rows.All(x => !x.IsPreview && !x.Retry && x.Chinese == "" && x.State == "") &&
                        rows.Count(x => x.Channel == 1) == 3 && server.Requests == 0, "Merged turns, previews or unwanted translations.");
                    Must(deep ? server.Uploads == 6 && server.Connections == 0 : server.Connections == 2 && server.Commits == 6 && server.Uploads == 0,
                        "Wrong dual provider or missing final audio.");
                    server.Check();
                    Console.WriteLine("PASS  " + service + " simultaneous synthetic playback and mic, distinct connections/segments and stop flush");
                }
                finally { w.Close(); }
            }
        }
    }
}
