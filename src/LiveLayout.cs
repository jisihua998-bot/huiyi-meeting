using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Huiyi
{
    internal sealed partial class MainDesk
    {
        private LiveSettings configuration;
        private Func<List<AudioSource>> listDevices;
        private Button[] tabs;
        private Border[] cards;
        private int wideMask = 7, mediumMask = 5, compactIndex, shownMask;
        private CaptionRow pinned;
        private int historyCount;

        private void InitializeLive(Func<List<AudioSource>> enumerate)
        {
            listDevices = enumerate;
            string notice;
            configuration = LiveSettings.Load(settings.LivePath, out notice);
            listenNotice.Text = notice;
            tabs = new[] { Get<Button>("WriteTab"), Get<Button>("AnswerTab"), Get<Button>("ListenTab") };
            cards = new[] { Get<Border>("WriteCard"), Get<Border>("AnswerCard"), Get<Border>("ListenCard") };
            for (int i = 0; i < tabs.Length; i++)
            {
                int index = i;
                tabs[i].Click += delegate { SelectPanel(index, false); };
            }
            Get<Button>("MeetingConfig").Click += delegate {
                if (busyListening) return;
                var draft = LiveSettings.Edit(Window, configuration, settings.LivePath, listDevices);
                if (draft == null) return;
                configuration = draft;
                listenNotice.Text = "";
                ShowInputs(); ClearFocus(); ReadyHint();
            };
            Get<Button>("FollowLatest").Click += delegate { pinned = null; UpdateFocus(); };
            rows.CollectionChanged += (sender, change) => {
                if (pinned != null && change.OldItems != null && change.OldItems.Contains(pinned)) pinned = null;
                UpdateFocus();
            };
            ShowInputs(); UpdateFocus();
        }

        private void ReadyHint()
        {
            bool translateAny = configuration.Inputs.Any(x => x.Enabled && x.Translate);
            bool local = settings.Selected == Provider.DeepSeek && settings.LocalLiveSpeech;
            string hint = local ? "本地识别英文" : settings.Selected == Provider.DeepSeek ? "说完一段后显示英文原文" : "随发言显示英文原文";
            string description = translateAny ? (local ? "，译成中文时会发送文字。" : "。\n按音源设置自动附上中文翻译。") : "，不翻译成中文。";
            SetListeningState("未开始收音", "等待开始听译", hint + description);
        }

        private void ShowInputs()
        {
            for (int i = 0; i < 2; i++)
            {
                var x = configuration.Inputs[i];
                Get<Grid>("Lane" + i).Visibility = Show(x.Enabled);
                var label = Get<TextBlock>("Source" + i);
                label.Text = x.Label + " · " + x.Kind + " " + (i + 1);
                label.Foreground = x.Role == LiveRole.Self ? Brushes.SeaGreen :
                    x.Role == LiveRole.Other ? Brushes.SteelBlue : Brushes.SaddleBrown;
                label.ToolTip = x.DeviceId == null ? x.Kind + " · 默认设备" : "指定设备，详情见会议配置";
                Get<TextBlock>("State" + i).Text = x.Translate ? "英中双语" : "仅英文";
                Get<ProgressBar>("Meter" + i).Value = 0;
            }
            Get<TextBlock>("ModeLabel").Text = configuration.Inputs.All(x => x.Enabled) ? "双路" : "单路";
            Get<TextBlock>("MicStatus").Text = configuration.Inputs.Any(x => x.Enabled && x.Microphone)
                ? "开始听译将启用麦克风" : "";
        }

        private int Capacity()
        {
            return Window.ActualWidth >= 950 ? 3 : Window.ActualWidth >= 710 ? 2 : 1;
        }
        private void SelectPanel(int index, bool ensure)
        {
            int capacity = Capacity(), bit = 1 << index;
            compactIndex = index;
            if (capacity != 1)
            {
                int mask = capacity == 3 ? wideMask : mediumMask;
                if ((mask & bit) == 0)
                {
                    mask |= bit;
                    if (capacity == 2 && mask == 7) mask = index == 0 ? 5 : 6;
                }
                else if (!ensure && mask != bit) mask &= ~bit;
                if (capacity == 3) wideMask = mask; else mediumMask = mask;
            }
            Layout();
            if (index == 0 && cards[0].IsVisible) input.Focus();
        }
        private bool LayoutColumns(Grid grid)
        {
            int capacity = Capacity();
            int mask = capacity == 3 ? wideMask : capacity == 2 ? mediumMask : (1 << compactIndex);
            bool small = Window.ActualWidth < 625;
            Get<Button>("Materials").Content = small ? "资料" : "会议资料";
            Get<Button>("TermBank").Content = small ? "词库" : "术语库";
            Get<Button>("Meetings").Content = small ? "记录" : "会议记录";
            Window.Tag = Window.ActualWidth < 850 ? "Compact" : null;
            Get<TextBlock>("Wordmark").Visibility = Show(Window.ActualWidth >= 850);
            Get<Border>("NavRule").Visibility = Show(!small);
            Get<TextBlock>("ShortcutHint").Visibility = Show(Window.ActualWidth >= 940);
            Get<TextBlock>("ProjectTitle").Visibility = Show(!small);
            foreach (var name in new[] { "Materials", "Meetings", "Pin", "Settings", "TermBank" })
            {
                var nav = Get<Button>(name);
                nav.Padding = new Thickness(small ? 6 : 10, 7, small ? 6 : 10, 7);
                nav.FontSize = small ? 12.5 : 14;
            }
            string[] longNames = { "键盘翻译", "会议应答", "实时听译" };
            string[] shortNames = { "翻译", "应答", "听译" };
            for (int i = 0; i < 3; i++)
            {
                tabs[i].Content = small ? shortNames[i] : longNames[i];
                tabs[i].ToolTip = (capacity == 1 ? "切换到" : "显示或收起") + longNames[i] + "（Ctrl + " + (i + 1) + "）";
                tabs[i].Padding = new Thickness(small ? 8 : 13, 5, small ? 8 : 13, 5);
            }
            Get<Button>("MeetingConfig").Padding = listen.Padding = new Thickness(small ? 9 : 14, 6, small ? 9 : 14, 6);
            Get<TextBlock>("ListenState").Visibility = Show(!small);
            if (mask == shownMask) return capacity == 1;
            shownMask = mask;
            int[] weights = { 30, 38, 32 };
            int slot = 0;
            for (int i = 0; i < 3; i++)
            {
                bool visible = (mask & (1 << i)) != 0;
                cards[i].Visibility = Show(visible);
                tabs[i].FontWeight = visible ? FontWeights.SemiBold : FontWeights.Normal;
                tabs[i].Background = visible ? Brushes.White : Brushes.Transparent;
                tabs[i].Foreground = (Brush)Window.FindResource(visible ? "Teal" : "Muted");
                if (!visible) continue;
                Grid.SetColumn(cards[i], slot * 2);
                var column = grid.ColumnDefinitions[slot * 2];
                column.MinWidth = 263;
                column.Width = new GridLength(weights[i], GridUnitType.Star);
                slot++;
            }
            for (int i = slot; i < 3; i++)
            {
                var column = grid.ColumnDefinitions[i * 2];
                column.MinWidth = 0;
                column.Width = new GridLength(0);
            }
            for (int i = 0; i < 2; i++)
            {
                grid.ColumnDefinitions[i * 2 + 1].Width = new GridLength(i < slot - 1 ? 13 : 0);
                Get<GridSplitter>("Divider" + i).Visibility = Show(i < slot - 1);
            }
            return capacity == 1;
        }

        private void ClearFocus()
        {
            historyCount = rows.Count;
            pinned = null;
            UpdateFocus();
        }
        private void PinCaption(CaptionRow row)
        {
            pinned = row;
            DisplayReplies(false);
            SelectPanel(1, true);
            UpdateFocus();
        }
        private void UpdateFocus()
        {
            UpdateWelcome();
            var order = new[] { 0, 1 }.Where(i => configuration.Inputs[i].Enabled)
                .OrderBy(i => configuration.Inputs[i].Role == LiveRole.Self ? 2 :
                    configuration.Inputs[i].Role == LiveRole.Other ? 0 : 1).ToArray();
            bool pair = order.Length == 2;
            CaptionRow first = null, second = null;
            for (int i = rows.Count - 1; i >= historyCount; i--)
            {
                var row = rows[i];
                if (row.Channel < 0 || String.IsNullOrWhiteSpace(row.English)) continue;
                if (first == null && row.Channel == order[0]) first = row;
                else if (pair ? row.Channel == order[1] : row.Channel == order[0] && !row.IsPreview &&
                    (!first.IsPreview || row.At != first.At))
                {
                    if (second == null) second = row;
                }
                if (first != null && second != null) break;
            }
            Get<Button>("FollowLatest").Visibility = Show(pinned != null);
            ShowFocus(0, pinned ?? first, pinned != null ? "已固定" : pair ? Headline(order[0]) : "最新发言",
                "开始听译后，这里会跟随最新发言。选择字幕旁的「固定查看」，可停在想细看的那一句。");
            bool same = pinned != null && pinned != first && (pinned == second || !pair);
            ShowFocus(1, same ? first : second, same ? "最新发言" : pair ? Headline(order[1]) : "上一句",
                pair && configuration.Inputs[order[1]].Role == LiveRole.Self ?
                "开口后，在这里核对自己说的话。" : pair ? "另一路音源的最新发言会显示在这里。" : "启用双路后，这里可以单独查看自己的发言。");
        }
        private string Headline(int index)
        {
            var choice = configuration.Inputs[index];
            if (choice.Role == LiveRole.Unassigned || configuration.Inputs.All(x => x.Role == choice.Role))
                return choice.Kind + " " + (index + 1);
            return choice.Role == LiveRole.Self ? "我的发言" : "对方发言";
        }
        private void ShowFocus(int index, CaptionRow row, string title, string hint)
        {
            var box = Get<Grid>("Focus" + index);
            var empty = Get<TextBlock>("FocusHint" + index);
            Get<TextBlock>("FocusTitle" + index).Text = title;
            empty.Text = hint;
            empty.Visibility = Show(row == null);
            if (box.DataContext != row)
            {
                box.DataContext = row;
                Get<ScrollViewer>("FocusScroll" + index).ScrollToTop();
            }
        }
    }
}
