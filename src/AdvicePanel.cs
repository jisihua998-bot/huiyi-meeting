using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Huiyi
{
    internal sealed partial class MainDesk
    {
        private enum AdviceAction { Prepare, Generate, Automatic }
        private MaterialLibrary adviceLibrary;
        // Reuse the current project's per-file cache for nearby questions without pinning a large project.
        private WeakReference<MaterialProject> adviceCache;
        private ApiProfile automaticProfile;
        private string automaticRevision;
        private readonly SemaphoreSlim adviceSlots = new SemaphoreSlim(2, 2);

        private void InitializeAdvice()
        {
            adviceLibrary = new MaterialLibrary(settings.MaterialsRoot);
            Get<Button>("AutoAdvice").Click += delegate {
                ToggleAutomaticAdvice(message => MessageBox.Show(Window, message, "仅本轮听译自动建议",
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes);
            };
            Get<Button>("AdviceTab").Click += delegate {
                var item = selectedReply;
                if (item == null) return;
                var state = item.Advice;
                state.Visible = !state.Visible;
                if (state.Visible && state.Plan == null && state.Work == null) RunAdvice(item, AdviceAction.Prepare);
                else RefreshAdvice();
                Get<ScrollViewer>("ReplyScroll").ScrollToTop();
            };
            Get<Button>("AdviceGenerate").Click += delegate {
                var item = selectedReply;
                if (item == null) return;
                if (item.Advice.Work != null) item.Advice.Cancel();
                else RunAdvice(item, item.Advice.Plan == null ? AdviceAction.Prepare : AdviceAction.Generate);
            };
            Get<Button>("AdvicePreview").Click += delegate {
                if (selectedReply == null) return;
                var state = selectedReply.Advice;
                state.Preview = !state.Preview;
                RefreshAdvice();
            };
            Get<Button>("AdoptAdvice").Click += delegate {
                var item = selectedReply;
                if (item == null || item.Work != null || item.Advice.Work != null || item.Advice.Reply == null) return;
                if (!ValidateAdvice(item)) return;
                item.Previous = item.English;
                item.RestoreBlank = item.English.Length == 0;
                SetReplyText(item, item.Advice.Reply.English);
                item.Notice = "已采用建议，可编辑或还原";
                item.Advice.Visible = false;
                UpdateReplyActions();
                RefreshAdvice();
                Get<ScrollViewer>("ReplyScroll").ScrollToEnd();
                wording.ScrollToHome();
            };
            Get<Button>("CopyAdvice").Click += delegate {
                if (selectedReply == null || selectedReply.Advice.Reply == null || selectedReply.Advice.Work != null ||
                    !ValidateAdvice(selectedReply)) return;
                var state = selectedReply.Advice;
                try { Clipboard.SetText(state.Reply.English); state.Notice = "已复制建议英文。"; }
                catch (ExternalException) { state.Notice = "剪贴板忙，请重试。"; }
                RefreshAdvice();
            };
            settings.Changed += InvalidateAdvice;
            Window.Closed += delegate { settings.Changed -= InvalidateAdvice; };
            Get<StackPanel>("AdviceAnswer").IsVisibleChanged += delegate { RevealAdvice(); };
            Get<ScrollViewer>("ReplyScroll").SizeChanged += delegate { RevealAdvice(); };
        }

        private void RevealAdvice()
        {
            var item = selectedReply;
            if (item == null || !item.Advice.Visible || item.Advice.Preview || item.Advice.Reply == null) return;
            var english = Get<TextBlock>("AdviceEnglish");
            Window.Dispatcher.BeginInvoke(new Action(delegate {
                if (closed || selectedReply != item || !english.IsVisible || item.Advice.Preview) return;
                var view = Get<ScrollViewer>("ReplyScroll");
                if (view.ScrollableHeight <= 0) return;
                double top = english.TranslatePoint(new Point(), view).Y;
                double bottom = Get<Button>("AdoptAdvice").TranslatePoint(new Point(0, Get<Button>("AdoptAdvice").ActualHeight), view).Y;
                if (top >= 0 && bottom <= view.ViewportHeight) return;
                // Keep the intent and opening sentence together, without changing keyboard focus.
                double offset = view.VerticalOffset + top - 48;
                view.ScrollToVerticalOffset(Math.Max(0, offset));
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private bool StillCurrent(SuggestionPlan plan)
        {
            try { return plan != null && plan.Revision == SuggestionPlan.Stamp(SuggestionPlan.Active(adviceLibrary)); }
            catch (Exception) { return false; }
        }
        // Recheck both before sending and after every await. A corrected caption affects only its own draft.
        private bool ValidateAdvice(ReplyDraft item)
        {
            var state = item.Advice;
            if (!StillCurrent(state.Plan)) { InvalidateAdvice(); return false; }
            if (state.Plan.Matches(item, settings.Active)) return true;
            state.Cancel();
            item.Advice = new SuggestionState { Visible = state.Visible, Notice = "问题或发送范围已变更，请重新预览。" };
            if (item == selectedReply) { RefreshAdvice(); UpdateHistory(); }
            return false;
        }
        private void CheckAdviceProject()
        {
            try
            {
                string current = SuggestionPlan.Stamp(SuggestionPlan.Active(adviceLibrary));
                if ((automaticProfile != null && automaticRevision != current) ||
                    drafts.Values.Any(x => x.Advice.Plan != null && x.Advice.Plan.Revision != current))
                    InvalidateAdvice();
            }
            catch (Exception) { InvalidateAdvice(); }
        }
        private void InvalidateAdvice()
        {
            StopAutomaticAdvice();
            adviceCache = null;
            foreach (var item in drafts.Values)
            {
                var state = item.Advice;
                state.Cancel();
                item.Advice = new SuggestionState { Visible = state.Visible,
                    Notice = "项目或服务已变更，请重新准备发送预览。" };
            }
            RefreshAdvice();
            UpdateHistory();
        }
        private void RefreshAutoButton()
        {
            var toggle = Get<Button>("AutoAdvice");
            toggle.Content = automaticProfile == null ? "自动建议" : "自动中";
            toggle.IsEnabled = busyListening && !stopRequested;
            toggle.Background = automaticProfile == null ? Brushes.Transparent : Brushes.PaleGoldenrod;
            toggle.ToolTip = automaticProfile == null ? "开始听译后，可为本轮新提问启用自动建议" :
                "仅本轮有效，点击停止自动建议并取消未完成的自动请求";
        }
        private void StopAutomaticAdvice()
        {
            automaticProfile = null;
            foreach (var item in questions)
                if (item.Advice.Automatic) item.Advice.Cancel();
            RefreshAutoButton();
        }

        internal void ToggleAutomaticAdvice(Func<string,bool> confirm)
        {
            if (automaticProfile != null) { StopAutomaticAdvice(); return; }
            if (!busyListening || stopRequested || !EnsureKey("为本轮新问题自动生成建议")) return;
            try
            {
                CheckAdviceProject();
                var profile = settings.Active;
                var project = SuggestionPlan.Active(adviceLibrary);
                string scope = project == null ? "未关联项目，只能根据对话建议如何澄清。" :
                    "项目“" + project.Name + "”会带上全部答复边界、一段项目背景和最多四段匹配的启用资料。";
                if (!confirm("开启后，每条新提问会额外调用一次 " + profile.Service + "（" + profile.Model + "），消耗 API 额度。\n\n" +
                    "发送问题的中英文、匹配的术语及允许用作前文的最近几句英文。" + scope +
                    "\n\n手写草稿不会发送。停止听译、切换项目、修改已保存的资料或服务设置时关闭。是否开启？")) return;
                if (!busyListening || stopRequested || settings.Active != profile) return;
                automaticProfile = profile;
                automaticRevision = SuggestionPlan.Stamp(project);
                CheckAdviceProject();
                RefreshAutoButton();
            }
            catch (Exception) { MessageBox.Show(Window, "无法读取当前项目，请先在会议资料中检查或取消关联。", "会议应答"); }
        }

        private void NewAdviceQuestion(ReplyDraft item)
        {
            if (automaticProfile == null || !busyListening || stopRequested || item.Answered ||
                item.Advice.Work != null || item.Advice.Reply != null || item.Points.Length > 0 || item.English.Length > 0) return;
            item.Advice.Visible = true;
            RunAdvice(item, AdviceAction.Automatic);
        }

        private async void RunAdvice(ReplyDraft item, AdviceAction action)
        {
            bool automatic = action == AdviceAction.Automatic;
            var state = item.Advice;
            if (state.Work != null || closed) return;
            if (action == AdviceAction.Generate && (!EnsureKey("生成本题建议") || item != selectedReply || item.Advice != state)) return;
            var profile = settings.Active;
            var work = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            state.Work = work;
            state.Automatic = automatic;
            state.Notice = action == AdviceAction.Generate ? "正在核对发送内容…" : "正在本地查找相关资料…";
            bool entered = false;
            try
            {
                if (item == selectedReply) { RefreshAdvice(); UpdateHistory(); }
                await adviceSlots.WaitAsync(work.Token);
                entered = true;
                work.Token.ThrowIfCancellationRequested();
                var project = SuggestionPlan.Active(adviceLibrary);
                if (automatic && (profile != automaticProfile || automaticRevision != SuggestionPlan.Stamp(project)))
                {
                    InvalidateAdvice();
                    return;
                }
                if (action != AdviceAction.Generate)
                {
                    if (project != null)
                    {
                        MaterialProject cached;
                        if (adviceCache != null && adviceCache.TryGetTarget(out cached) &&
                            SuggestionPlan.Stamp(project) == SuggestionPlan.Stamp(cached)) project = cached;
                        else adviceCache = new WeakReference<MaterialProject>(project);
                    }
                    var plan = SuggestionPlan.Capture(item, rows, profile, project);
                    await Task.Run(() => plan.Recall(adviceLibrary, project, work.Token,translator.Bank), work.Token);
                    work.Token.ThrowIfCancellationRequested();
                    state.Plan = plan;
                    state.Preview = !automatic;
                }
                if (state != item.Advice || settings.Active != profile || !ValidateAdvice(item)) return;
                if (automatic && (item.Answered || item.Points.Length > 0 || item.English.Length > 0))
                {
                    state.Visible = false;
                    state.Preview = true;
                    state.Notice = "已跳过自动建议。需要时可手动生成。";
                    return;
                }
                if (action == AdviceAction.Prepare)
                {
                    state.Notice = "";
                    return;
                }
                state.Notice = "正在生成建议并核对引用…";
                state.Preview = false;
                if (selectedReply == item) RefreshAdvice();
                var answer = await state.Plan.Generate(translator, profile, work.Token);
                work.Token.ThrowIfCancellationRequested();
                if (state != item.Advice || settings.Active != profile || !ValidateAdvice(item)) return;
                state.Reply = answer;
                state.Notice = "";
            }
            catch (Exception ex)
            {
                state.Notice = work.IsCancellationRequested ? "已取消。" : ex is System.IO.IOException || ex is UnauthorizedAccessException ?
                    "无法读取当前项目，请检查会议资料。" : MeetingError.Describe(ex);
                if (state.Reply != null) state.Notice += " 下方保留上次建议。";
                if (state.Reply == null && state.Plan != null) state.Preview = true;
            }
            finally
            {
                if (entered) adviceSlots.Release();
                state.Work = null;
                state.Automatic = false;
                work.Dispose();
                if (!closed && selectedReply == item && item.Advice == state) { RefreshAdvice(); UpdateHistory(); }
            }
        }

        private void RefreshAdvice()
        {
            var item = selectedReply;
            var state = item == null ? null : item.Advice;
            bool active = state != null && state.Visible;
            Get<StackPanel>("ManualReply").Visibility = Show(!active);
            Get<StackPanel>("AdvicePanel").Visibility = Show(active);
            var tab = Get<Button>("AdviceTab");
            tab.Content = active ? "我的回答" : state != null && state.Reply != null ? "查看建议" : "AI 建议";
            if (!active)
            {
                Get<ItemsControl>("AdviceSources").ItemsSource = null;
                Get<ItemsControl>("AdviceCitations").ItemsSource = null;
                return;
            }
            var plan = state.Plan;
            var answer = state.Reply;
            bool busy = state.Work != null;
            var send = Get<Button>("AdviceGenerate");
            send.Content = busy ? "取消" : plan == null ? "重新准备" : answer == null ? "生成建议" : "重新生成";
            send.ToolTip = busy ? "取消本题的建议任务" : plan == null ? "只在本地查找资料" : "发送预览中的内容，会消耗 API 额度";
            var label = Get<TextBlock>("AdviceScope");
            label.Text = plan == null ? "本地检索" : plan.Provider + "  ·  " + (plan.Project.Length == 0 ? "未关联项目" : plan.Project);
            label.ToolTip = label.Text;
            var notice = Get<TextBlock>("AdviceNotice");
            notice.Text = state.Notice;
            notice.Visibility = Show(state.Notice.Length > 0);
            var review = Get<Button>("AdvicePreview");
            review.Visibility = Show(plan != null && (answer != null || busy));
            review.Content = state.Preview ? "查看建议" : "发送预览";
            Get<StackPanel>("AdviceInputs").Visibility = Show(plan != null && state.Preview);
            Get<StackPanel>("AdviceAnswer").Visibility = Show(answer != null && !state.Preview);
            Get<ItemsControl>("AdviceSources").IsEnabled = !busy;
            Get<ItemsControl>("AdviceSources").ItemsSource = plan == null ? null : plan.Sources;
            if (plan != null)
            {
                bool sources = plan.Sources.Any(s => s.Kind != "terminology");
                Get<TextBlock>("AdviceSending").Text = plan.Provider + " 将收到本题" +
                    (plan.Earlier.Length > 0 ? "、前文 " + plan.Earlier.Length + " 句" : "") +
                    (plan.Sources.Count == 0 ? "" : "及下方勾选的内容") + "。不附草稿、文件名或原文件。" +
                    (sources ? "展开可核对原文。" : "未找到项目依据，仅建议如何澄清。");
                Get<TextBlock>("AdviceDialogue").Text = String.Join("\n", new[] { plan.English, plan.Chinese }
                    .Where(s => !String.IsNullOrWhiteSpace(s))) +
                    (plan.Earlier.Length == 0 ? "" : "\n\n前文（按发言顺序）\n" + String.Join("\n", plan.Earlier));
            }
            Get<ItemsControl>("AdviceCitations").ItemsSource = answer == null ? null : answer.Evidence;
            if (answer == null) return;
            Get<TextBlock>("AdviceIntent").Text = answer.Intent;
            var status = Get<TextBlock>("AdviceStatus");
            status.Text = answer.Status == "supported" ? "有出处" : answer.Status == "conflict" ? "有冲突" : "先核实";
            status.ToolTip = answer.Status == "supported" ? "已在发送的片段里找到引用。请对照原文核实含义和适用条件。" :
                "依据不足或存在分歧，先向对方澄清。";
            Get<TextBlock>("AdviceEnglish").Text = answer.English;
            Get<TextBlock>("AdviceChinese").Text = answer.Chinese;
            Get<TextBlock>("AdviceCaution").Text = answer.Caution;
            Get<TextBlock>("AdviceCaution").Visibility = Show(answer.Caution.Length != 0);
            Get<Button>("AdoptAdvice").IsEnabled = !busy && item.Work == null;
            Get<Button>("CopyAdvice").IsEnabled = !busy;
            Get<TextBlock>("EvidenceTitle").Text = answer.Evidence.Count > 0 ?
                "引用原文  ·  展开核对上下文" : "暂无可核实的项目引用";
            if (!busy) RevealAdvice();
        }
    }
}
