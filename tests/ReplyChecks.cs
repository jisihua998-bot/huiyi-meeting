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
using System.Windows.Input;

namespace Huiyi
{
    internal static partial class Checks
    {
        private static async Task QuestionRules()
        {
            var config = LiveSettings.Default();
            Must(config.Inputs[0].Ask && !config.Inputs[1].Ask, "Self should not create questions by default.");
            config.Inputs[1].Enabled = true;
            config.Inputs[1].IncludeContext = false;
            var feeds = config.Resolve(LiveDevices());
            Must(MeetingReplies.LooksLikeQuestion("Could you clarify the reference") &&
                MeetingReplies.LooksLikeQuestion("Please confirm the cost") &&
                !MeetingReplies.LooksLikeQuestion("We received your data."), "ASR-only question fallback.");
            var rows = new ObservableCollection<CaptionRow>();
            var captions = new CaptionSession(rows, (s, earlier, finish, token) => {
                CaptionBatch result;
                string json = Json.Encode(new { captions = new[] { new { english = s, chinese = "模拟翻译", question = !s.EndsWith("?") } } });
                Must(CaptionBatch.TryRead(s, json, finish, out result), "Question schema failed source alignment.");
                return Task.FromResult(result);
            }, CancellationToken.None, Provider.OpenAI, feeds[0]);
            captions.Accept(new TurnEvent { Kind = "order", Id = "a" });
            captions.Accept(new TurnEvent { Kind = "final", Id = "a", Text = "He asked, why now?" });
            captions.Accept(new TurnEvent { Kind = "order", Id = "b", Previous = "a" });
            captions.Accept(new TurnEvent { Kind = "final", Id = "b", Text = "We need your view on this." });
            await captions.EndSession();
            Must(rows.Count == 2 && !rows[0].IsQuestion && rows[1].IsQuestion, "Ignored classification of an indirect or quoted question.");
            var history = new List<CaptionRow>();
            var timeline = feeds[0].Timeline;
            history.Add(new CaptionRow { Conversation = new object(), English = "previous call", IncludeContext = true });
            history.Add(new CaptionRow { Conversation = timeline, English = "disabled", IncludeContext = feeds[1].Choice.Context });
            history.Add(new CaptionRow { Conversation = timeline, English = "unfinished", IsPreview = true, IncludeContext = true });
            history.Add(rows[0]); history.Add(rows[1]);
            var usable = MeetingReplies.Context(history, rows[1]);
            Must(usable.Count == 1 && usable[0].Contains(rows[0].English), "Included another run, disabled role or preview.");
            for (int i = 0; i < 15; i++)
                history.Insert(history.Count - 1, new CaptionRow { Conversation = timeline, IncludeContext = true, English = "line " + i });
            usable = MeetingReplies.Context(history, rows[1]);
            Must(usable.Count == 8 && usable[0].Contains("line 7"), "Unbounded context or wrong chronology.");
        }

