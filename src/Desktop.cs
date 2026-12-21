using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;

[assembly: AssemblyTitle("会译")]
[assembly: AssemblyDescription("会议中文口语翻译和英文实时听译")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

namespace Huiyi
{
    internal static class Assets
    {
        internal static T Read<T>(string name) where T : class
        {
            using (var stream = typeof(Assets).Assembly.GetManifestResourceStream(name))
                return (T)XamlReader.Load(stream);
        }
        internal static BitmapImage Mark()
        {
            using (var stream = typeof(Assets).Assembly.GetManifestResourceStream("Mark.png"))
            {
                var image = new BitmapImage();
                image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.StreamSource = stream; image.EndInit();
                image.Freeze();
                return image;
            }
        }
    }

    internal static class Program
    {
        [STAThread]
        public static void Main()
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            ServicePointManager.DefaultConnectionLimit = 12;
            ServicePointManager.Expect100Continue = false;
            var app = new Application();
            app.Resources.MergedDictionaries.Add(Assets.Read<ResourceDictionary>("Theme.xaml"));
            var settings = Preferences.LoadDefault();
            var desk = new MainDesk(settings, new Translator(), provider => {
                if (provider == Provider.OpenAI) return new Listening();
                if (settings.LocalLiveSpeech) return new LocalListening(LocalSpeechWorker.Installed());
                return new DeepSeekListening();
            });
            app.Run(desk.Window);
        }
    }

    internal sealed class MainDesk
    {
        public readonly Window Window;
        private readonly Preferences settings;
        private readonly Translator translator;
        private readonly Func<Provider,IListeningSession> newSession;
        private readonly TextBox input;
        private readonly TextBlock spoken, writeNotice, listenNotice;
        private readonly WordGuide wordGuide;
        private readonly ComboBox sources;
        private readonly Button listen, translate, copy;
        private readonly ScrollViewer scroll;
        private readonly ObservableCollection<CaptionRow> rows = new ObservableCollection<CaptionRow>();
        private readonly SemaphoreSlim captionSlots = new SemaphoreSlim(3);
        private readonly CancellationTokenSource shutdown = new CancellationTokenSource();
        private CancellationTokenSource typed, retryDelay;
        private string submitted;
        private IListeningSession live;
        private MeetingDesk meetingDesk;
        private bool busyListening, stopRequested, closed, follow = true, compactListen;

        internal MainDesk(Preferences settings, Translator translator, Func<Provider,IListeningSession> newSession,
            Func<ModifierKeys> modifiers = null)
        {
            this.settings = settings; this.translator = translator; this.newSession = newSession;
            var readModifiers = modifiers ?? (() => Keyboard.Modifiers);
            Window = Assets.Read<Window>("Main.xaml");
            Window.Title = "会译 " + typeof(MainDesk).Assembly.GetName().Version.ToString(3);
            var mark = Assets.Mark();
            Window.Icon = mark; Get<Image>("Logo").Source = mark;
            var screen = SystemParameters.WorkArea;
            Window.Width = Math.Min(Window.Width, screen.Width - 14);
            Window.Height = Math.Min(Window.Height, screen.Height - 14);
            input = Get<TextBox>("Input"); spoken = Get<TextBlock>("Spoken");
            wordGuide = new WordGuide(Window, settings, translator);
            writeNotice = Get<TextBlock>("WriteNotice"); listenNotice = Get<TextBlock>("ListenNotice");
            translate = Get<Button>("Translate"); copy = Get<Button>("Copy"); listen = Get<Button>("Listen");
            sources = Get<ComboBox>("Sources");
            var captions = Get<ListBox>("Captions");
            captions.ApplyTemplate();
            scroll = (ScrollViewer)captions.Template.FindName("CaptionViewport", captions);
            captions.ItemsSource = rows;
            rows.CollectionChanged += delegate { Get<StackPanel>("Empty").Visibility = Show(rows.Count == 0); };
            scroll.ScrollChanged += delegate(object sender, ScrollChangedEventArgs e) {
                if (!Object.ReferenceEquals(e.OriginalSource, scroll)) return;
                if (e.ExtentHeightChange == 0) follow = scroll.ScrollableHeight - scroll.VerticalOffset < 5;
                else if (follow) scroll.ScrollToEnd();
            };
            input.TextChanged += delegate { InputChanged(); };
            input.PreviewKeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Key == Key.Return && readModifiers() == ModifierKeys.Control)
                {
                    e.Handled = true;
                    if (!e.IsRepeat) Submit();
                }
            };
            translate.Click += delegate { Submit(); };
            copy.Click += delegate {
                try { Clipboard.SetText(wordGuide.Sentence); writeNotice.Text = "已复制英文"; }
                catch (ExternalException) { writeNotice.Text = "剪贴板正在使用，请再点一次复制。"; }
            };
            listen.Click += delegate { ToggleListen(); };
            Get<Button>("Settings").Click += delegate { EditSettings(""); };
            Get<Button>("Meetings").Click += delegate {
                if (meetingDesk == null)
                {
                    meetingDesk = MeetingDesk.Create(settings, translator, EditSettings);
                    meetingDesk.Window.Closed += delegate { meetingDesk = null; };
                    meetingDesk.Window.Show();
                }
                else
                {
                    if (meetingDesk.Window.WindowState == WindowState.Minimized) meetingDesk.Window.WindowState = WindowState.Normal;
                    meetingDesk.Window.Activate();
                }
            };
            Get<Button>("Pin").Click += delegate {
                Window.Topmost = !Window.Topmost;
                Get<Button>("Pin").Content = Window.Topmost ? "已置顶" : "窗口置顶";
            };
            Get<Button>("WriteTab").Click += delegate { compactListen = false; Layout(); input.Focus(); };
            Get<Button>("ListenTab").Click += delegate { compactListen = true; Layout(); };
            Window.AddHandler(Button.ClickEvent, new RoutedEventHandler(delegate(object sender, RoutedEventArgs e) {
                var button = e.OriginalSource as Button;
                if (button == null || !Object.Equals(button.Tag, "RetryCaption")) return;
                var row = button.DataContext as CaptionRow;
                if (row != null && row.Retry) TranslateCaption(row);
            }));
            RefreshSources();
            sources.DropDownOpened += delegate { RefreshSources(); };
            Window.SizeChanged += delegate { Layout(); };
            Window.Loaded += delegate { Layout(); input.Focus(); };
            Window.Closed += delegate {
                closed = true; stopRequested = true; shutdown.Cancel(); wordGuide.Reset();
                if (typed != null) typed.Cancel();
                if (live != null) live.Abort();
                if (retryDelay != null) retryDelay.Cancel();
            };
            InputChanged(); KeyStatus();
        }
        private T Get<T>(string name) where T : FrameworkElement { return (T)Window.FindName(name); }
        private static Visibility Show(bool show) { return show ? Visibility.Visible : Visibility.Collapsed; }
        private Task OnUI(Action action)
        {
            if (Window.Dispatcher.HasShutdownStarted) return Task.FromResult(false);
            return Window.Dispatcher.BeginInvoke(new Action(delegate { if (!closed) action(); })).Task;
        }
        private void InputChanged()
        {
            Get<TextBlock>("InputHint").Visibility = Show(input.Text.Length == 0);
            translate.IsEnabled = !String.IsNullOrWhiteSpace(input.Text);
        }
        private void Layout()
        {
            bool narrow = Window.ActualWidth > 0 && Window.ActualWidth < 815;
            Get<StackPanel>("CompactTabs").Visibility = Show(narrow);
            var grid = Get<Grid>("Columns");
            grid.ColumnDefinitions[0].Width = new GridLength(narrow ? 1 : 46, GridUnitType.Star);
            grid.ColumnDefinitions[1].Width = new GridLength(narrow ? 0 : 14);
            grid.ColumnDefinitions[2].Width = narrow ? new GridLength(0) : new GridLength(54, GridUnitType.Star);
            var a = Get<Border>("WriteCard"); var b = Get<Border>("ListenCard");
            a.Visibility = Show(!narrow || !compactListen);
            b.Visibility = Show(!narrow || compactListen);
            Grid.SetColumn(b, narrow ? 0 : 2);
            Get<Button>("WriteTab").FontWeight = compactListen ? FontWeights.Normal : FontWeights.Bold;
            Get<Button>("ListenTab").FontWeight = compactListen ? FontWeights.Bold : FontWeights.Normal;
            bool shortWindow = Window.ActualHeight > 0 && Window.ActualHeight < 600;
            input.Height = shortWindow ? 48 : 84;
            spoken.FontSize = shortWindow ? 21 : 24;
            Get<DockPanel>("WriteHeading").Visibility = Show(!(narrow && shortWindow));
            Get<Border>("HeaderBar").Padding = shortWindow ? new Thickness(17,6,17,6) : new Thickness(22,15,22,15);
            Get<StackPanel>("CompactTabs").Margin = new Thickness(17, shortWindow ? 5 : 12, 17, 0);
            grid.Margin = shortWindow ? new Thickness(12,8,12,4) : new Thickness(17,17,17,8);
            if (shortWindow) a.Padding = new Thickness(12); else a.ClearValue(Border.PaddingProperty);
            Get<TextBlock>("SourceLabel").Margin = shortWindow ? new Thickness(0,4,0,3) : new Thickness(0,14,0,7);
            Get<DockPanel>("SubmitRow").Margin = new Thickness(0, shortWindow ? 5 : 10, 0, 0);
            Get<DockPanel>("OutputRow").Margin = shortWindow ? new Thickness(0,4,0,3) : new Thickness(0,12,0,5);
            Get<Border>("SpokenBox").Padding = shortWindow ? new Thickness(9,4,9,4) : new Thickness(15,12,15,12);
            Get<Border>("ReadingBar").Height = shortWindow ? 75 : 84;
        }
        private void RefreshSources()
        {
            var selected = sources.SelectedItem as AudioSource;
            var choices = CoreAudio.Sources();
            var old = sources.ItemsSource as System.Collections.Generic.List<AudioSource>;
            if (old != null && old.Select(x => x.Name + x.Id).SequenceEqual(choices.Select(x => x.Name + x.Id))) return;
            sources.ItemsSource = choices;
            sources.SelectedItem = selected == null ? choices[0] : choices.FirstOrDefault(x => x.Id == selected.Id && x.Microphone == selected.Microphone) ?? choices[0];
        }
        private void KeyStatus()
        {
            var profile = settings.Active;
            bool key = profile.EffectiveKey.Length != 0;
            Get<System.Windows.Shapes.Ellipse>("KeyDot").Fill = key ? Brushes.SeaGreen : Brushes.DarkGoldenrod;
            Get<TextBlock>("Status").Text = settings.LoadNotice.Length > 0 ? settings.LoadNotice :
                key ? profile.Service + " · API 密钥已配置" : "在「API 设置」中选择服务商，填写自己的 API 密钥。";
            if (!busyListening && rows.Count == 0)
                Get<TextBlock>("EmptyHint").Text = profile.Service == Provider.DeepSeek ?
                    "DeepSeek 会在一段发言结束后自动显示原文和中文。" : "OpenAI 会边听边显示英文，再自动给出中文。";
        }
        private bool EditSettings(string context)
        {
            return EditSettings(Window, context);
        }
        private bool EditSettings(Window owner, string context)
        {
            var dialog = Assets.Read<Window>("Settings.xaml");
            dialog.Owner = owner; dialog.Icon = Window.Icon;
            var area = SystemParameters.WorkArea;
            dialog.MaxHeight = area.Height - 12;
            dialog.MaxWidth = area.Width - 12;
            // Switching from DeepSeek to the taller price table can push Save below the taskbar.
            dialog.SizeChanged += delegate(object sender, SizeChangedEventArgs change) {
                if (dialog.IsLoaded && change.HeightChanged && area.Contains(dialog.Left, dialog.Top)
                    && dialog.Top + change.NewSize.Height > area.Bottom)
                    dialog.Top = Math.Max(area.Top, area.Bottom - change.NewSize.Height - 6);
            };
            ((Button)dialog.FindName("Components")).Click += delegate { EngineComponents.Show(dialog,null,CancellationToken.None); };
            var password = (PasswordBox)dialog.FindName("ApiKey");
            var remember = (CheckBox)dialog.FindName("Remember");
            var localSpeech = (CheckBox)dialog.FindName("LocalLiveSpeech");
            localSpeech.IsChecked = settings.LocalLiveSpeech;
            var models = new ModelSelection(dialog, settings);
            var problem = (TextBlock)dialog.FindName("Problem");
            var selector = (ComboBox)dialog.FindName("ServiceChoice");
            selector.ItemsSource = new[] { Provider.DeepSeek, Provider.OpenAI };
            Provider editing = settings.Selected;
            var drafts = new System.Collections.Generic.Dictionary<Provider,ApiProfile>();
            Action<ApiProfile> show = profile => {
                editing = profile.Service;
                models.Show(editing);
                password.Password = profile.Key;
                remember.IsChecked = profile.Remember;
                ((TextBlock)dialog.FindName("KeyLabel")).Text = editing + " API 密钥";
                ((TextBlock)dialog.FindName("KeyHelp")).Text = "留空时使用环境变量 " + profile.EnvironmentKey + "。";
                problem.Text = context;
            };
            if (busyListening) context = "当前听译沿用启动时的服务和模型，新设置用于下次听译。";
            selector.SelectedItem = editing;
            show(settings.Active);
            selector.SelectionChanged += delegate {
                if (!(selector.SelectedItem is Provider)) return;
                drafts[editing] = models.Profile(editing, password.Password, remember.IsChecked == true);
                var next = (Provider)selector.SelectedItem;
                ApiProfile draft;
                show(drafts.TryGetValue(next, out draft) ? draft : settings.For(next));
            };
            Action<string> browse = site => {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(site) { UseShellExecute = true }); }
                catch (System.ComponentModel.Win32Exception) { problem.Text = "请在浏览器打开 " + site; }
            };
            ((Button)dialog.FindName("GetKey")).Click += delegate {
                browse(editing == Provider.DeepSeek ? "https://platform.deepseek.com/api_keys" : "https://platform.openai.com/api-keys");
            };
            ((Button)dialog.FindName("PriceSource")).Click += delegate { browse("https://developers.openai.com/api/docs/pricing"); };
            ((Button)dialog.FindName("Save")).Click += delegate {
                if (!models.Valid(editing))
                {
                    problem.Text = "请填写完整的自定义模型 ID，名称中不能含有空格。";
                    return;
                }
                try
                {
                    settings.Save(models.Profile(editing, password.Password, remember.IsChecked == true),
                        editing == Provider.DeepSeek ? localSpeech.IsChecked : null);
                    dialog.DialogResult = true;
                }
                catch (Exception) { problem.Text = "保存失败，请检查当前账户是否可以写入本地应用数据目录。"; }
            };
            dialog.Loaded += delegate { password.Focus(); };
            bool accepted = dialog.ShowDialog() == true;
            KeyStatus();
            return accepted && settings.Active.EffectiveKey.Length > 0;
        }
        private bool EnsureKey(string purpose)
        {
            return settings.Active.EffectiveKey.Length > 0 || EditSettings("填写 API 密钥即可" + purpose + "。");
        }
        private async void Submit()
        {
            string source = input.Text.Trim();
            if (source.Length == 0 || (typed != null && source == submitted) || !EnsureKey("翻译当前输入")) return;
            if (typed != null) typed.Cancel();
            var work = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            typed = work; submitted = source;
            var hint = Get<TextBlock>("OutputHint");
            wordGuide.Reset(); copy.IsEnabled = false; hint.Visibility = Visibility.Visible;
            hint.Text = "正在翻译…"; writeNotice.Text = "";
            input.Focus(); input.SelectAll();
            try
            {
                string final = await translator.RunAsync(settings.Active, source, true, text => OnUI(delegate {
                    if (typed != work) return;
                    hint.Visibility = Visibility.Collapsed; spoken.Text = text;
                }), work.Token);
                if (typed != work || closed) return;
                wordGuide.SetSentence(final); hint.Visibility = Visibility.Collapsed; copy.IsEnabled = true;
            }
            catch (Exception ex)
            {
                if (typed == work && !work.IsCancellationRequested && !closed)
                {
                    writeNotice.Text = MeetingError.Describe(ex);
                    hint.Visibility = Show(spoken.Text.Length == 0); hint.Text = "可再次按 Ctrl + Enter";
                }
            }
            finally { if (typed == work) typed = null; work.Dispose(); }
        }
        private async void TranslateCaption(CaptionRow row)
        {
            if (closed || row.Work != null) return;
            var work = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            row.Work = work; row.Retry = false; row.State = "正在翻译…";
            string original = row.English;
            bool acquired = false;
            try
            {
                await captionSlots.WaitAsync(work.Token);
                acquired = true;
                string final = await translator.RunAsync(settings.For(row.Service), original, false, text => OnUI(delegate {
                    if (row.Work == work) row.Chinese = text;
                }), work.Token, row.Context);
                if (row.Work == work && !closed) { row.Chinese = final; row.State = ""; }
            }
            catch (Exception ex)
            {
                if (row.Work == work && !work.IsCancellationRequested && !closed)
                { row.State = MeetingError.Describe(ex); row.Retry = true; }
            }
            finally
            {
                if (acquired) captionSlots.Release();
                if (row.Work == work) row.Work = null;
                work.Dispose();
            }
        }
        private void SetListeningState(string state, string empty, string help)
        {
            Get<TextBlock>("ListenState").Text = state;
            Get<TextBlock>("EmptyTitle").Text = empty;
            Get<TextBlock>("EmptyHint").Text = help;
        }
        private async void ToggleListen()
        {
            if (busyListening)
            {
                if (stopRequested) return;
                stopRequested = true;
                if (live != null) live.Stop();
                if (retryDelay != null) retryDelay.Cancel();
                listen.IsEnabled = false;
                SetListeningState("正在结束…", "正在结束听译", "正在接收最后一句的转写结果。");
                return;
            }
            var source = sources.SelectedItem as AudioSource;
            if (source == null || !EnsureKey("开始听译")) return;
            var profile = settings.Active;
            bool segmented = profile.Service == Provider.DeepSeek;
            string speechService = settings.LocalLiveSpeech && segmented ? "本地 Whisper" : "DeepSeek";
            busyListening = true; stopRequested = false; sources.IsEnabled = false;
            listen.Content = "停止听译"; listenNotice.Text = "";
            try
            {
                for (int attempt = 0; attempt < 3 && !stopRequested; attempt++)
                {
                    var session = newSession(profile.Service);
                    live = session;
                    var book = new CaptionSession(rows, (speech, earlier, finish, token) =>
                        translator.CaptionsAsync(profile, speech, earlier, finish, token), shutdown.Token, profile.Service);
                    SetListeningState(segmented ? "正在打开音源…" : attempt == 0 ? "正在连接…" : "正在重连…",
                        segmented ? "正在打开听译音源" : "正在连接听译服务", "就绪后会开始接收所选音源。");
                    Exception failure = null;
                    Task lastTranscriptEvent = Task.FromResult(true);
                    try
                    {
                        await session.RunAsync(profile.EffectiveKey, source, () => OnUI(delegate {
                            if (live != session || stopRequested) return;
                            SetListeningState(segmented ? speechService + " · 分段收音" : "OpenAI · 正在收音", "正在等对方开口",
                                segmented ? "说完一段后自动显示英文，再显示中文。" : "检测到英语发言后，原文和中文会显示在这里。");
                        }), rms => OnUI(delegate {
                            if (live != session) return;
                            if (rms > 0.006) book.HeardSpeech();
                            Get<ProgressBar>("Meter").Value = Math.Min(100, Math.Sqrt(rms) * 240);
                        }), evt => {
                            lastTranscriptEvent = OnUI(delegate {
                                book.Accept(evt);
                                if (!segmented || live != session || stopRequested) return;
                                if (evt.Kind == "order")
                                    SetListeningState(speechService + " · 正在识别", "正在识别这一段", "收音仍在继续，识别完成后自动显示字幕。");
                                else
                                    SetListeningState(speechService + " · 分段收音", "正在等对方开口", "说完一段后自动显示英文，再显示中文。");
                            });
                        });
                    }
                    catch (Exception ex) { failure = ex; }
                    // RunAsync can finish before the UI has applied the last queued transcript.
                    if (!closed)
                    {
                        try { await lastTranscriptEvent; }
                        catch (OperationCanceledException) { if (!closed) throw; }
                    }
                    var lastCaptions = book.EndSession();
                    if (!closed && (segmented || stopRequested || failure == null)) await lastCaptions;
                    bool opened = session.HasOpened;
                    live = null; session.Dispose();
                    if (closed || failure == null || (stopRequested && !opened)) break;
                    bool transient = failure is IOException || failure is WebSocketException;
                    if (segmented || stopRequested || attempt == 2 || !transient || (!opened && attempt == 0))
                    {
                        listenNotice.Text = MeetingError.Describe(failure);
                        break;
                    }
                    listenNotice.Text = "连接曾中断，间隔内的发言可能需要重说。";
                    SetListeningState("正在重连…", "正在重新连接", "已收到的字幕仍可查看。");
                    retryDelay = new CancellationTokenSource();
                    try { await Task.Delay(800 * (attempt + 1), retryDelay.Token); } catch (OperationCanceledException) { }
                    retryDelay.Dispose(); retryDelay = null;
                }
            }
            finally
            {
                busyListening = false; live = null;
                if (!closed)
                {
                    sources.IsEnabled = true; listen.IsEnabled = true; listen.Content = "开始听译";
                    Get<ProgressBar>("Meter").Value = 0;
                    SetListeningState("已停止", "听译已停止", "选择音源并点击「开始听译」即可继续。");
                    if (listenNotice.Text.Length > 0 && rows.Count == 0) Get<TextBlock>("EmptyTitle").Text = "听译尚未收到字幕";
                }
            }
        }
    }
}
