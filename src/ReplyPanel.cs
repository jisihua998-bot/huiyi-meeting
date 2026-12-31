using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Huiyi
{
    internal sealed partial class MainDesk
    {
        private readonly ObservableCollection<ReplyDraft> questions = new ObservableCollection<ReplyDraft>();
        private readonly Dictionary<CaptionRow,ReplyDraft> drafts = new Dictionary<CaptionRow,ReplyDraft>();
        private ComboBox questionChoice;
        private TextBox points, wording;
        private ReplyDraft selectedReply;
        private bool bindingReply, keepReview, readingHistory;

        private void InitializeReplies(Func<ModifierKeys> modifiers)
        {
            points = Get<TextBox>("ReplyPoints");
            wording = Get<TextBox>("ReplyEnglish");
            questionChoice = Get<ComboBox>("QuestionChoice");
            questionChoice.ItemsSource = questions;
            questionChoice.SelectionChanged += delegate {
                if (!bindingReply) SelectReply(questionChoice.SelectedItem as ReplyDraft);
            };
            Get<Button>("ShowQuestions").Click += delegate { DisplayReplies(true); };
            Get<Button>("ShowReview").Click += delegate { DisplayReplies(false); };
            Get<Button>("ResolveQuestion").Click += delegate {
                var item = selectedReply;
                if (item == null || item.Work != null) return;
                item.Answered = !item.Answered;
                if (item.Answered && item.Advice.Automatic) item.Advice.Cancel();
                RefreshPicker();
                if (item.Answered) SelectReply(questions.FirstOrDefault(q => !q.Answered) ?? item);
                else UpdateReplyActions();
            };
            var context = Get<CheckBox>("WithHistory");
            context.Click += delegate {
                if (selectedReply == null) return;
                var item = selectedReply;
                item.WithContext = context.IsChecked == true;
                var state = item.Advice;
                if (state.Plan != null)
                {
                    state.Plan.WithContext = item.WithContext;
                    state.Plan.Earlier = item.WithContext ? MeetingReplies.Context(rows, item.Question).ToArray() : new string[0];
                    state.Preview = true;
                    state.Reply = null;
                    state.Notice = "";
                    RefreshAdvice();
                }
            };
            Get<Button>("ShowHistory").Click += delegate {
                readingHistory = !readingHistory;
                UpdateHistory();
                Get<ScrollViewer>("QuestionScroll").ScrollToTop();
            };
            points.TextChanged += delegate {
                if (bindingReply || selectedReply == null) return;
                selectedReply.Points = points.Text;
                selectedReply.Notice = "";
                UpdateReplyActions();
            };
            wording.TextChanged += delegate {
                if (bindingReply || selectedReply == null) return;
                selectedReply.English = wording.Text;
                selectedReply.Notice = "";
                UpdateReplyActions();
            };
            points.PreviewKeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Key != Key.Return || modifiers() != ModifierKeys.Control) return;
                e.Handled = true;
                if (!e.IsRepeat && selectedReply != null && selectedReply.Work == null) SubmitReply(ReplyMode.Compose);
            };
            Get<Button>("Compose").Click += delegate {
                if (selectedReply != null && selectedReply.Work != null) selectedReply.Work.Cancel();
                else SubmitReply(ReplyMode.Compose);
            };
            Get<Button>("ShortenReply").Click += delegate { SubmitReply(ReplyMode.Shorten); };
            Get<Button>("SoftenReply").Click += delegate { SubmitReply(ReplyMode.Soften); };
            Get<Button>("UndoReply").Click += delegate {
                if (selectedReply == null || (selectedReply.Previous.Length == 0 && !selectedReply.RestoreBlank)) return;
                wording.Text = selectedReply.Previous;
                selectedReply.Previous = "";
                selectedReply.RestoreBlank = false;
                UpdateReplyActions();
            };
            Get<Button>("CopyReply").Click += delegate {
                if (selectedReply == null || selectedReply.Work != null) return;
                try { Clipboard.SetText(selectedReply.English); selectedReply.Notice = "已复制英文回答"; }
                catch (ExternalException) { selectedReply.Notice = "剪贴板忙，请重试。"; }
                UpdateReplyActions();
            };
            // Cancel old-profile streams before they can replace an answer typed under a new profile.
            settings.Changed += CancelReplyWork;
            Window.Closed += delegate { settings.Changed -= CancelReplyWork; };
            rows.CollectionChanged += FollowQuestions;
            InitializeAdvice();
            StartReplyRun();
        }

        private void CancelReplyWork()
        {
            foreach (var draft in drafts.Values.ToArray())
                if (draft.Work != null) draft.Work.Cancel();
        }

        private void StartReplyRun()
        {
            // Retain per-caption drafts for reopening old subtitles, never reuse a previous
            // meeting's context. Only the current run populates the automatic queue.
            StopAutomaticAdvice();
            foreach (var q in questions.ToArray())
            {
                if (q.Work != null) q.Work.Cancel();
                q.Advice.Cancel();
                q.Advice = new SuggestionState();
            }
            questions.Clear();
            SelectReply(null);
            DisplayReplies(false);
            keepReview = false;
        }

        private void DisplayReplies(bool show)
        {
            keepReview = !show;
            Get<Grid>("ReplyPanel").Visibility = Show(show);
            Get<Button>("ShowReview").Background = show ? Brushes.Transparent : (Brush)Window.FindResource("Soft");
            Get<Button>("ShowQuestions").Background = show ? (Brush)Window.FindResource("Soft") : Brushes.Transparent;
            RefreshCounter();
            UpdateWelcome();
        }
        private void RefreshCounter()
        {
            int pending = questions.Count(x => !x.Answered);
            Get<Button>("ShowQuestions").Content = "待答 " + pending;
            tabs[1].Content = (Window.ActualWidth < 625 ? "应答" : "会议应答") + (pending > 0 ? " " + pending : "");
        }

        private void FollowQuestions(object sender, NotifyCollectionChangedEventArgs change)
        {
            if (change.OldItems != null)
            {
                foreach (CaptionRow row in change.OldItems)
                {
                    ReplyDraft removed;
                    if (!drafts.TryGetValue(row, out removed)) continue;
                    if (removed.Work != null) removed.Work.Cancel();
                    removed.Advice.Cancel();
                    bool selected = removed == selectedReply;
                    drafts.Remove(row);
                    questions.Remove(removed);
                    if (selected) SelectReply(questions.FirstOrDefault(q => !q.Answered) ?? questions.FirstOrDefault());
                }
            }
            if (change.NewItems != null)
                foreach (CaptionRow row in change.NewItems)
                    if (row.IsQuestion && row.CanFocus) QueueQuestion(row, false);
            if (selectedReply != null && ((change.OldItems != null && change.OldItems.Cast<CaptionRow>().Any(r => !r.IsPreview)) ||
                (change.NewItems != null && change.NewItems.Cast<CaptionRow>().Any(r => !r.IsPreview)))) UpdateHistory();
        }

        private void QueueQuestion(CaptionRow row, bool manual)
        {
            ReplyDraft item;
            if (!drafts.TryGetValue(row, out item))
            {
                item = new ReplyDraft(row);
                drafts.Add(row, item);
            }
            if (!questions.Contains(item))
            {
                int i = questions.Count;
                while (i > 0 && questions[i - 1].Question.At > row.At) i--;
                questions.Insert(i, item);
                if (!manual) NewAdviceQuestion(item);
            }
            if (manual || selectedReply == null || (selectedReply.Answered && selectedReply.Work == null))
                SelectReply(item);
            if (manual || !keepReview) DisplayReplies(true);
            else RefreshCounter();
            if (manual)
            {
                SelectPanel(1, true);
                if (!item.Advice.Visible) points.Focus();
            }
        }

        private void RefreshPicker()
        {
            bindingReply = true;
            try { questionChoice.Items.Refresh(); questionChoice.SelectedItem = selectedReply; }
            finally { bindingReply = false; }
            RefreshCounter();
        }

        private void SelectReply(ReplyDraft item)
        {
            selectedReply = item;
            readingHistory = false;
            bindingReply = true;
            try
            {
                questionChoice.SelectedItem = item;
                Get<StackPanel>("NoQuestion").Visibility = Show(item == null);
                Get<ScrollViewer>("ReplyScroll").Visibility = Show(item != null);
                Get<StackPanel>("QuestionText").DataContext = item == null ? null : item.Question;
                points.Text = item == null ? "" : item.Points;
                wording.Text = item == null ? "" : item.English;
                Get<ScrollViewer>("ReplyScroll").ScrollToTop();
                Get<ScrollViewer>("QuestionScroll").ScrollToTop();
            }
            finally { bindingReply = false; }
            RefreshCounter();
            UpdateHistory();
            UpdateReplyActions();
            RefreshAdvice();
        }

        private void UpdateHistory()
        {
            if (selectedReply == null) return;
            var earlier = MeetingReplies.Context(rows, selectedReply.Question);
            bool any = earlier.Count > 0;
            if (!any) readingHistory = false;
            var toggle = Get<CheckBox>("WithHistory");
            toggle.Content = any ? "带上前文（" + earlier.Count + "）" : "暂无可用前文";
            toggle.IsChecked = any && selectedReply.WithContext;
            toggle.ToolTip = any ? "整理回答或请求建议时带上这些发言。缩短和委婉改写只用当前英文及匹配术语。" :
                "仅使用本轮已允许带入的完整英文发言。";
            toggle.IsEnabled = any && selectedReply.Work == null && selectedReply.Advice.Work == null;
            Get<Button>("ShowHistory").IsEnabled = any;
            Get<Button>("ShowHistory").Content = readingHistory ? "回到问题" : "查看前文";
            Get<StackPanel>("QuestionText").Visibility = Show(!readingHistory);
            var text = Get<TextBlock>("ReplyHistory");
            text.Visibility = Show(readingHistory);
            text.Text = String.Join("\n\n", earlier);
        }

        private void UpdateReplyActions()
        {
            var item = selectedReply;
            if (item == null) return;
            bool busy = item.Work != null, ready = !busy && !String.IsNullOrWhiteSpace(item.English);
            Get<TextBlock>("PointsHint").Visibility = Show(points.Text.Length == 0);
            Get<Button>("Compose").Content = busy ? "取消" : "整理回答";
            Get<Button>("Compose").IsEnabled = busy || !String.IsNullOrWhiteSpace(item.Points);
            Get<Button>("ResolveQuestion").Content = item.Answered ? "重新打开" : "标为已答";
            Get<Button>("ResolveQuestion").IsEnabled = !busy;
            Get<Button>("SoftenReply").IsEnabled = Get<Button>("ShortenReply").IsEnabled =
                Get<Button>("CopyReply").IsEnabled = ready;
            Get<Button>("UndoReply").IsEnabled = !busy && (item.Previous.Length > 0 || item.RestoreBlank);
            Get<Button>("AdoptAdvice").IsEnabled = !busy && item.Advice.Work == null;
            points.IsReadOnly = wording.IsReadOnly = busy;
            Get<TextBlock>("ReplyNotice").Text = item.Notice.Length == 0 ? "Ctrl + Enter" : item.Notice;
        }

        private void SetReplyText(ReplyDraft item, string value)
        {
            item.English = value;
            if (closed || selectedReply != item) return;
            bindingReply = true;
            try { wording.Text = value; }
            finally { bindingReply = false; }
        }

        private async void SubmitReply(ReplyMode mode)
        {
            var item = selectedReply;
            bool compose = mode == ReplyMode.Compose;
            if (item == null || item.Work != null || String.IsNullOrWhiteSpace(compose ? item.Points : item.English)) return;
            if (!EnsureKey("整理你的回答") || closed || selectedReply != item) return;
            var profile = settings.Active;
            string before = item.English;
            var work = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            item.Work = work;
            item.Notice = profile.Service + (compose ? " · 整理中…" : " · 改写中…");
            UpdateReplyActions();
            UpdateHistory();
            try
            {
                string result = await MeetingReplies.Render(translator, profile, item, mode, MeetingReplies.Context(rows, item.Question),
                    partial => OnUI(delegate {
                        if (item.Work == work && !work.IsCancellationRequested) SetReplyText(item, partial);
                    }), work.Token);
                work.Token.ThrowIfCancellationRequested();
                if (profile != settings.Active) throw new MeetingError("服务已切换，已保留原来的回答。");
                item.Previous = before;
                item.RestoreBlank = before.Length == 0;
                SetReplyText(item, result);
                item.Notice = compose ? "已整理，可编辑或还原" : "已改写，可还原";
                if (selectedReply == item && wording.IsVisible)
                {
                    // On a short display, reveal the result without moving focus or
                    // scrolling a different question that was selected mid-request.
                    var panel = Get<ScrollViewer>("ReplyScroll");
                    if (panel.ScrollableHeight > 0) panel.ScrollToEnd();
                    wording.ScrollToHome();
                }
            }
            catch (Exception ex)
            {
                SetReplyText(item, before);
                item.Notice = work.IsCancellationRequested ? "已取消" : MeetingError.Describe(ex);
            }
            finally
            {
                item.Work = null;
                work.Dispose();
                if (!closed && selectedReply == item) { UpdateReplyActions(); UpdateHistory(); }
            }
        }
    }
}
