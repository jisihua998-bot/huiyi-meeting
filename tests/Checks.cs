using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Huiyi
{
    internal static partial class Checks
    {
        private static void Must(bool ok, string message) { if (!ok) throw new Exception(message); }
        private static async Task Until(Func<bool> done, string name, Fixture server)
        {
            var timer = Stopwatch.StartNew();
            while (!done())
            {
                server.Check();
                if (timer.ElapsedMilliseconds > 9000) throw new Exception("Timed out: " + name);
                await Task.Delay(12);
            }
        }
        private static byte[] Tone()
        {
            var frame = new byte[960];
            for (int i = 0; i < 480; i++)
            {
                short val = (short)(7000 * Math.Sin(2 * Math.PI * i * 250 / 24000));
                frame[2 * i] = (byte)val; frame[2 * i + 1] = (byte)(val >> 8);
            }
            return frame;
        }
        private static void Audio()
        {
            var f = new List<byte[]>();
            var cvt = new PcmConverter(44100, 2, 32, 8, true, f.Add);
            var stereo = new byte[44100 * 8];
            for (int i = 0; i < 44100; i++)
            {
                Buffer.BlockCopy(BitConverter.GetBytes(0.75f), 0, stereo, i * 8, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(-0.25f), 0, stereo, i * 8 + 4, 4);
            }
            for (int i = 0; i < 44100; i += 137)
            {
                int count = Math.Min(137, 44100 - i);
                var chunk = new byte[count * 8];
                Buffer.BlockCopy(stereo, i * 8, chunk, 0, chunk.Length);
                cvt.Push(chunk, count);
            }
            cvt.Flush();
            Must(f.Count == 50 && f.All(x => x.Length == 960 && BitConverter.ToInt16(x, 0) == 8192), "PCM conversion or resampling drift.");
            var packets = new List<byte[]>();
            var gate = new SpeechGate(packets.Add);
            for (int i = 0; i < 60; i++) gate.Push(new byte[960]);
            Must(packets.Count == 0, "Pure silence created a billed turn.");
            for (int i = 0; i < 18; i++) gate.Push(Tone());
            for (int i = 0; i < 25; i++) gate.Push(new byte[960]);
            Must(!packets.Contains(null), "A short hesitation split the audio.");
            for (int i = 0; i < 84; i++) gate.Push(new byte[960]);
            Must(!packets.Contains(null), "A pause shorter than 2.2 seconds closed a normal turn.");
            gate.Push(new byte[960]);
            for (int i = 0; i < 3; i++) gate.Push(Tone());
            gate.Finish();
            Must(packets.Count(x => x == null) == 2 && packets.Last() == null, "Pause or trailing-turn flush failed.");
            packets.Clear();
            for (int i = 0; i < 605; i++) gate.Push(Tone());
            Must(!packets.Contains(null), "Continuous speech was still cut mid-word at 12 seconds.");
            for (int i = 0; i < 12; i++) gate.Push(new byte[960]);
            Must(!packets.Contains(null), "A 240 ms hesitation cut a sentence after 12 seconds.");
            for (int i = 0; i < 300; i++) gate.Push(Tone());
            for (int i = 0; i < 59; i++) gate.Push(new byte[960]);
            Must(!packets.Contains(null), "A short hesitation cut a long sentence after 18 seconds.");
            gate.Push(new byte[960]);
            Must(packets.Count(x => x == null) == 1, "A long utterance did not split after 1.2 s of quiet.");
            foreach (var ms in new[] { 1500, 2200, 3000 })
            {
                packets.Clear();
                gate = new SpeechGate(packets.Add, ms);
                for (int i = 0; i < 32; i++) gate.Push(Tone());
                for (int i = 1; i < ms / 20; i++) gate.Push(new byte[960]);
                Must(!packets.Contains(null), "Early pause at " + ms);
                gate.Push(new byte[960]);
                Must(packets.Count(x => x == null) == 1, "Ignored selected pause at " + ms);
            }
            Console.WriteLine("PASS  44.1 kHz stereo mixing, 24 kHz framing, silence, speech boundaries and flush");
        }
        private static void TestPreferences(string dir)
        {
            string path = Path.Combine(dir, "prefs-test.json");
            var p = new Preferences(path);
            Must(p.Selected == Provider.DeepSeek, "New installation should offer DeepSeek.");
            p.Save(new ApiProfile(Provider.OpenAI, "fixture-key", Preferences.DefaultModel, true));
            Must(!File.ReadAllText(path).Contains("fixture-key"), "Plaintext stored.");
            string servicesPath = Path.ChangeExtension(path, "services.json");
            File.Delete(servicesPath); // A 1.2 installation has just the original OpenAI settings file.
            var loaded = new Preferences(path); loaded.Load();
            Must(loaded.Selected == Provider.OpenAI && loaded.Active.Key == "fixture-key" && loaded.Active.Remember, "Legacy OpenAI settings lost.");
            string legacy = File.ReadAllText(path);
            loaded.Save(new ApiProfile(Provider.DeepSeek, "deep-fixture-key", "", true));
            Must(File.ReadAllText(path) == legacy && !File.ReadAllText(servicesPath).Contains("fixture-key"), "Provider credentials mixed or unencrypted.");
            loaded = new Preferences(path); loaded.Load();
            Must(loaded.Selected == Provider.DeepSeek && loaded.Active.Key == "deep-fixture-key" && loaded.Active.Model == Preferences.DeepSeekModel &&
                loaded.For(Provider.OpenAI).Key == "fixture-key", "DeepSeek or OpenAI did not survive relaunch.");
            p.Save(new ApiProfile(Provider.OpenAI, "session-only", "", false)); // Another already-open window.
            loaded = new Preferences(path); loaded.Load();
            Must(loaded.Selected == Provider.OpenAI && loaded.Active.Key == "" && !loaded.Active.Remember && p.Active.Key == "session-only" &&
                loaded.For(Provider.DeepSeek).Key == "deep-fixture-key", "Concurrent stale window erased a provider.");
            Environment.SetEnvironmentVariable("DEEPSEEK_API_KEY", "deep-env-test");
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", "open-env-test");
            Must(new ApiProfile(Provider.DeepSeek).EffectiveKey == "deep-env-test" && new ApiProfile(Provider.OpenAI).EffectiveKey == "open-env-test",
                "Environment keys not isolated.");
            Environment.SetEnvironmentVariable("DEEPSEEK_API_KEY", null);
            Must(new ApiProfile(Provider.DeepSeek).EffectiveKey == "" && new Preferences(path).Selected == Provider.OpenAI, "Cross-provider fallback.");
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", null);
            File.Delete(path);
            File.Delete(servicesPath);
            Console.WriteLine("PASS  1.2 migration, provider selection, encrypted and session-only keys, independent env and concurrent saves");
        }
        private static async Task Segments()
        {
            var rows = new ObservableCollection<CaptionRow>();
            string last = "", first = "Dr. Jones quoted 3.5 percent.";
            var session = new CaptionSession(rows, (speech, earlier, finish, token) => {
                last = speech;
                if (speech.StartsWith("Just call")) Must(earlier.Contains(first), "Earlier speaking context was lost.");
                var cues = new List<object>();
                if (speech.StartsWith(first)) cues.Add(new { english = first, chinese = "琼斯博士说是 3.5%。" });
                else if (speech.Contains("coffee shop")) cues.Add(new { english = "Just call me, and we'll wait near the coffee shop.", chinese = "给我打电话，我们会在咖啡店附近等你。" });
                else if (finish) cues.Add(new { english = speech, chinese = "如果还需要……" });
                CaptionBatch batch;
                Must(CaptionBatch.TryRead(speech, Json.Encode(new { captions = cues }), finish, out batch), "Faithful punctuation revision was rejected.");
                return Task.FromResult(batch);
            }, CancellationToken.None);
            session.Accept(new TurnEvent { Kind = "delta", Id = "a", Text = first + " Just call me, and" });
            Must(rows.Count == 1 && rows[0].English.Contains("call me") && rows[0].Chinese == "", "Live English was hidden.");
            session.Accept(new TurnEvent { Kind = "order", Id = "a" });
            session.Accept(new TurnEvent { Kind = "final", Id = "a", Text = first + " Just call me and we'll." });
            Must(rows.Count == 2 && rows[0].English == first && rows[1].English == "Just call me and we'll.", "Unfinished subject was not retained.");
            session.Accept(new TurnEvent { Kind = "order", Id = "b", Previous = "a" });
            session.Accept(new TurnEvent { Kind = "final", Id = "b", Text = "Wait near the coffee shop." });
            session.Accept(new TurnEvent { Kind = "final", Id = "b", Text = "duplicate" });
            Must(rows.Count == 2 && rows[1].Chinese.Contains("我们") && last.Contains("we'll. Wait"), "Cross-commit continuation or duplicate final mishandled.");
            session.Accept(new TurnEvent { Kind = "order", Id = "c", Previous = "b" });
            session.Accept(new TurnEvent { Kind = "final", Id = "c", Text = "If you still need" });
            await Task.Delay(2400);
            Must(rows.Last().Chinese.Length > 0 && rows.Last().English == "If you still need", "An isolated unfinished final never appeared in Chinese.");
            await session.EndSession();
            CaptionBatch invalid;
            Must(!CaptionBatch.TryRead("We meet at 9:30.", "{\"captions\":[{\"english\":\"We meet at 9:15.\",\"chinese\":\"九点一刻\"}]}", true, out invalid), "A changed time passed source alignment.");
            Console.WriteLine("PASS  live English, cross-turn subjects, incomplete silence/stop, punctuation alignment, numerals and duplicate finals");
        }
        private static void SimulatedCapture(AudioSource source, Action<byte[]> frame, Action gap, Action ready, CancellationToken token)
        {
            ready();
            for (int turn = 0; turn < 3; turn++)
            {
                for (int i = 0; i < 20; i++) frame(Tone());
                if (turn == 2) break;
                for (int i = 0; i < SpeechGate.PauseMilliseconds / 20 + 3; i++) frame(new byte[960]);
            }
            token.WaitHandle.WaitOne();
        }
        private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                var match = child as T;
                if (match != null) yield return match;
                foreach (var descendant in Descendants<T>(child)) yield return descendant;
            }
        }
        private static void Snap(Window w, string path)
        {
            w.UpdateLayout();
            var visual = (FrameworkElement)w.Content;
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(visual.ActualWidth), (int)Math.Ceiling(visual.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var file = File.Create(path)) encoder.Save(file);
        }
        private static void Press(Button button) { button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button)); }
        private static bool Enter(TextBox target)
        {
            var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target), Environment.TickCount, Key.Return)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            target.RaiseEvent(e);
            return e.Handled;
        }

        private static async Task DesktopFlow(string root, Provider provider)
        {
            bool deepSeek = provider == Provider.DeepSeek;
            string dir = Path.Combine(root, provider.ToString());
            Directory.CreateDirectory(dir);
            using (var server = new Fixture())
            using (var http = new HttpClient(new HttpClientHandler { UseProxy = false }))
            {
                var prefs = new Preferences(Path.Combine(dir, "setup.json"));
                var api = new Translator(http, server.Responses, server.DeepResponses);
                var held = ModifierKeys.None;
                var desk = new MainDesk(prefs, api, p => p == Provider.DeepSeek ? (IListeningSession)new DeepSeekListening(http, server.Asr, SimulatedCapture) :
                    new Listening(server.Realtime, SimulatedCapture), () => held);
                var w = desk.Window;
                Offscreen(w);
                try
                {
                    var settingsWindow = Assets.Read<Window>("Settings.xaml");
                    Must(settingsWindow.FindName("ApiKey") is PasswordBox, "Settings did not load.");
                    settingsWindow.Close();
                    var input = (TextBox)w.FindName("Input"); var submit = (Button)w.FindName("Translate");
                    var output = (TextBlock)w.FindName("Spoken"); var listen = (Button)w.FindName("Listen");
                    var list = (ItemsControl)w.FindName("Captions");
                    var rows = (ObservableCollection<CaptionRow>)list.ItemsSource;
                    w.UpdateLayout();
                    Snap(w, Path.Combine(dir, "initial.png"));
                    Must(!submit.IsEnabled, "Empty input can be submitted.");
                    input.Text = "第一句";
                    Must(!Enter(input) && server.Requests == 0, "Plain Enter submitted text.");
                    Window config = null;
                    bool textOnlyHighlighted = false;
                    var setupAction = w.Dispatcher.BeginInvoke(new Action(delegate {
                        config = Application.Current.Windows.OfType<Window>().First(x => x.Owner == w);
                        ((ComboBox)config.FindName("ServiceChoice")).SelectedItem = provider;
                        ((PasswordBox)config.FindName("ApiKey")).Password = deepSeek ? "deep-fixture-key" : "fixture-key";
                        if (!deepSeek)
                        {
                            ((ComboBox)config.FindName("MeetingModelChoice")).SelectedValue = "gpt-6.2-sol";
                            var audio = (CheckBox)config.FindName("IncludeAudio");
                            audio.IsChecked = false;
                            config.UpdateLayout();
                            var costs = (ItemsControl)config.FindName("Estimates");
                            textOnlyHighlighted = Descendants<TextBlock>(costs).Any(x => x.Text == "0.22" && x.FontWeight == FontWeights.SemiBold);
                            audio.IsChecked = true;
                        }
                        Snap(config, Path.Combine(dir, "provider-settings.png"));
                        Press((Button)config.FindName("Save"));
                    }));
                    held = ModifierKeys.Control;
                    Must(Enter(input), "Ctrl+Enter did not submit.");
                    held = ModifierKeys.None;
                    await setupAction.Task;
                    Must(deepSeek || textOnlyHighlighted, "Disabling cloud audio did not update the selected 120-minute text cost.");
                    Must(prefs.Active.MeetingModel == (deepSeek ? Preferences.DeepSeekModel : "gpt-6.2-sol"), "Meeting choice lost on save.");
                    Must(config != null && prefs.Selected == provider && prefs.Active.Key == (deepSeek ? "deep-fixture-key" : "fixture-key"),
                        "First-run setup did not resume the submitted action.");
                    await Until(() => server.Requests >= 1, "old request", server);
                    input.Text = "确认 / 周五 / 截止？"; Press(submit);
                    input.Text = "下一条中文草稿";
                    await Until(() => output.Text.Length > 0 && output.Text != Fixture.Written, "visible streaming English", server);
                    await Until(() => output.Text == Fixture.Written && ((Button)w.FindName("Copy")).IsEnabled, "completed translation", server);
                    await Task.Delay(500);
                    Must(input.Text == "下一条中文草稿", "Late response overwrote the new input.");
                    Must(output.Text == Fixture.Written, "Late response overwrote the new output.");
                    Console.WriteLine("PASS  " + provider + " keyboard panel, streaming English, overlapping requests and independent draft");
                    await CheckWordGuide(w, server, dir);
                    server.DropOnce = deepSeek ? 0 : 1;
                    Press(listen);
                    await Until(() => server.Commits + server.Uploads == 2 && rows.Count >= 2 && rows[0].Chinese == Fixture.Chinese[0] && rows[1].Chinese == Fixture.Chinese[1], "automatic ordered bilingual captions", server);
                    if (deepSeek)
                    {
                        var switchService = w.Dispatcher.BeginInvoke(new Action(delegate {
                            var dialog = Application.Current.Windows.OfType<Window>().First(x => x.Owner == w);
                            var combo = (ComboBox)dialog.FindName("ServiceChoice");
                            combo.SelectedItem = Provider.OpenAI;
                            Must(((PasswordBox)dialog.FindName("ApiKey")).Password == "" && (string)((ComboBox)dialog.FindName("ModelChoice")).SelectedValue == Preferences.DefaultModel,
                                "DeepSeek key or model copied into OpenAI fields.");
                            ((PasswordBox)dialog.FindName("ApiKey")).Password = "fixture-key";
                            Press((Button)dialog.FindName("Save"));
                        }));
                        Press((Button)w.FindName("Settings")); await switchService.Task;
                        Must(prefs.Selected == Provider.OpenAI, "Provider change did not take effect.");
                    }
                    Press(listen);
                    try
                    {
                        await Until(() => server.Commits + server.Uploads == 3 && rows.Count == 3 && rows[2].Retry && (string)listen.Content == "开始听译", provider + " stop flush and retry", server);
                    }
                    catch
                    {
                        Console.Error.WriteLine("Stop state for " + provider + ": commits=" + server.Commits + ", uploads=" + server.Uploads +
                            ", connections=" + server.Connections + ", requests=" + server.Requests + ", last=" + server.LastTries + ", button=" + listen.Content +
                            ", notice=" + ((TextBlock)w.FindName("ListenNotice")).Text + ", rows=" + String.Join(" | ", rows.Select(r => r.English + " " + r.State)));
                        throw;
                    }
                    w.UpdateLayout();
                    var retry = Descendants<Button>(list).First(b => Object.Equals(b.Tag, "RetryCaption") && b.Visibility == Visibility.Visible);
                    Press(retry);
                    await Until(() => rows[2].Chinese == Fixture.Chinese[2], "caption retry", server);
                    Must(rows.Select(x => x.English).SequenceEqual(Fixture.English) && rows.Select(x => x.Chinese).SequenceEqual(Fixture.Chinese), "Caption rows out of order.");
                    Must(server.LastTries == 2, "Missing retry or duplicate translation.");
                    Must(deepSeek ? server.Uploads == 3 && server.Connections == 0 && server.OpenAIRequests == 0 && server.DeepSeekRequests > 0 :
                        server.AudioPackets > 0 && server.Connections == 2 && server.DeepSeekRequests == 0 && server.Uploads == 0,
                        "Wrong service for speech, captions or retry.");
                    Snap(w, Path.Combine(dir, "bilingual.png"));
                    w.Width = 495; w.Height = 550; await Task.Delay(80);
                    Press((Button)w.FindName("ListenTab"));
                    w.UpdateLayout();
                    Must(((FrameworkElement)w.FindName("WriteCard")).Visibility == Visibility.Collapsed && ((FrameworkElement)w.FindName("ListenCard")).ActualWidth > 380, "Compact listening layout broken.");
                    Snap(w, Path.Combine(dir, "compact.png"));
                    Press((Button)w.FindName("WriteTab"));
                    Must(input.Text == "下一条中文草稿", "Compact mode lost draft.");
                    input.Text = "断流"; Press(submit);
                    await Until(() => ((TextBlock)w.FindName("WriteNotice")).Text.Contains("中断"), "incomplete response handling", server);
                    Must(!((Button)w.FindName("Copy")).IsEnabled, "Partial output marked complete.");
                    w.Width = 990;
                    for (int i = 0; i < 1200; i++) rows.Add(new CaptionRow { English = Fixture.English[0], Chinese = Fixture.Chinese[0] });
                    await Task.Delay(100); w.UpdateLayout();
                    int realized = Descendants<ListBoxItem>(list).Count();
                    Must(realized > 0 && realized < 100, "Long subtitle history is not virtualized.");
                    server.Check();
                    string transport = deepSeek ? "segmented HTTP ASR and provider-pinned retry" : "WebSocket reconnect and out-of-order/duplicate transcripts";
                    Console.WriteLine("PASS  " + provider + " " + transport + ", ordered subtitles, retry, stop flush, compact view and long history");
                }
                finally { w.Close(); }
            }
        }
        private static async Task Devices()
        {
            var choices = CoreAudio.Sources();
            foreach (var d in choices) Console.WriteLine("SOURCE  " + d.Name);
            foreach (var device in choices.Take(2))
            {
                using (var stop = new CancellationTokenSource(4000))
                {
                    bool opened = false;
                    await Task.Factory.StartNew(() => CoreAudio.Capture(device, bytes => {}, () => {}, () => { opened = true; stop.Cancel(); }, stop.Token), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    Must(opened, "Endpoint failed to start.");
                }
                Console.WriteLine("PASS  open and close real endpoint: " + device.Name);
            }
        }
        [STAThread]
        public static int Main(string[] args)
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            ServicePointManager.DefaultConnectionLimit = 12;
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(Assets.Read<ResourceDictionary>("Theme.xaml"));
            // Offscreen checks inject their own text and key events. Isolate them from the user's active IME composition.
            var fixtureWindow = new Style(typeof(Window), (Style)app.FindResource(typeof(Window)));
            fixtureWindow.Setters.Add(new Setter(InputMethod.IsInputMethodEnabledProperty, false));
            app.Resources.Add(typeof(Window), fixtureWindow);
            int result = 0;
            app.Startup += async delegate {
                try
                {
                    Environment.SetEnvironmentVariable("OPENAI_API_KEY", null, EnvironmentVariableTarget.Process);
                    Environment.SetEnvironmentVariable("DEEPSEEK_API_KEY", null, EnvironmentVariableTarget.Process);
                    Audio(); TestPreferences(args[0]); ModelChecks(args[0]);
                    await WorkspaceChecks(args[0]);
                    await TransportChecks(args[0]);
                    await ReplyPolishChecks(args[0]);
                    await RecordPolishChecks(args[0]);
                    await MaterialChecks(args[0]);
                    await CandidateRecommendationChecks(args[0]);
                    await TermClusterChecks(args[0]);
                    await KnowledgeChecks(args[0], Provider.OpenAI);
                    await KnowledgeChecks(args[0], Provider.DeepSeek);
                    await SuggestionChecks(args[0], Provider.OpenAI);
                    await SuggestionChecks(args[0], Provider.DeepSeek);
                    await DualDesk(args[0]);
                    await ReplyChecks(args[0], Provider.OpenAI);
                    await ReplyChecks(args[0], Provider.DeepSeek);
                    await DualTransport(args[0], Provider.OpenAI);
                    await DualTransport(args[0], Provider.DeepSeek);
                    await SharedWhisper();
                    await MeetingListChecks(args[0]);
                    await TermSheetChecks(args[0]); await CheckSounds(); await Segments();
                    await EngineChecks(args[0]);
                    await DesktopFlow(args[0], Provider.OpenAI);
                    await DesktopFlow(args[0], Provider.DeepSeek);
                    await DeepSeekFailureChecks();
                    await MeetingChecks(args[0]);
                    if (args.Length > 1) await Devices();
                    Console.WriteLine("Verified. Layout snapshots: " + args[0]);
                }
                catch (Exception ex) { Console.Error.WriteLine(ex); result = 1; }
                finally { app.Shutdown(); }
            };
            app.Run();
            return result;
        }
    }
}