        private static async Task ReplyChecks(string root, Provider provider)
        {
            await QuestionRules();
            string dir = Path.Combine(root, "Replies-" + provider);
            Directory.CreateDirectory(dir);
            using (var server = new Fixture())
            using (var http = new HttpClient(new HttpClientHandler { UseProxy = false }))
            {
                var prefs = new Preferences(Path.Combine(dir, "prefs.json"));
                prefs.Save(new ApiProfile(provider, provider == Provider.OpenAI ? "fixture-key" : "deep-fixture-key"));
                var config = LiveSettings.Default();
                config.Inputs[1].Enabled = true;
                config.Save(prefs.LivePath);
                var sessions = new List<ControlledChannel>();
                var tr = new Translator(http, server.Responses, server.DeepResponses);
                var desk = new MainDesk(prefs, tr, p => { var c = new ControlledChannel(); sessions.Add(c); return c; },
                    () => ModifierKeys.Control, LiveDevices);
                var w = desk.Window;
                Offscreen(w);
                try
                {
                    w.Width = 1270; w.Height = 730;
                    var input = (TextBox)w.FindName("Input");
                    var points = (TextBox)w.FindName("ReplyPoints");
                    var english = (TextBox)w.FindName("ReplyEnglish");
                    var picker = (ComboBox)w.FindName("QuestionChoice");
                    var context = (CheckBox)w.FindName("WithHistory");
                    var listen = (Button)w.FindName("Listen");
                    var submit = (Button)w.FindName("Compose");
                    var list = (ListBox)w.FindName("Captions");
                    var rows = (ObservableCollection<CaptionRow>)list.ItemsSource;
                    input.Text = "确认一下，截止日期是周五对吗？";
                    Press((Button)w.FindName("Translate"));
                    await Until(() => ((TextBlock)w.FindName("Spoken")).Text == Fixture.Written, "independent translation", server);
                    input.Text = "还有一点需要补充";
                    Press(listen);
                    var now = DateTime.UtcNow;
                    const string previous = "Do we need the client's confirmation?";
                    sessions[1].Say(previous, now);
                    await Until(() => rows.Count == 1 && !rows[0].IsPreview, "mic only", server);
                    Must(picker.Items.Count == 0 && server.Requests == 1, "Unexpected question or text upload from my own mic.");
                    sessions[0].Say(Fixture.English[0], now.AddSeconds(3));
                    await Until(() => picker.Items.Count == 1 && picker.IsVisible, "classified remote question", server);
                    Must(context.IsChecked == true && !submit.IsEnabled && server.QuestionSchemas == 1 && server.ReplyRequests == 0 &&
                        server.Requests == 2, "Unexpected cost or no history.");
                    Press((Button)w.FindName("ShowHistory"));
                    Must(((TextBlock)w.FindName("ReplyHistory")).Text.Contains(previous), "History preview lost my turn.");
                    Press((Button)w.FindName("ShowHistory"));
                    var first = (ReplyDraft)picker.SelectedItem;
                    points.Text = "预计周五，前提是客户确认";
                    await CheckQuestionLookup(desk, prefs, server);
                    Must(points.Text == "预计周五，前提是客户确认" && picker.SelectedItem == first, "Lookup replaced a draft or selection.");
                    sessions[0].Say(Fixture.English[1], now.AddSeconds(5), "next", "same");
                    await Until(() => picker.Items.Count == 2, "second question", server);
                    Must(picker.SelectedItem == first && points.Text == first.Points && first.Points.Contains("前提"), "New question overwrote active draft.");
                    Must(Enter(points), "Ctrl+Enter was not handled in reply panel.");
                    await Until(() => english.Text == "Friday", "streamed reply", server);
                    picker.SelectedIndex = 1;
                    points.Text = "第二题草稿";
                    await Until(() => first.Work == null, "background draft", server);
                    Must(points.Text == "第二题草稿" && english.Text == "" && first.English == Fixture.Answer, "A late reply wrote into another question.");
                    var history = ((System.Collections.IEnumerable)server.LastReply["earlier"]).Cast<string>().ToArray();
                    Must(history.Length == 1 && history[0].EndsWith(previous), "Expected just the preceding self turn.");
                    Must(Json.Str(server.LastReply, "question") == Fixture.English[0] && Json.Str(server.LastReply, "points") == first.Points,
                        "Sent a different question or its draft.");
                    string request = Json.Encode(server.LastReply);
                    Must(!request.Contains("仅供本地检索") && !request.Contains("local-only-42"), "Local materials sent with reply.");
                    Must(!request.Contains(Fixture.English[1]) && !request.Contains(input.Text) && !request.Contains("第二题草稿"),
                        "Sent a private draft or unrelated question.");
                    picker.SelectedIndex = 0;
                    Must(english.Text == Fixture.Answer && points.Text == first.Points, "Switching questions lost English.");
                    Snap(w, Path.Combine(dir, "reply.png"));
                    english.Text = "Friday, once they give us the go-ahead.";
                    string manual = english.Text;
                    Press((Button)w.FindName("ShortenReply"));
                    await Until(() => first.Work == null, "shorter answer", server);
                    Must(english.Text == Fixture.ShortAnswer && Json.Str(server.LastReply, "wording") == manual &&
                        Json.Str(server.LastReply, "points") == "" && Json.Encode(server.LastReply["earlier"]) == "[]", "Rewording ignored a manual edit or sent unrelated context.");
                    Press((Button)w.FindName("UndoReply"));
                    Must(english.Text == manual, "Lost manual wording on undo.");
                    Press((Button)w.FindName("SoftenReply"));
                    await Until(() => first.Work == null, "softer answer", server);
                    Must(english.Text == Fixture.SoftAnswer, "Wrong style.");
                    points.Text = "断流"; Press(submit);
                    await Until(() => first.Work == null, "failed reply", server);
                    Must(english.Text == Fixture.SoftAnswer && first.Notice.Contains("中断"), "Failed request destroyed last usable answer.");
                    Press((Button)w.FindName("ResolveQuestion"));
                    Must(first.Answered && picker.SelectedIndex == 1 && points.Text == "第二题草稿", "Resolve did not advance to next pending question.");
                    var second = (ReplyDraft)picker.SelectedItem;
                    context.IsChecked = false; context.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent, context));
                    Press(submit);
                    await Until(() => second.Work == null, "reply with context disabled", server);
                    Must(Json.Encode(server.LastReply["earlier"]) == "[]" && input.Text == "还有一点需要补充" &&
                        ((TextBlock)w.FindName("Spoken")).Text == Fixture.Written, "Unchecked history or independent keyboard draft leaked.");
                    w.UpdateLayout();
                    Press(Descendants<Button>(list).First(b => Object.Equals(b.Tag, "AnswerCaption") && b.DataContext == rows[0]));
                    Must(picker.Items.Count == 3 && ((ReplyDraft)picker.SelectedItem).Question.English == previous, "Manual question selection failed.");
                    picker.SelectedItem = second;
                    w.Width = 450; w.Height = 485; await Task.Delay(80);
                    Press((Button)w.FindName("AnswerTab"));
                    Snap(w, Path.Combine(dir, "compact.png"));
                    Must(points.IsVisible && points.Text == "第二题草稿", "Compact answer lost selection or draft.");
                    Press(submit);
                    await Until(() => second.Work == null, "compact answer", server);
                    await Task.Delay(60);
                    var viewport = (ScrollViewer)w.FindName("ReplyScroll");
                    Must(viewport.VerticalOffset > 0 && viewport.ScrollableHeight - viewport.VerticalOffset < 4,
                        "The new English answer was left below the compact viewport.");
                    Snap(w, Path.Combine(dir, "compact-result.png"));
                    Press(listen);
                    await Until(() => (string)listen.Content == "开始听译", "first listening run stopped", server);
                    Press(listen);
                    Must(picker.Items.Count == 0, "Old questions carried to new run.");
                    sessions[2].Say(Fixture.English[0], now.AddSeconds(60));
                    await Until(() => picker.Items.Count == 1, "new run question", server);
                    Must(context.IsChecked == false && points.Text == "" && english.Text == "", "Old context or reply carried to new run.");
                    Press(listen);
                    await Until(() => (string)listen.Content == "开始听译", "finish second run", server);
                    server.Check();
                    Console.WriteLine("PASS  " + provider + " inline question flags, ASR-only rules, roles, context boundaries, independent drafts, edits, streaming, retry safety and compact view");
                }
                finally { w.Close(); }
            }
        }
    }
}
