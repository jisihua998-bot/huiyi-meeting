using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Huiyi
{
    internal sealed partial class MeetingDesk
    {
        internal readonly Window Window;

        private readonly Preferences settings;
        private readonly Func<Window,string,bool> editSettings;
        private readonly LocalSpeechWorker worker;
        private readonly Func<MeetingArchive, ApiProfile, Action<string,double>, CancellationToken, Task<MeetingTranscript>> cloud;
        private readonly DispatcherTimer recordTimer;

        private readonly string library;

        private readonly WaveCapture capture;

        private readonly Func<MeetingArchive, Action<string, double>, CancellationToken, Task<MeetingTranscript>> transcribe;

        private readonly MinutesClient minutes;

        private readonly MeetingPlayback player;

        private readonly AudioSource off = new AudioSource
        {
            Name = "不录此音轨"
        };

        private readonly MeetingSpeaker addSpeaker = new MeetingSpeaker
        {
            Name = "另建说话人…"
        };

        private readonly ComboBox history;

        private readonly ComboBox playbackInput;

        private readonly ComboBox microphoneInput;

        private readonly ComboBox reviewTrack;

        private readonly ComboBox speakerChoice;

        private readonly ComboBox evidence;

        private readonly ListBox turns;

        private readonly ListBox minuteItems;

        private readonly Slider timeline;

        private MeetingArchive archive;

        private MeetingRecorder recording;
        private bool expandCapture;

        private CancellationTokenSource work;

        private bool closing;

        private bool closed;

        private List<TranscriptLine> lines = new List<TranscriptLine>();

        private string ProviderName
        {
            get
            {
                return settings.Selected.ToString();
            }
        }

        private bool Busy
        {
            get
            {
                if (recording == null)
                {
                    return work != null;
                }
                return true;
            }
        }

        internal static MeetingDesk Create(Preferences settings, Translator translator, Func<Window,string,bool> editSettings)
        {
            var worker = LocalSpeechWorker.Installed();
            return new MeetingDesk(settings, MeetingFiles.UserLibrary(), CoreAudio.CaptureWave,
                worker.RunAsync, new MinutesClient(translator), editSettings, worker);
        }

        internal MeetingDesk(Preferences settings, string library, WaveCapture capture, Func<MeetingArchive, Action<string, double>, CancellationToken, Task<MeetingTranscript>> transcribe, MinutesClient minutes,
            Func<Window,string,bool> editSettings, LocalSpeechWorker worker,
            Func<MeetingArchive, ApiProfile, Action<string,double>, CancellationToken, Task<MeetingTranscript>> cloudTranscribe = null)
        {
            MeetingDesk meetingDesk = this;
            this.settings = settings;
            this.editSettings = editSettings;
            this.worker = worker;
            cloud = cloudTranscribe ?? new CloudMeetingTranscriber(worker, Translator.Shared).RunAsync;
            this.library = library;
            this.capture = capture;
            this.transcribe = transcribe;
            this.minutes = minutes;
            Window = Assets.Read<Window>("Meeting.xaml");
            recordTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            recordTimer.Tick += delegate { if (recording != null) ShowRecordingTime(recording.ElapsedMs); };
            Window.Icon = Assets.Mark();
            Window.Width = Math.Min(Window.Width, SystemParameters.WorkArea.Width - 16.0);
            Window.Height = Math.Min(Window.Height, SystemParameters.WorkArea.Height - 16.0);
            history = Get<ComboBox>("History");
            Window.SizeChanged += delegate { FitCapturePanel(); };
            Get<Button>("CaptureToggle").Click += delegate {
                expandCapture = !expandCapture;
                FitCapturePanel();
            };
            playbackInput = Get<ComboBox>("PlaybackInput");
            microphoneInput = Get<ComboBox>("MicrophoneInput");
            reviewTrack = Get<ComboBox>("ReviewTrack");
            speakerChoice = Get<ComboBox>("SpeakerChoice");
            evidence = Get<ComboBox>("Evidence");
            turns = Get<ListBox>("Turns");
            minuteItems = Get<ListBox>("MinuteItems");
            timeline = Get<Slider>("Timeline");
            Action<double> position = delegate(double ms)
            {
                if (!timeline.IsMouseCaptureWithin)
                {
                    timeline.Value = ms;
                }
                UpdateControls();
            };
            player = new MeetingPlayback(position, delegate(string message)
            {
                SetStatus(message);
                UpdateControls();
            });
            timeline.ValueChanged += delegate
            {
                Get<TextBlock>("PlayTime").Text = MeetingFiles.Time((long)timeline.Value);
            };
            timeline.AddHandler(Thumb.DragCompletedEvent, (DragCompletedEventHandler)delegate
            {
                if (player.Playing)
                {
                    Try(PlayTimeline);
                }
            });
            reviewTrack.SelectionChanged += delegate
            {
                player.Stop();
                UpdateControls();
            };
            history.SelectionChanged += delegate
            {
                UpdateControls();
            };
            playbackInput.SelectionChanged += delegate
            {
                UpdateControls();
            };
            microphoneInput.SelectionChanged += delegate
            {
                UpdateControls();
            };
            turns.SelectionChanged += delegate
            {
                SelectTurn();
            };
            turns.MouseDoubleClick += delegate(object sender, MouseButtonEventArgs e)
            {
                if (ItemsControl.ContainerFromElement(turns, e.OriginalSource as DependencyObject) != null)
                {
                    Try(PlayTurn);
                }
            };
            speakerChoice.SelectionChanged += delegate
            {
                SelectSpeaker();
            };
            minuteItems.SelectionChanged += delegate
            {
                SelectEvidence();
            };
            evidence.SelectionChanged += delegate
            {
                UpdateControls();
            };
            settings.Changed += SettingsChanged;
            Get<Button>("Record").Click += RecordClick;
            Get<Button>("MeetingList").Click += delegate { Try(ManageMeetings); };
            Get<Button>("LinkProject").Click += delegate { Try(PickProject); };
            Get<Button>("MeetingBank").Click += delegate { Try(ManageBank); };
            RefreshLink();
            Get<Button>("ImportAudio").Click += async delegate {
                var select = new OpenFileDialog { Title = "选择手机或电脑上的会议录音",
                    Filter = "常见录音|*.m4a;*.mp3;*.wav;*.aac;*.amr;*.3gp;*.mp4;*.ogg;*.opus;*.flac;*.caf;*.webm;*.wma|所有文件|*.*" };
                if (select.ShowDialog(Window) == true) await ImportAudio(select.FileName);
            };
            Get<Button>("BrowseMeeting").Click += delegate {
                var select = new OpenFileDialog { Title = "选择旧会议目录中的 meeting.json", Filter = "译席会议|meeting.json" };
                if (select.ShowDialog(Window) == true) Try(delegate {
                    string folder = Path.GetDirectoryName(select.FileName);
                    if (archive == null || !String.Equals(archive.Folder, folder, StringComparison.OrdinalIgnoreCase))
                        SwitchArchive(MeetingArchive.Open(folder));
                    MeetingLibraries.Remember(library, Path.GetDirectoryName(folder));
                    RefreshHistory();
                    SetStatus("已打开旧会议，可生成纪要或重新转写。");
                });
            };
            Get<Button>("OpenMeeting").Click += delegate
            {
                Try(OpenMeeting);
            };
            Get<Button>("ShowFolder").Click += delegate
            {
                Try(ShowFolder);
            };
            Get<Button>("OpenDrafts").Click += delegate { Try(delegate {
                if (!Directory.Exists(archive.Drafts)) archive.SaveRawDraft();
                Process.Start(new ProcessStartInfo(archive.Drafts) {UseShellExecute=true});
            }); };
            Get<Button>("Glossary").Click += delegate { Try(EditTerms); };
            Get<Button>("Play").Click += delegate
            {
                Try(PlayTimeline);
            };
            Get<Button>("Pause").Click += delegate
            {
                player.Stop();
                UpdateControls();
            };
            Get<Button>("PlayTurn").Click += delegate
            {
                Try(PlayTurn);
            };
            Get<Button>("SaveEdit").Click += delegate
            {
                Try(SaveEdit);
            };
            Get<Button>("LocateEvidence").Click += delegate { Try(()=>Locate(evidence.SelectedItem as TranscriptLine)); };
            var find=Get<TextBox>("FindText");
            Get<Button>("FindTurn").Click += delegate { Try(()=>FindTurn(false)); };
            find.TextChanged+=delegate { Get<TextBlock>("FindHint").Visibility=find.Text.Length==0 ? Visibility.Visible : Visibility.Collapsed; };
            Window.PreviewKeyDown+=(sender,args)=>{
                if (Busy || lines.Count==0) return;
                if (args.Key==Key.F && Keyboard.Modifiers==ModifierKeys.Control)
                {
                    args.Handled=true;
                    Get<TabItem>("TranscriptTab").IsSelected=true;
                    Window.UpdateLayout();
                    find.Focus();
                    find.SelectAll();
                }
                else if ((find.IsKeyboardFocused && args.Key==Key.Enter) || args.Key==Key.F3)
                {
                    args.Handled=true;
                    Try(()=>FindTurn((Keyboard.Modifiers & ModifierKeys.Shift)!=0));
                }
                else if (find.IsKeyboardFocused && args.Key==Key.Escape)
                {
                    args.Handled=true;
                    find.Clear();
                }
            };
            Get<Button>("PlayEvidence").Click += delegate
            {
                Try(delegate
                {
                    ListenTo(evidence.SelectedItem as TranscriptLine);
                });
            };
            Get<Button>("Transcribe").Click += async delegate
            {
                await Transcribe();
            };
            Get<Button>("Summarize").Click += async delegate
            {
                await ProcessDraft(true);
            };
            Get<Button>("Proofread").Click += async delegate { await ProcessDraft(false); };
            Get<Button>("AudioMinutes").Click += async delegate { await SummarizeRecording(); };
            Get<Button>("CancelWork").Click += delegate
            {
                if (work != null)
                {
                    work.Cancel();
                }
            };
            Get<Button>("ProviderSettings").Click += delegate
            {
                meetingDesk.Try(delegate
                {
                    editSettings(meetingDesk.Window, "");
                });
            };
            playbackInput.DropDownOpened += delegate
            {
                RefreshInputs();
            };
            microphoneInput.DropDownOpened += delegate
            {
                RefreshInputs();
            };
            history.DropDownOpened += delegate
            {
                RefreshHistory();
            };
            Window.Closing += Closing;
            Window.Closed += delegate
            {
                settings.Changed -= meetingDesk.SettingsChanged;
                recordTimer.Stop();
                meetingDesk.closed = true;
                meetingDesk.player.Stop();
                if (meetingDesk.archive != null)
                {
                    meetingDesk.archive.Dispose();
                }
            };
            if (settings.Active.EffectiveKey.Length > 0)
                Get<ComboBox>("SpeechChoice").SelectedIndex = 1;
            SettingsChanged();
            Try(RefreshInputs);
            Try(RefreshHistory);
            UpdateControls();
        }

        private T Get<T>(string name) where T : FrameworkElement
        {
            return (T)Window.FindName(name);
        }

        private void SetStatus(string text)
        {
            Get<TextBlock>("MeetingStatus").Text = text;
        }

        private void Report(Action action)
        {
            if (Window.Dispatcher.HasShutdownStarted)
            {
                return;
            }
            Window.Dispatcher.BeginInvoke((Action)delegate
            {
                if (!closed && !closing)
                {
                    action();
                }
            });
        }

        private void ReportWork(CancellationToken token, Action action)
        {
            Report(delegate
            {
                if (work != null && work.Token == token && !token.IsCancellationRequested)
                {
                    action();
                }
            });
        }

        private void Try(Action action)
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                SetStatus(MeetingError.Describe(e));
            }
        }

        private void RefreshInputs()
        {
            List<AudioSource> source2 = CoreAudio.Sources();
            FillInputs(playbackInput, source2.Where((AudioSource source) => !source.Microphone));
            FillInputs(microphoneInput, source2.Where((AudioSource source) => source.Microphone));
        }

        private void FillInputs(ComboBox box, IEnumerable<AudioSource> available)
        {
            AudioSource old = box.SelectedItem as AudioSource;
            List<AudioSource> list = new List<AudioSource>();
            list.Add(off);
            List<AudioSource> list2 = list;
            list2.AddRange(available);
            box.ItemsSource = list2;
            if (old == null)
            {
                box.SelectedIndex = ((list2.Count > 1) ? 1 : 0);
                return;
            }
            box.SelectedItem = list2.FirstOrDefault((AudioSource source) => source.Name == old.Name && source.Id == old.Id) ?? off;
        }

        private void ManageMeetings()
        {
            if (Busy || closing) return;
            player.Stop();
            var list = new MeetingList(library, archive == null ? null : archive.Folder, folder => {
                if (archive != null && MeetingLibraries.Same(archive.Folder, folder)) SwitchArchive(null);
            });
            list.Window.Owner = Window;
            list.Window.ShowDialog();
            RefreshHistory();
            string next = list.Chosen ?? list.Active;
            if (next != null)
            {
                var entry = history.Items.Cast<MeetingEntry>().FirstOrDefault(x => MeetingLibraries.Same(x.Folder, next));
                if (entry != null)
                {
                    history.SelectedItem = entry;
                    OpenMeeting();
                }
            }
            if (archive == null) SetStatus("可录音、导入文件或从会议列表中打开一场会议。");
            UpdateControls();
        }

        private void RefreshHistory()
        {
            MeetingEntry chosen = history.SelectedItem as MeetingEntry;
            List<MeetingEntry> list = MeetingLibraries.List(library);
            history.ItemsSource = list;
            if (chosen != null)
            {
                history.SelectedItem = list.FirstOrDefault((MeetingEntry entry) => entry.Folder == chosen.Folder);
            }
            if (history.SelectedIndex < 0 && list.Count > 0)
            {
                history.SelectedIndex = 0;
            }
        }

        private void OpenMeeting()
        {
            MeetingEntry meetingEntry = history.SelectedItem as MeetingEntry;
            if (meetingEntry != null && !Busy && (archive == null || !(meetingEntry.Folder == archive.Folder)))
            {
                MeetingArchive meetingArchive = MeetingArchive.Open(meetingEntry.Folder);
                SwitchArchive(meetingArchive);
                SetStatus(meetingArchive.Manifest.Recovered ? "已恢复上次中断的录音。" : ("已打开「" + meetingArchive.Manifest.Title + "」。"));
            }
        }

        private void SwitchArchive(MeetingArchive next,bool isNew=false)
        {
            player.Stop();
            if (archive != null)
            {
                archive.Dispose();
            }
            archive = next;
            expandCapture = false;
            if (next!=null)
            {
                next.Knowledge=new MeetingKnowledge(next,settings);
                if (isNew && nextProject.Length>0)
                {
                    string id=nextProject;
                    nextName=nextProject="";
                    try { next.Knowledge.Bind(id); }
                    catch (Exception)
                    {
                        // Never block recording or fall back to a different project if the selected one disappeared.
                        next.Knowledge.Problem="本场预选项目无法关联，请在处理录音前重新选择资料。";
                    }
                }
            }
            RefreshLink();
            DisplayArchive();
        }

        private void DisplayArchive()
        {
            ShowRecordingTime(archive == null ? 0 : archive.Manifest.DurationMs);
            string text = ((archive == null) ? "先录音或打开一场会议" : archive.Manifest.Title);
            if (archive != null && archive.Manifest.Finalized)
            {
                text = text + "   " + MeetingFiles.Time(archive.Manifest.DurationMs);
            }
            Get<TextBox>("FindText").Clear();
            Get<TextBlock>("TranscriptTitle").Text = text;
            timeline.Maximum = ((archive == null) ? 0 : archive.Manifest.DurationMs);
            timeline.Value = 0.0;
            reviewTrack.ItemsSource = ((archive != null && archive.Manifest.Finalized) ? archive.Manifest.Tracks.Where((MeetingTrack track) => archive.Parts(track.Id).Count != 0).ToList() : null);
            if (reviewTrack.Items.Count > 0)
            {
                reviewTrack.SelectedIndex = 0;
            }
            ShowTranscript(null);
        }
        private void ShowRecordingTime(long ms)
        {
            Get<TextBlock>("RecordTime").Text = MeetingFiles.Time(ms);
        }

        internal async Task ImportAudio(string path)
        {
            if (Busy || closing) return;
            bool imported = false;
            string title = Get<TextBox>("MeetingTitle").Text.Trim();
            if (title.Length == 0) title = Path.GetFileNameWithoutExtension(path);
            await RunWork(async token => {
                var added = await MeetingImport.RunAsync(MeetingLibraries.ForWriting(library), title, path, worker,
                    (msg, progress) => ReportWork(token, () => { SetStatus(msg); Get<ProgressBar>("Progress").Value = progress; }), token);
                SwitchArchive(added,true);
                RefreshHistory();
                imported = true;
                SetStatus("录音已导入，可回听和转写。");
            }, "正在导入录音…");
            if (imported && !closing && !closed) await AfterRecording();
        }

        private async Task AfterRecording()
        {
            if (Get<ComboBox>("SpeechChoice").SelectedIndex == 0) { await Transcribe(); return; }
            Get<TabControl>("MeetingTabs").SelectedItem = Get<TabItem>("MinutesTab");
            SetStatus("录音已保存。点「从录音生成纪要」时，会把原声发给 " + ProviderName + "。");
        }

        private List<RecordingTrack> RecordingInputs()
        {
            List<RecordingTrack> list = new List<RecordingTrack>();
            AudioSource audioSource = playbackInput.SelectedItem as AudioSource;
            AudioSource audioSource2 = microphoneInput.SelectedItem as AudioSource;
            if (audioSource != null && audioSource != off)
            {
                list.Add(new RecordingTrack
                {
                    Source = audioSource,
                    Track = new MeetingTrack
                    {
                        Id = "play",
                        Label = "电脑播放声"
                    }
                });
            }
            if (audioSource2 != null && audioSource2 != off)
            {
                list.Add(new RecordingTrack
                {
                    Source = audioSource2,
                    Track = new MeetingTrack
                    {
                        Id = "mic",
                        Label = "麦克风",
                        Personal = (list.Count > 0 && Get<CheckBox>("Personal").IsChecked == true)
                    }
                });
            }
            return list;
        }

        private async void RecordClick(object sender, RoutedEventArgs e)
        {
            if (recording != null)
            {
                recording.Stop();
                ShowRecordingTime(recording.ElapsedMs);
                Get<Button>("Record").IsEnabled = false;
                SetStatus("正在保存录音…");
            }
            else
            {
                if (Busy)
                {
                    return;
                }
                try
                {
                    List<RecordingTrack> inputs = RecordingInputs();
                    if (inputs.Count == 0)
                    {
                        throw new MeetingError("请选择至少一个录音音源。");
                    }
                    string title = Get<TextBox>("MeetingTitle").Text.Trim();
                    if (title.Length == 0)
                    {
                        title = "会议 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                    }
                    SwitchArchive(MeetingArchive.Create(MeetingLibraries.ForWriting(library), title, inputs.Select((RecordingTrack input) => input.Track)),true);
                    MeetingRecorder current = (recording = new MeetingRecorder(archive, inputs, delegate(string text)
                    {
                        Report(delegate
                        {
                            if (recording != null)
                            {
                                SetStatus(text);
                            }
                        });
                    }, capture));
                    SetStatus("正在打开音频设备…");
                    ShowRecordingTime(0);
                    recordTimer.Start();
                    UpdateControls();
                    await current.Completion;
                    recordTimer.Stop();
                    ShowRecordingTime(current.ElapsedMs);
                    recording = null;
                    if (!closing)
                    {
                        DisplayArchive();
                        RefreshHistory();
                        IEnumerable<MeetingTrack> errors = archive.Manifest.Tracks.Where((MeetingTrack track) => !string.IsNullOrWhiteSpace(track.Error));
                        SetStatus(string.Join(" · ", errors.Select((MeetingTrack track) => track.Label + " " + track.Error).DefaultIfEmpty("录音已保存。")));
                        if (archive.HasAudio)
                        {
                            await AfterRecording();
                        }
                    }
                }
                catch (Exception e2)
                {
                    SetStatus(MeetingError.Describe(e2));
                }
                finally
                {
                    recordTimer.Stop();
                    recording = null;
                    UpdateControls();
                    FinishClose();
                }
            }
        }

        private async Task Transcribe()
        {
            if (Busy || closing || archive == null || !archive.HasAudio)
            {
                return;
            }
            bool useCloud = Get<ComboBox>("SpeechChoice").SelectedIndex == 1;
            var profile = useCloud ? CloudProfile() : settings.Active;
            if (profile == null) return;
            await RunWork(async delegate(CancellationToken token)
            {
                Action<string,double> progress = delegate(string message, double amount)
                {
                    ReportWork(token, delegate
                    {
                        SetStatus(message);
                        Get<ProgressBar>("Progress").Value = amount;
                    });
                };
                var result = useCloud ? await cloud(archive, profile, progress, token) : await transcribe(archive, progress, token);
                token.ThrowIfCancellationRequested();
                archive.ReplaceTranscript(result);
                ShowTranscript(null);
                if (useCloud && archive.Knowledge.Linked)
                    await ProofStage(profile,token,true);
                IEnumerable<string> stopped = from track in archive.Manifest.Tracks
                    where !string.IsNullOrWhiteSpace(track.Error)
                    select track.Label;
                SetStatus("逐字稿已保存。 " + string.Join("、", stopped.Select((string label) => label + "采集中断")));
            }, useCloud ? "正在准备 " + profile.Service + " 云端转写…" : "正在准备本地转写…");
        }

        private void ShowTranscript(string selectedId)
        {
            MeetingTranscript meetingTranscript = ((archive == null) ? null : archive.Transcript);
            lines = new List<TranscriptLine>();
            string stage = "";
            if (meetingTranscript != null)
            {
                var pending = meetingTranscript.PendingTerms().ToLookup(f => f.Id, f => f.Heard);
                var proof = meetingTranscript.Proof;
                stage = proof == null ? "已有逐字稿 · 待校对专业用词" :
                    (proof.ManualOnly ? "" : proof.Provider + " 已校对 " + proof.Findings.Count(f => f.Applied && !f.Manual && !f.FromBank) + " 处 · ")
                    + (proof.Findings.Any(f=>f.FromBank) ? "沿用术语 " + proof.Findings.Count(f=>f.FromBank) + " 处 · " : "")
                    + (proof.Findings.Any(f=>f.Manual) ? "人工指定 " + proof.Findings.Count(f=>f.Manual) + " 处 · " : "")
                    + pending.Sum(g => g.Count()) + " 处待回听";
                Dictionary<string, string> speakers = meetingTranscript.Speakers.ToDictionary((MeetingSpeaker speaker) => speaker.Id, (MeetingSpeaker speaker) => speaker.Label);
                lines = meetingTranscript.Turns.Select((MeetingTurn turn) => new TranscriptLine
                {
                    Turn = turn,
                    Speaker = speakers[turn.Speaker],
                    Pending = String.Join("、", pending[turn.Id].Distinct())
                }).ToList();
            }
            Get<DockPanel>("FindPanel").Visibility=lines.Count>0 ? Visibility.Visible : Visibility.Collapsed;
            Get<TextBlock>("ProofStatus").Text = stage;
            turns.ItemsSource = lines;
            turns.SelectedItem = lines.FirstOrDefault((TranscriptLine line) => line.Turn.Id == selectedId);
            if (turns.SelectedItem != null)
            {
                turns.ScrollIntoView(turns.SelectedItem);
            }
            ShowMinutes();
            UpdateControls();
        }

        private void FindTurn(bool backwards)
        {
            var field=Get<TextBox>("FindText");
            string key=field.Text.Trim();
            if (key.Length==0) { field.Focus(); SetStatus("请输入发言人、原始识别或校对稿中的文字。"); return; }
            Func<string,bool> contains=value=>(value ?? "").IndexOf(key,StringComparison.OrdinalIgnoreCase)>=0;
            var hits=Enumerable.Range(0,lines.Count).Where(i=>contains(lines[i].Text) ||
                contains(lines[i].Turn.RawText) || contains(lines[i].Speaker)).ToList();
            if (hits.Count==0) { SetStatus("没有找到匹配的发言。按 Esc 可清空查找。"); return; }
            int current=turns.SelectedIndex;
            int index=backwards ? hits.FindLastIndex(i=>i<current) : hits.FindIndex(i=>i>current);
            if (index<0) index=backwards ? hits.Count-1 : 0;
            var hit=lines[hits[index]];
            if (Locate(hit)) SetStatus("匹配发言 "+(index+1)+" / "+hits.Count+"   ·   "+hit.Turn.TimeLabel+
                (contains(hit.Text) ? "" : contains(hit.Speaker) ? "   ·   发言人" : "   ·   匹配到原始识别，校对稿已修改。"));
        }

        private bool Locate(TranscriptLine target)
        {
            if (target==null || Busy || !lines.Contains(target)) return false;
            Get<TabItem>("TranscriptTab").IsSelected=true;
            var current=turns.SelectedItem as TranscriptLine;
            var speaker=speakerChoice.SelectedItem as MeetingSpeaker;
            if (current!=null && current!=target &&
                (Get<TextBox>("TurnText").Text!=current.Text || speaker==null || speaker.Id!=current.Turn.Speaker ||
                 Get<TextBox>("SpeakerName").Text!=speaker.Name || Get<TextBox>("SpeakerRole").Text!=(speaker.Role ?? "")))
            {
                SetStatus("当前发言有未保存的修改。请先保存校对，再定位其他发言。");
                return false;
            }
            turns.SelectedItem=target;
            turns.ScrollIntoView(target);
            SetStatus("已定位到 "+target.Turn.TimeLabel+" 的发言。切回「会后纪要」可继续核对。");
            return true;
        }

        private void SelectTurn()
        {
            TranscriptLine selected = turns.SelectedItem as TranscriptLine;
            Get<TextBox>("TurnText").Text = ((selected == null) ? "" : selected.Text);
            speakerChoice.ItemsSource = ((selected == null) ? null : archive.Transcript.Speakers.Concat(new MeetingSpeaker[1] { addSpeaker }).ToList());
            speakerChoice.SelectedItem = ((selected == null) ? null : archive.Transcript.Speakers.First((MeetingSpeaker item) => item.Id == selected.Turn.Speaker));
            UpdateControls();
        }

        private void SelectSpeaker()
        {
            MeetingSpeaker meetingSpeaker = speakerChoice.SelectedItem as MeetingSpeaker;
            Get<TextBox>("SpeakerName").Text = ((meetingSpeaker == null || meetingSpeaker == addSpeaker) ? "" : meetingSpeaker.Name);
            Get<TextBox>("SpeakerRole").Text = ((meetingSpeaker == null || meetingSpeaker == addSpeaker) ? "" : meetingSpeaker.Role);
        }

        private void EditTerms()
        {
            if (Busy || closing || archive == null) return;
            archive.Knowledge.Refresh();
            if (archive.Transcript == null)
            {
                TermSheet.OpenReferences(archive);
                SetStatus("参考词每行一个，仅供 AI 参考。生成逐字稿后可在「术语对照」中指定具体改法。");
                return;
            }
            player.Stop();
            var before = archive.Transcript;
            var selected = turns.SelectedItem as TranscriptLine;
            var sheet = new TermSheet(archive, minutes.Terminology, settings, editSettings);
            sheet.Window.Owner = Window;
            sheet.Window.ShowDialog();
            if (archive.Transcript != before)
            {
                ShowTranscript(selected == null ? null : selected.Turn.Id);
                SetStatus("已按所选位置更新校对稿，原始逐字稿已保留。需要新纪要时点「从逐字稿生成」。");
            }
        }

        private void SaveEdit()
        {
            TranscriptLine transcriptLine = turns.SelectedItem as TranscriptLine;
            MeetingSpeaker meetingSpeaker = speakerChoice.SelectedItem as MeetingSpeaker;
            if (Busy || transcriptLine == null || meetingSpeaker == null)
            {
                return;
            }
            string text = Get<TextBox>("TurnText").Text.Trim();
            string text2 = Get<TextBox>("SpeakerName").Text.Trim();
            string text3 = Get<TextBox>("SpeakerRole").Text.Trim();
            if (text.Length == 0 || text2.Length == 0)
            {
                throw new MeetingError("请填写原话和发言人名称。");
            }
            MeetingTranscript transcript = archive.Transcript;
            MeetingTurn original = transcriptLine.Turn;
            bool flag = meetingSpeaker == addSpeaker;
            bool sameSpeaker = !flag && meetingSpeaker.Id == original.Speaker && meetingSpeaker.Name == text2 && (meetingSpeaker.Role ?? "") == text3;
            bool confirmsText = original.Text != text || (sameSpeaker && !String.IsNullOrEmpty(transcriptLine.Pending));
            if (sameSpeaker && !confirmsText)
            {
                SetStatus("这句和发言人已保存。");
                return;
            }
            MeetingSpeaker person = new MeetingSpeaker
            {
                Id = (flag ? ("edit:" + Guid.NewGuid().ToString("N")) : meetingSpeaker.Id),
                Name = text2,
                Role = text3
            };
            MeetingTurn updated = original.Copy();
            updated.Speaker = person.Id;
            updated.Text = text;
            if (confirmsText) updated.ManuallyConfirmed = true;
            List<MeetingSpeaker> list = transcript.Speakers.Select((MeetingSpeaker item) => (!(item.Id == person.Id)) ? item : person).ToList();
            if (flag)
            {
                list.Add(person);
            }
            archive.SaveTranscript(new MeetingTranscript
            {
                Revision = transcript.Revision + 1,
                Engine = transcript.Engine,
                Proof = transcript.Proof,
                LegacySource = transcript.LegacySource,
                Speakers = list,
                Turns = transcript.Turns.Select((MeetingTurn turn) => (turn != original) ? turn : updated).ToList()
            });
            ShowTranscript(updated.Id);
            SetStatus("已保存校对。");
        }

        private void SettingsChanged()
        {
            Get<TextBlock>("Provider").Text = ProviderName;
            Get<TextBlock>("Provider").ToolTip = "会议整理模型 · "+settings.Active.MeetingModel;
            Get<ComboBoxItem>("CloudSpeech").Content = ProviderName + " 原声 · 连续长段";
            Get<Button>("AudioMinutes").ToolTip = "使用 " + ProviderName + " 分段听写原声，再校对和整理纪要。可复用相同服务已完成的转写。";
            Get<Button>("Summarize").ToolTip="使用 "+settings.Active.MeetingModel+" 处理当前逐字稿，按需带上匹配词和关联项目片段。不会重新上传录音。";
            Get<Button>("Proofread").ToolTip = "使用 " + ProviderName + " 校对。复核时附上本场上版对应段落，保留已应用的术语和人工确认的发言。";
            Try(ShowMinutes);
        }

        private void ShowMinutes()
        {
            TextBlock textBlock = Get<TextBlock>("MinutesInfo");
            MeetingTranscript meetingTranscript = ((archive == null) ? null : archive.Transcript);
            minuteItems.ItemsSource = null;
            SelectEvidence();
            if (meetingTranscript == null)
            {
                textBlock.Text = archive != null
                    ? ProviderName + " 先听写录音，再校对专业用词，最后生成纪要。"
                    : "先生成逐字稿";
                return;
            }
            MeetingMinutes meetingMinutes = MeetingMinutes.Load(archive, ProviderName);
            if (meetingMinutes == null)
            {
                textBlock.Text = "生成纪要时，" + ProviderName + " 会使用本场校对逐字稿。";
                return;
            }
            Dictionary<string, TranscriptLine> byId = lines.ToDictionary((TranscriptLine line) => line.Turn.Id, StringComparer.Ordinal);
            if (meetingMinutes.TranscriptRevision != meetingTranscript.Revision)
            {
                textBlock.Text = "已有纪要来自较早的逐字稿。重新生成后，即可按当前逐字稿回听出处。";
                return;
            }
            var items = meetingMinutes.FormatVersion >= MeetingMinutes.TopicFormat
                ? meetingMinutes.Sections().SelectMany(group => group.GroupBy(i => i.Subsection ?? "").SelectMany(sub => sub))
                : meetingMinutes.Items;
            minuteItems.ItemsSource = items.Select((MinuteItem item) => new MinutesLine
            {
                Item = item,
                Evidence = (from id in item.Sources
                    where byId.ContainsKey(id)
                    select byId[id]).ToList()
            }).ToList();
            if (minuteItems.Items.Count>0) minuteItems.SelectedIndex=0;
            textBlock.Text = (meetingMinutes.FromReviewedDraft ? "校对稿 v" + meetingMinutes.TranscriptRevision : "旧版纪要")
                + " · " + meetingMinutes.Model + " · " + minuteItems.Items.Count + " 条";
            if (!String.IsNullOrWhiteSpace(meetingMinutes.Title))
                textBlock.Text = meetingMinutes.Title + "　" + textBlock.Text + Environment.NewLine + meetingMinutes.Overview;
            if (!String.IsNullOrEmpty(meetingMinutes.ProjectName)) textBlock.Text+="　资料项目 "+meetingMinutes.ProjectName;
            if (meetingMinutes.SkippedNotes>0) textBlock.Text+="　已略过 "+meetingMinutes.SkippedNotes+" 条未通过核对的资料引用";
            if (archive.Knowledge!=null && (meetingMinutes.KnowledgeStamp ?? "")!=archive.Knowledge.Stamp)
                textBlock.Text+="　资料或用词已变化，下方为上次生成的版本";
        }

        private void SelectEvidence()
        {
            MinutesLine minutesLine = minuteItems.SelectedItem as MinutesLine;
            evidence.ItemsSource = ((minutesLine == null) ? null : minutesLine.Evidence);
            if (evidence.Items.Count > 0)
            {
                evidence.SelectedIndex = 0;
            }
            UpdateControls();
        }

        private ApiProfile CloudProfile()
        {
            if (settings.Active.EffectiveKey.Length > 0) return settings.Active;
            if (editSettings(Window, "填写 " + ProviderName + " 密钥即可使用云端转写。") && settings.Active.EffectiveKey.Length > 0)
                return settings.Active;
            SetStatus("录音已保存在本机。配置 " + ProviderName + " 后即可转写。");
            return null;
        }

        private async Task SummarizeRecording()
        {
            if (Busy || closing || archive == null || !archive.HasAudio) return;
            var profile = CloudProfile();
            if (profile == null) return;
            await RunWork(async token => {
                if (archive.Transcript == null || archive.Transcript.Engine != CloudMeetingTranscriber.EngineName(profile.Service))
                {
                    var fresh = await cloud(archive, profile, (message, amount) =>
                        ReportWork(token, () => { SetStatus("1/3  " + message); Get<ProgressBar>("Progress").Value = amount; }), token);
                    token.ThrowIfCancellationRequested();
                    archive.ReplaceTranscript(fresh);
                    ShowTranscript(null);
                }
                await WriteMinutes(profile, token, true);
            }, "1/3  正在准备原声逐字稿…");
        }

        private async Task ProofStage(ApiProfile profile, CancellationToken token, bool selectedReviewer, bool recheck = false)
        {
            await minutes.Terminology.EnsureAsync(archive, profile, msg => ReportWork(token, () => SetStatus("2/3  " + msg)), token, selectedReviewer, recheck);
            token.ThrowIfCancellationRequested();
            ShowTranscript(null);
        }

        private async Task WriteMinutes(ApiProfile profile, CancellationToken token, bool selectedReviewer = false)
        {
            await ProofStage(profile, token, selectedReviewer);
            var result = await minutes.GenerateReviewedAsync(archive, profile, msg => ReportWork(token, () => SetStatus("3/3  " + msg)), token);
            token.ThrowIfCancellationRequested();
            result.Save(archive);
            ShowMinutes();
            SetStatus("原始逐字稿、校对逐字稿和 " + result.Provider + " 纪要已保存。点击「打开稿件」查看。");
        }

        private async Task ProcessDraft(bool includeMinutes)
        {
            if (Busy || closing || archive == null || archive.Transcript == null || (settings.Active.EffectiveKey.Length == 0 && !editSettings(Window, "填写 API 密钥即可校对逐字稿和生成纪要。")))
            {
                return;
            }
            var connection = settings.Active;
            if (connection.EffectiveKey.Length == 0)
            {
                SetStatus("请填写 " + ProviderName + " 的 API 密钥。");
                return;
            }
            await RunWork(async token => {
                if (includeMinutes) await WriteMinutes(connection, token);
                else
                {
                    await ProofStage(connection, token, true, true);
                    SetStatus("校对逐字稿已保存，可以回听标注的词，也可以生成纪要。");
                }
            }, "正在准备校对逐字稿…");
        }

        private async Task RunWork(Func<CancellationToken, Task> run, string initial)
        {
            CancellationTokenSource current = (work = new CancellationTokenSource());
            ProgressBar progress = Get<ProgressBar>("Progress");
            progress.Value = 0.0;
            SetStatus(initial);
            UpdateControls();
            try
            {
                try
                {
                    if (archive!=null) archive.Knowledge.Refresh();
                    await run(current.Token);
                    if (archive!=null && archive.Knowledge.IndexWarning!="") SetStatus(archive.Knowledge.IndexWarning);
                }
                catch (OperationCanceledException)
                {
                    SetStatus("处理已取消，可稍后重试。");
                }
                catch (Exception e)
                {
                    SetStatus(MeetingError.Describe(e));
                }
            }
            finally
            {
                work = null;
                current.Dispose();
                RefreshLink();
                UpdateControls();
                FinishClose();
            }
        }

        private void PlayTimeline()
        {
            MeetingTrack meetingTrack = reviewTrack.SelectedItem as MeetingTrack;
            if (meetingTrack != null && archive != null)
            {
                List<MeetingAudioPart> list = archive.Parts(meetingTrack.Id);
                double num = timeline.Value;
                if (list.Count > 0 && num >= list[list.Count - 1].EndMs)
                {
                    num = 0.0;
                }
                player.Play(list, num, double.MaxValue);
                UpdateControls();
            }
        }

        private void PlayTurn()
        {
            ListenTo(turns.SelectedItem as TranscriptLine);
        }

        private void ListenTo(TranscriptLine line)
        {
            if (line != null && archive != null)
            {
                reviewTrack.SelectedItem = archive.Manifest.Tracks.First((MeetingTrack track) => track.Id == line.Turn.Track);
                timeline.Value = line.Turn.StartMs;
                player.Play(archive.Parts(line.Turn.Track), line.Turn.StartMs, line.Turn.EndMs);
                UpdateControls();
            }
        }

        private void ShowFolder()
        {
            if (archive != null)
            {
                ProcessStartInfo processStartInfo = new ProcessStartInfo(archive.Folder);
                processStartInfo.UseShellExecute = true;
                Process.Start(processStartInfo);
            }
        }

        // Keep stop and elapsed time in reach, even when reviewing a previous meeting on a small screen.
        private void FitCapturePanel()
        {
            bool compact = Window.ActualHeight > 0 && Window.ActualHeight < 740 &&
                recording == null && archive != null && archive.Transcript != null;
            var toggle = Get<Button>("CaptureToggle");
            toggle.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
            toggle.Content = expandCapture ? "收起设置" : "录音与导入";
            history.Width = compact && Window.ActualWidth < 850 ? 144 : 208;
            Get<Border>("CapturePanel").Visibility = compact && !expandCapture ? Visibility.Collapsed : Visibility.Visible;
        }

        private void UpdateControls()
        {
            FitCapturePanel();
            bool flag = !Busy && !closing;
            bool flag2 = archive != null && archive.Manifest.Finalized && reviewTrack.Items.Count > 0;
            bool flag3 = archive != null && archive.Transcript != null;
            bool flag4 = playbackInput.SelectedItem != null && playbackInput.SelectedItem != off;
            bool flag5 = microphoneInput.SelectedItem != null && microphoneInput.SelectedItem != off;
            Button button = Get<Button>("Record");
            button.Content = ((recording == null) ? "开始录音" : "结束录音");
            button.IsEnabled = !closing && (recording != null || (flag && (flag4 || flag5)));
            Get<TextBox>("MeetingTitle").IsEnabled = flag;
            ComboBox comboBox = playbackInput;
            ComboBox comboBox2 = microphoneInput;
            bool flag7 = (history.IsEnabled = flag);
            bool isEnabled = (comboBox2.IsEnabled = flag7);
            comboBox.IsEnabled = isEnabled;
            Get<CheckBox>("Personal").IsEnabled = flag && flag4 && flag5;
            Get<Button>("OpenMeeting").IsEnabled = flag && history.SelectedItem != null;
            Get<Button>("MeetingList").IsEnabled = flag;
            Get<Button>("LinkProject").IsEnabled = Get<Button>("MeetingBank").IsEnabled = flag;
            Get<Button>("Transcribe").IsEnabled = flag && flag2;
            Get<Button>("Transcribe").Content = flag3 ? "重新转写" : "生成逐字稿";
            Get<Button>("Transcribe").ToolTip = flag3 ? "重新转写前备份原有逐字稿和纪要。" : "按所选方式转写，原稿保存在本场稿件目录。";
            Get<Button>("ImportAudio").IsEnabled = Get<Button>("BrowseMeeting").IsEnabled = flag;
            Get<ComboBox>("SpeechChoice").IsEnabled = flag || (recording != null && !closing);
            Get<Button>("Play").IsEnabled = flag2 && reviewTrack.SelectedItem != null;
            Get<Button>("Pause").IsEnabled = player.Playing;
            Slider slider = timeline;
            bool isEnabled2 = (reviewTrack.IsEnabled = flag2);
            slider.IsEnabled = isEnabled2;
            Get<Button>("ShowFolder").IsEnabled = archive != null;
            Get<Button>("OpenDrafts").IsEnabled = flag3 && (flag || Directory.Exists(archive.Drafts));
            var glossary = Get<Button>("Glossary");
            glossary.IsEnabled = flag && archive != null;
            glossary.Content = flag3 ? "术语对照…" : "术语参考…";
            glossary.ToolTip = flag3 ? "右栏已填入推荐词。可逐词修改，保存后更新勾选的位置。" : "可先提供参考词。生成逐字稿后，这里会变为术语对照表。";
            Get<Button>("Proofread").IsEnabled = flag && flag3;
            Get<Grid>("EditPanel").IsEnabled = flag && turns.SelectedItem != null;
            Get<Button>("ProviderSettings").IsEnabled = flag;
            Get<Button>("Summarize").IsEnabled = flag && flag3;
            Get<Button>("AudioMinutes").IsEnabled = flag && flag2;
            var source=evidence.SelectedItem as TranscriptLine;
            Get<Button>("PlayEvidence").IsEnabled = flag2 && source!=null && archive.Parts(source.Turn.Track).Count>0;
            Get<Button>("LocateEvidence").IsEnabled = flag && source!=null;
            Get<DockPanel>("FindPanel").IsEnabled = flag;
            var selectedLine=turns.SelectedItem as TranscriptLine;
            Get<Button>("PlayTurn").IsEnabled=flag2 && selectedLine!=null && archive.Parts(selectedLine.Turn.Track).Count>0;
            Button button2 = Get<Button>("CancelWork");
            Visibility visibility2 = (Get<ProgressBar>("Progress").Visibility = ((work == null) ? Visibility.Collapsed : Visibility.Visible));
            button2.Visibility = visibility2;
        }

        private void Closing(object sender, CancelEventArgs e)
        {
            if (!Busy)
            {
                return;
            }
            e.Cancel = true;
            if (!closing)
            {
                closing = true;
                if (recording != null)
                {
                    recording.Stop();
                }
                if (work != null)
                {
                    work.Cancel();
                }
                SetStatus("正在保存会议并关闭…");
                UpdateControls();
            }
        }

        private void FinishClose()
        {
            if (closing && !Busy && !closed)
            {
                Window.Close();
            }
        }
    }
}
