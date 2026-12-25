using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace Huiyi
{
    internal enum LiveRole { Other, Self, Unassigned }

    // Device IDs and display choices only. No audio, credentials or transcript in this file.
    internal sealed class LiveChoice
    {
        public bool Enabled { get; set; }
        public bool Microphone { get; set; }
        public string DeviceId { get; set; }
        public LiveRole Role { get; set; }
        public bool Translate { get; set; }
        public bool? ExtractQuestions { get; set; }
        public bool? IncludeContext { get; set; }
        internal bool Ask { get { return ExtractQuestions ?? Role != LiveRole.Self; } }
        internal bool Context { get { return IncludeContext ?? true; } }
        internal string Label { get { return Role == LiveRole.Self ? "我方" : Role == LiveRole.Other ? "对方" : "未分角色"; } }
        internal string Kind { get { return Microphone ? "麦克风" : "电脑播放"; } }

        internal AudioSource Find(IEnumerable<AudioSource> list)
        {
            return list.FirstOrDefault(d => Microphone == d.Microphone && d.Id == DeviceId);
        }
    }

    internal sealed class LiveSettings
    {
        public LiveChoice[] Inputs { get; set; }
        public int PauseMilliseconds { get; set; }
        public LiveSettings() { PauseMilliseconds = SpeechGate.PauseMilliseconds; }
        private static readonly int[] Pauses = { 1500, SpeechGate.PauseMilliseconds, 3000 };

        internal static LiveSettings Default()
        {
            return new LiveSettings { Inputs = new[] {
                new LiveChoice { Enabled = true, Role = LiveRole.Other, Translate = true },
                new LiveChoice { Microphone = true, Role = LiveRole.Self }
            } };
        }

        internal static LiveSettings Load(string path, out string notice)
        {
            notice = "";
            if (!File.Exists(path)) return Default();
            try
            {
                var saved = MeetingFiles.Read<LiveSettings>(path);
                if (saved != null && saved.Inputs != null && saved.Inputs.Length == 2 &&
                    saved.Inputs.All(x => x != null && Enum.IsDefined(typeof(LiveRole), x.Role)) &&
                    saved.Inputs.Any(x => x.Enabled))
                {
                    if (!Pauses.Contains(saved.PauseMilliseconds)) saved.PauseMilliseconds = SpeechGate.PauseMilliseconds;
                    return saved;
                }
            }
            catch (Exception) { }
            notice = "会议配置读取失败，已恢复为仅听电脑播放声。";
            return Default();
        }

        internal void Save(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            MeetingFiles.WriteText(path, MeetingFiles.Encode(this));
        }

        // Pin the default for this run. A reconnection must never silently move to a new microphone.
        internal List<LiveFeed> Resolve(List<AudioSource> devices)
        {
            var feeds = new List<LiveFeed>();
            for (int i = 0; i < Inputs.Length; i++)
            {
                var choice = Inputs[i];
                if (!choice.Enabled) continue;
                AudioSource d = choice.Find(devices);
                if (d == null) throw new MeetingError("音源 " + (i + 1) + " 的设备不可用，请在会议配置中重新选择。");
                string id = d.Id ?? d.DefaultId;
                if (feeds.Any(x => x.Source.Microphone == d.Microphone && (id == null || x.Source.Id == null || x.Source.Id == id)))
                    throw new MeetingError("请选择两个不同的设备，默认设备也可能与指定设备重复。");
                var source = new AudioSource { Id = id, Name = d.Name, Microphone = d.Microphone };
                feeds.Add(new LiveFeed(i, choice, source) { PauseMilliseconds = PauseMilliseconds });
            }
            if (feeds.Count == 0) throw new MeetingError("请至少启用一路音源。");
            if (feeds.Count == 2) feeds[1].Timeline = feeds[0].Timeline;
            if (feeds.Count == 2 && feeds[0].Source.Microphone != feeds[1].Source.Microphone)
                feeds[0].Echo = feeds[1].Echo = new PlaybackReference();
            return feeds;
        }

        internal static LiveSettings Edit(Window owner, LiveSettings original, string path, Func<List<AudioSource>> enumerate)
        {
            var dialog = Assets.Read<Window>("LiveSettings.xaml");
            dialog.Owner = owner; dialog.Icon = owner.Icon;
            dialog.MaxHeight = SystemParameters.WorkArea.Height - 12;
            dialog.MaxWidth = SystemParameters.WorkArea.Width - 12;
            var error = (TextBlock)dialog.FindName("Problem");
            var pause = (ComboBox)dialog.FindName("Pause");
            pause.ItemsSource = new[] { "1.5 秒 · 快速", "2.2 秒 · 适中", "3.0 秒 · 多等一会儿" };
            pause.SelectedIndex = Array.IndexOf(Pauses, original.PauseMilliseconds);
            var enabled = new CheckBox[2];
            var devices = new ComboBox[2];
            var roles = new ComboBox[2];
            var translated = new CheckBox[2];
            var questions = new CheckBox[2];
            var contexts = new CheckBox[2];
            for (int i = 0; i < 2; i++)
            {
                enabled[i] = (CheckBox)dialog.FindName("Enabled" + i);
                devices[i] = (ComboBox)dialog.FindName("Device" + i);
                roles[i] = (ComboBox)dialog.FindName("Role" + i);
                roles[i].ItemsSource = new[] { "对方", "我方", "不区分角色" };
                translated[i] = (CheckBox)dialog.FindName("Translated" + i);
                questions[i] = (CheckBox)dialog.FindName("Questions" + i);
                contexts[i] = (CheckBox)dialog.FindName("Context" + i);
                int lane = i;
                roles[i].SelectionChanged += delegate {
                    questions[lane].IsChecked = roles[lane].SelectedIndex != (int)LiveRole.Self;
                };
            }
            Action<LiveSettings> show = preset => {
                var available = enumerate();
                for (int i = 0; i < 2; i++)
                {
                    var choice = preset.Inputs[i];
                    var device = choice.Find(available);
                    var list = new List<AudioSource>(available);
                    if (device == null)
                    {
                        device = new AudioSource { Id = choice.DeviceId, Microphone = choice.Microphone, Name = choice.Kind + " · 设备已断开，请重选" };
                        list.Add(device);
                    }
                    devices[i].ItemsSource = list;
                    devices[i].SelectedItem = device;
                    enabled[i].IsChecked = choice.Enabled;
                    roles[i].SelectedIndex = (int)choice.Role;
                    translated[i].IsChecked = choice.Translate;
                    questions[i].IsChecked = choice.Ask;
                    contexts[i].IsChecked = choice.Context;
                }
                error.Text = "";
            };
            Func<LiveSettings> read = () => {
                var draft = Default();
                draft.PauseMilliseconds = Pauses[pause.SelectedIndex];
                for (int i = 0; i < 2; i++)
                {
                    var device = (AudioSource)devices[i].SelectedItem;
                    draft.Inputs[i] = new LiveChoice { Enabled = enabled[i].IsChecked == true,
                        DeviceId = device.Id, Microphone = device.Microphone, Role = (LiveRole)roles[i].SelectedIndex,
                        Translate = translated[i].IsChecked == true,
                        ExtractQuestions = questions[i].IsChecked == true, IncludeContext = contexts[i].IsChecked == true };
                }
                return draft;
            };
            ((Button)dialog.FindName("Playback")).Click += delegate { show(Default()); };
            ((Button)dialog.FindName("Dual")).Click += delegate {
                var both = Default(); both.Inputs[1].Enabled = true; show(both);
            };
            ((Button)dialog.FindName("Room")).Click += delegate {
                var room = Default();
                room.Inputs[0].Enabled = false;
                room.Inputs[1].Enabled = room.Inputs[1].Translate = true;
                room.Inputs[1].Role = LiveRole.Unassigned;
                show(room);
            };
            ((Button)dialog.FindName("Refresh")).Click += delegate { show(read()); };
            LiveSettings result = null;
            ((Button)dialog.FindName("Save")).Click += delegate {
                try
                {
                    var draft = read();
                    draft.Resolve(enumerate());
                    draft.Save(path);
                    result = draft;
                    dialog.DialogResult = true;
                }
                catch (MeetingError ex) { error.Text = ex.Message; }
                catch (Exception) { error.Text = "无法保存会议配置，请检查本机应用数据目录的写入权限。"; }
            };
            show(original);
            dialog.ShowDialog();
            return result;
        }
    }
}
