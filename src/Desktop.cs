using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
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

[assembly: AssemblyTitle("译席")]
[assembly: AssemblyProduct("译席 LingoSeat")]
[assembly: AssemblyDescription("口语翻译、会议应答、实时听译与会议记录")]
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
            var desk = new MainDesk(settings, new Translator(), null);
            app.Run(desk.Window);
        }
    }

    internal sealed partial class MainDesk
    {
        public readonly Window Window;
        private readonly Preferences settings;
        private readonly Translator translator;
        private readonly Func<Provider,IListeningSession> newSession;
        private readonly TextBox input;
        private readonly TextBlock spoken, writeNotice, listenNotice;
        private readonly WordGuide wordGuide;
        private readonly Button listen, translate, copy;
        private readonly ScrollViewer scroll;
        private readonly ObservableCollection<CaptionRow> rows = new ObservableCollection<CaptionRow>();
        private readonly SemaphoreSlim captionSlots = new SemaphoreSlim(3);
        private readonly CancellationTokenSource shutdown = new CancellationTokenSource();
        private CancellationTokenSource typed;
        private string submitted;
        private MeetingDesk meetingDesk;
        private bool busyListening, stopRequested, closed, follow = true;

        internal MainDesk(Preferences settings, Translator translator, Func<Provider,IListeningSession> newSession,
            Func<ModifierKeys> modifiers = null, Func<System.Collections.Generic.List<AudioSource>> enumerate = null)
        {
            this.settings = settings; this.translator = translator; this.newSession = newSession;
            translator.Bank=new TermBank(settings);
            var readModifiers = modifiers ?? (() => Keyboard.Modifiers);
            Window = Assets.Read<Window>("Main.xaml");
            Window.Title = "译席 · LingoSeat  " + typeof(MainDesk).Assembly.GetName().Version.ToString(3);
            var mark = Assets.Mark();
            Window.Icon = mark; Get<Image>("Logo").Source = mark;
            var screen = SystemParameters.WorkArea;
            Window.Width = Math.Min(Window.Width, screen.Width - 14);
            Window.Height = Math.Min(Window.Height, screen.Height - 14);
            input = Get<TextBox>("Input"); spoken = Get<TextBlock>("Spoken");
            wordGuide = new WordGuide(Window, settings, translator);
            writeNotice = Get<TextBlock>("WriteNotice"); listenNotice = Get<TextBlock>("ListenNotice");
            translate = Get<Button>("Translate"); copy = Get<Button>("Copy"); listen = Get<Button>("Listen");
            var captions = Get<ListBox>("Captions");
            captions.ApplyTemplate();
            scroll = (ScrollViewer)captions.Template.FindName("CaptionViewport", captions);
            captions.ItemsSource = rows;
            rows.CollectionChanged += delegate { Get<StackPanel>("Empty").Visibility = Show(rows.Count == 0); };
            scroll.ScrollChanged += delegate(object sender, ScrollChangedEventArgs e) {
                if (!Object.ReferenceEquals(e.OriginalSource, scroll)) return;
                if (e.ExtentHeightChange == 0) follow = scroll.ScrollableHeight - scroll.VerticalOffset < 5;
                else if (follow) scroll.ScrollToEnd();
                Get<Button>("JumpLatest").Visibility = Show(!follow && scroll.ScrollableHeight > 0);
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
            InitializeLive(enumerate ?? CoreAudio.Sources);
            InitializeReplies(readModifiers);
            InitializeMaterials();
            InitializeWorkspace(readModifiers);
            Get<Button>("TermBank").Click += delegate {
                try
                {
                    var panel=new BankDesk(settings,null);
                    panel.Window.Owner=Window;
                    panel.Window.ShowDialog();
                    if (panel.Changed) InvalidateAdvice();
                }
                catch (Exception ex) { MessageBox.Show(Window,ex.Message,"术语库"); }
            };
            Window.AddHandler(Button.ClickEvent, new RoutedEventHandler(delegate(object sender, RoutedEventArgs e) {
                var button = e.OriginalSource as Button;
                if (button == null) return;
                var row = button.DataContext as CaptionRow;
                if (row == null) return;
                if (Object.Equals(button.Tag, "RetryCaption") && row.Retry) TranslateCaption(row);
                if (Object.Equals(button.Tag, "FocusCaption") && row.CanFocus) PinCaption(row);
                if (Object.Equals(button.Tag, "AnswerCaption") && row.CanFocus) QueueQuestion(row, true);
            }));
            Window.SizeChanged += delegate { Layout(); };
            Window.Loaded += delegate { Layout(); input.Focus(); };
            Window.Closed += delegate {
                closed = true; stopRequested = true; shutdown.Cancel(); wordGuide.Reset();
                if (typed != null) typed.Cancel();
                StopChannels(true);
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
            bool empty = input.Text.Length == 0;
            bool idle = typed == null;
            bool examples = idle && empty && spoken.Text.Length == 0;
            translate.IsEnabled = !String.IsNullOrWhiteSpace(input.Text) && (idle || input.Text.Trim() != submitted);
            Get<Button>("ClearInput").IsEnabled = !empty || !idle || spoken.Text.Length > 0;
            Get<Button>("CancelTranslation").Visibility = Show(!idle);
            Get<ScrollViewer>("Examples").Visibility = Show(examples);
            Get<TextBlock>("OutputHint").Visibility = Show(!examples && spoken.Text.Length == 0);
        }
        private void Layout()
        {
            var grid = Get<Grid>("Columns");
            bool narrow = LayoutColumns(grid);
            FitHome();
            bool shortWindow = Window.ActualHeight > 0 && Window.ActualHeight < 600;
            RefreshCounter();
            Get<ScrollViewer>("QuestionScroll").MaxHeight = shortWindow ? 74 : 92;
            wording.Height = Math.Max(83, Math.Min(240, Window.ActualHeight - 638));
            input.Height = shortWindow ? 48 : 84;
            spoken.FontSize = shortWindow ? 21 : 24;
            Get<DockPanel>("WriteHeading").Visibility = Show(!(narrow && shortWindow));
            Get<Border>("HeaderBar").Padding = Window.ActualWidth < 625 ? new Thickness(9,6,7,6) :
                shortWindow ? new Thickness(17,6,17,6) : new Thickness(21,12,21,12);
            Get<Viewbox>("AudioArt").Height = shortWindow ? 54 : 94;
            Get<DockPanel>("LiveToolbar").Margin = shortWindow ? new Thickness(12,5,12,0) : new Thickness(17,12,17,0);
            grid.Margin = shortWindow ? new Thickness(12,8,12,4) : new Thickness(17,12,17,8);
            foreach (var card in cards) card.Padding = new Thickness(shortWindow ? 12 : Window.ActualWidth < 1140 ? 15 : 19);
            Get<DockPanel>("SourceRow").Margin = shortWindow ? new Thickness(0,4,0,3) : new Thickness(0,14,0,7);
            Get<DockPanel>("SubmitRow").Margin = new Thickness(0, shortWindow ? 5 : 10, 0, 0);
            Get<DockPanel>("OutputRow").Margin = shortWindow ? new Thickness(0,4,0,3) : new Thickness(0,12,0,5);
            Get<Border>("SpokenBox").Padding = Window.ActualHeight < 670 ? new Thickness(9,4,9,4) : new Thickness(15,12,15,12);
            Get<Border>("ReadingBar").Height = shortWindow ? 75 : Math.Max(84, Math.Min(122, Window.ActualHeight - 615));
        }
        private void KeyStatus()
        {
            var profile = settings.Active;
            bool key = profile.EffectiveKey.Length != 0;
            Get<System.Windows.Shapes.Ellipse>("KeyDot").Fill = key ? Brushes.SeaGreen : Brushes.DarkGoldenrod;
            Get<TextBlock>("Status").Text = settings.LoadNotice.Length > 0 ? settings.LoadNotice :
                key ? profile.Service + "  ·  " + profile.Model + "  ·  已配置密钥" : "在「API 设置」中选择服务商，填写自己的 API 密钥。";
            if (!busyListening && rows.Count == 0) ReadyHint();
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
            ResetTranslation();
            var work = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            typed = work; submitted = source;
            var hint = Get<TextBlock>("OutputHint");
            hint.Text = "正在翻译…";
            InputChanged();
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
                    wordGuide.Reset();
                    hint.Text = "按 Ctrl + Enter 重试";
                }
            }
            finally
            {
                if (typed == work)
                {
                    typed = null;
                    if (!closed) InputChanged();
                }
                work.Dispose();
            }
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
            UpdateWelcome();
        }
    }
}
