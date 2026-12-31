using System;
using System.Collections;
using System.Collections.Generic;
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
        private const string Grounding = "截止日期暂定周五，须等客户确认。";
        private const string Recommendation = "We're aiming for Friday, subject to the client's confirmation.";
        private static string SuggestionPacket(string id, string quote, string wording = Recommendation, string mode = "supported")
        {
            return Json.Encode(new {
                status = mode, intent = "对方在确认交付时间", chinese = "目标是周五，还要等客户确认。", english = wording,
                caution = "时间尚未最终敲定，请保留客户确认这一条件。", evidence = new[] { new { id, quote } }
            });
        }
        private static void CitationChecks()
        {
            var source = new SuggestionSource { Id = "S1", Text = Grounding, Heading = "交付计划 · 第 2 页" };
            var entries = new[] { source };
            Func<string,SuggestedReply> parse = raw => SuggestionPlan.Parse(raw, entries);
            var ok = parse(SuggestionPacket("S1", Grounding));
            Must(ok.Evidence.Single().Heading == source.Heading && ok.English == Recommendation, "Citation was not mapped locally.");
            Must(parse(SuggestionPacket("S8", Grounding)).Status == "clarify" &&
                parse(SuggestionPacket("S1", "交付日期已确定")).Status == "clarify" &&
                parse(SuggestionPacket("S1", Grounding, "It'll take 45 days.")).English != "It'll take 45 days.",
                "Invented number, citation or location was displayed.");
            Must(parse(SuggestionPacket("S1", Grounding, "Which date do you mean?", "conflict")).Status == "conflict",
                "Conflicting sources lost their warning.");
            Must(SuggestionPlan.Parse(SuggestionPacket("S1", Grounding), new SuggestionSource[0]).Evidence.Count == 0,
                "Unsent evidence was cited.");
        }
        private static async Task SuggestionChecks(string root, Provider provider)
        {
            CitationChecks();
            string dir = Directory.CreateDirectory(Path.Combine(root, "Advice-" + provider)).FullName;
            using (var server = new Fixture())
            using (var http = new HttpClient(new HttpClientHandler { UseProxy = false }))
            {
                var prefs = new Preferences(Path.Combine(dir, "test.json"));
                var profile = new ApiProfile(provider, provider == Provider.DeepSeek ? "deep-fixture-key" : "fixture-key");
                prefs.Save(profile);
                var settings = LiveSettings.Default();
                settings.Inputs[1].Enabled = true;
                settings.Save(prefs.LivePath);
                var library = new MaterialLibrary(prefs.MaterialsRoot);
                var project = library.Save(new MaterialProject { Name = "研发计划评审", Background = "项目背景只供本地核实",
                    Limits = "时间须由客户确认，不承诺具体日期。", Terms = "deadline = 截止日期" });
                string path = Path.Combine(dir, "进度说明.txt");
                File.WriteAllText(path, "项目代号仅本地保留\n" + Grounding + "\n内部成本仅本地保留");
                project = library.Import(project, path, null, CancellationToken.None);
                string other = Path.Combine(dir, "停用.txt");
                File.WriteAllText(other, "deadline 排除资料");
                project = library.Import(project, other, null, CancellationToken.None);
                project = library.Change(project, project.Files[1], project.Files[1].Toggle());
                library.Select(project);
                Func<string,string> respond = input => {
                    var data = Json.Read(input);
                    var source = ((IEnumerable)data["sources"]).Cast<Dictionary<string,object>>()
                        .FirstOrDefault(x => Json.Str(x, "text") == Grounding);
                    if (source == null)
                        return Json.Encode(new { status = "clarify", intent = "确认初稿", chinese = "你指的是哪个版本？",
                            english = "Which version do you mean?", caution = "资料不足", evidence = new object[0] });
                    return SuggestionPacket(Json.Str(source, "id"), Grounding);
                };
                server.SuggestionResponse = respond;
                var sessions = new List<ControlledChannel>();
                var desk = new MainDesk(prefs, new Translator(http, server.Responses, server.DeepResponses),
                    p => { var session = new ControlledChannel(); sessions.Add(session); return session; },
                    () => ModifierKeys.Control, LiveDevices);
                var w = desk.Window;
                Offscreen(w);
                try
                {
                    w.Width = 1270; w.Height = 780;
                    Func<string,Button> button = name => (Button)w.FindName(name);
                    var picker = (ComboBox)w.FindName("QuestionChoice");
                    var points = (TextBox)w.FindName("ReplyPoints");
                    var english = (TextBox)w.FindName("ReplyEnglish");
                    var context = (CheckBox)w.FindName("WithHistory");
                    Press(button("Listen"));
                    var now = DateTime.UtcNow;
                    sessions[1].Say("Let’s go over the timeline.", now);
                    await Until(() => ((ListBox)w.FindName("Captions")).Items.Count == 1, "earlier audio", server);
                    sessions[0].Say(Fixture.English[0], now.AddSeconds(4));
                    await Until(() => picker.Items.Count == 1, "question for advice", server);
                    var first = (ReplyDraft)picker.SelectedItem;
                    points.Text = "未发送的中文要点";
                    english.Text = "My earlier draft.";
                    ((TextBox)w.FindName("Input")).Text = "独立的翻译草稿";
                    Press(button("AdviceTab"));
                    await Until(() => first.Advice.Work == null, "local preview", server);
                    Must(first.Advice.Plan != null && first.Advice.Plan.Earlier.Length == 1 && first.Advice.Preview &&
                        server.SuggestionRequests == 0, "Preview contacted API or ignored context.");
                    context.IsChecked = false;
                    context.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent, context));
                    w.UpdateLayout();
                    var boxes = Descendants<CheckBox>((ItemsControl)w.FindName("AdviceSources")).ToList();
                    Must(boxes.Count == 4 && !boxes[0].IsEnabled && first.Advice.Plan.Sources.Any(x=>x.Kind=="terminology" && x.Text.Contains("deadline")), "Expected limits, vocabulary, background and relevant document.");
                    boxes.Single(x => ((SuggestionSource)x.DataContext).Kind == "background").IsChecked = false;
                    await Task.Delay(60);
                    Snap(w, Path.Combine(dir, "preview.png"));
                    Press(button("AdviceGenerate"));
                    await Until(() => server.SuggestionRequests == 1, "manual suggestion", server);
                    string packet = server.LastSuggestion;
                    Must(packet.Contains(Grounding) && packet.Contains(project.Limits) && packet.Contains(Fixture.English[0]) &&
                        new[] { "go over the timeline", "排除资料", "内部成本", "项目代号", project.Name, project.Background,
                        "未发送", "翻译草稿", "earlier draft", "进度说明", dir }.All(s => !packet.Contains(s)),
                        "Suggestion sent hidden material or omitted selected sources.");
                    sessions[0].Say(Fixture.English[1], now.AddSeconds(7), "next", "same");
                    await Until(() => picker.Items.Count == 2, "second question", server);
                    picker.SelectedIndex = 1;
                    var second = (ReplyDraft)picker.SelectedItem;
                    points.Text = "第二题的草稿";
                    await Until(() => first.Advice.Work == null, "first advice in background", server);
                    Must(first.Advice.Reply != null && first.Advice.Reply.English == Recommendation &&
                        points.Text == "第二题的草稿" && english.Text.Length == 0 && second.Advice.Reply == null,
                        "Suggestion crossed question boundaries.");
                    picker.SelectedIndex = 0;
                    await Task.Delay(70);
                    Must(english.Text == "My earlier draft." && button("AdoptAdvice").IsVisible &&
                        first.Advice.Reply.Evidence.Single().Heading.Contains("第 2 行"), "Lost the draft or the original citation.");
                    // A separate oral translation and local word lookup must not replace this grounded answer.
                    var independent = (TextBox)w.FindName("Input");
                    Must(independent.Text == "独立的翻译草稿", "Suggestion replaced the independent draft.");
                    independent.Text = "我确认一下，截止日期是周五吗？";
                    Press(button("Translate"));
                    await Until(() => button("Copy").IsEnabled, "independent spoken translation", server);
                    var output = (TextBlock)w.FindName("Spoken");
                    PointAt(output.Inlines.OfType<System.Windows.Documents.Run>().Single(r => r.Text == "deadline"));
                    await Until(() => ((TextBlock)w.FindName("ReadingIpa")).Text.Length > 0, "local reading", server);
                    Must(button("AdoptAdvice").IsVisible && first.Advice.Reply.English == Recommendation &&
                        server.SuggestionRequests == 1, "Independent translation disrupted the suggestion.");
                    Snap(w, Path.Combine(dir, "advice.png"));
                    w.Width = 450; w.Height = 485;
                    Press(button("AnswerTab"));
                    await Task.Delay(60);
                    var view = (ScrollViewer)w.FindName("ReplyScroll");
                    var spoken = (TextBlock)w.FindName("AdviceEnglish");
                    double top = spoken.TranslatePoint(new Point(), view).Y;
                    Must(top >= 0 && top + spoken.ActualHeight <= view.ViewportHeight, "Spoken suggestion below compact viewport.");
                    Snap(w, Path.Combine(dir, "compact.png"));
                    Press(button("AdoptAdvice"));
                    Must(english.Text == Recommendation && points.Text == "未发送的中文要点", "Adoption damaged points.");
                    Press(button("UndoReply"));
                    Must(english.Text == "My earlier draft.", "Adoption undo failed.");
                    Press(button("AdviceTab"));
                    server.SuggestionResponse = value => "{}";
                    Press(button("AdviceGenerate"));
                    await Until(() => first.Advice.Work == null, "failed rerun", server);
                    Must(first.Advice.Reply.English == Recommendation && first.Advice.Notice.Contains("上次"), "Failed rerun lost draft.");
                    server.SuggestionResponse = respond;
                    Press(button("AdviceGenerate"));
                    await Until(() => server.SuggestionRequests == 3, "request to cancel", server);
                    Press(button("AdviceGenerate"));
                    await Until(() => first.Advice.Work == null, "cancel advice", server);
                    Must(first.Advice.Notice.Contains("取消") && english.Text == "My earlier draft.", "Cancel damaged previous reply.");
                    library.Select(null);
                    Press(button("AdviceGenerate"));
                    await Until(() => first.Advice.Work == null, "changed project", server);
                    Must(first.Advice.Plan == null && server.SuggestionRequests == 3, "Sent outdated sources after detach.");
                    Press(button("AdviceGenerate"));
                    await Until(() => first.Advice.Work == null, "clarification preview", server);
                    Press(button("AdviceGenerate"));
                    await Until(() => first.Advice.Work == null, "clarification", server);
                    Must(first.Advice.Reply.Status == "clarify" && first.Advice.Reply.Evidence.Count == 0 &&
                        !server.LastSuggestion.Contains(Grounding), "No-project response invented a citation.");
                    Press(button("Listen"));
                    await Until(() => (string)button("Listen").Content == "开始听译", "new round", server);
                    library.Select(project);
                    Press(button("Listen"));
                    desk.ToggleAutomaticAdvice(message => false);
                    Must((string)button("AutoAdvice").Content == "自动建议", "Enabled without opting in.");
                    desk.ToggleAutomaticAdvice(message => message.Contains(project.Name) && message.Contains(provider.ToString()));
                    Must((string)button("AutoAdvice").Content == "自动中", "Automatic suggestion opt-in.");
                    sessions[2].Say(Fixture.English[0], now.AddSeconds(20));
                    await Until(() => picker.SelectedItem != null && ((ReplyDraft)picker.SelectedItem).Advice.Reply != null, "automatic advice", server);
                    Must(server.SuggestionRequests == 5 && ((ReplyDraft)picker.SelectedItem).Advice.Visible, "Unexpected automatic advice count.");
                    Press(button("AdoptAdvice")); Press(button("UndoReply"));
                    Must(english.Text == "", "Undo did not restore empty draft.");
                    prefs.Save(profile);
                    Must((string)button("AutoAdvice").Content == "自动建议", "Changing settings left consent active.");
                    desk.ToggleAutomaticAdvice(message => true);
                    Press(button("Listen"));
                    await Until(() => (string)button("Listen").Content == "开始听译", "end automatic advice", server);
                    Must((string)button("AutoAdvice").Content == "自动建议" && !button("AutoAdvice").IsEnabled, "Auto mode leaked to next run.");
                    server.Check();
                    Console.WriteLine("PASS  " + provider + " manual/automatic advice, source selection and quotes, provider and project boundaries, stale drafts, cancel, undo and opt-in");
                }
                finally { w.Close(); }
            }
        }
    }
}
