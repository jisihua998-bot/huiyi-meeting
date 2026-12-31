using System;
using System.Collections.ObjectModel;
using System.IO;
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
        private sealed class WaitingTranslation : HttpMessageHandler
        {
            internal int Requests, Cancelled;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token)
            {
                Interlocked.Increment(ref Requests);
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { Interlocked.Increment(ref Cancelled); }
                throw new InvalidOperationException("Expected cancellation");
            }
        }

        private static async Task WorkspaceChecks(string root)
        {
            var dir = Directory.CreateDirectory(Path.Combine(root,"Workspace")).FullName;
            var prefs = new Preferences(Path.Combine(dir,"settings.json"));
            prefs.Save(new ApiProfile(Provider.OpenAI,"fixture"));
            var fake = new WaitingTranslation();
            using (var http = new HttpClient(fake))
            {
                var api = new Translator(http, new Uri("https://fixture/open"), new Uri("https://fixture/deep"));
                var desk = new MainDesk(prefs, api, null, () => ModifierKeys.Control, LiveDevices);
                var w = desk.Window;
                Offscreen(w);
                try
                {
                    Func<string, Button> button = name => (Button)w.FindName(name);
                    Func<string, bool> visible = name => ((FrameworkElement)w.FindName(name)).IsVisible;
                    var input = (TextBox)w.FindName("Input");
                    var welcome = (ScrollViewer)w.FindName("Welcome");
                    Must(w.Title.Contains("译席") && w.Title.Contains("LingoSeat"), "Missing product name");
                    foreach (var size in new[]{new Size(1270,770), new Size(960,650), new Size(710,620), new Size(450,485)})
                    {
                        w.Width = size.Width;
                        w.Height = size.Height;
                        await Task.Delay(70);
                        string name = size.Width == 1270 ? "home" : size.Width.ToString();
                        Snap(w, Path.Combine(dir, name + ".png"));
                        var header = (Border)w.FindName("HeaderBar");
                        var settings = button("Settings");
                        Must(settings.TranslatePoint(new Point(settings.ActualWidth,0),header).X <= header.ActualWidth + 1,
                            "Settings clipped in header at " + name);
                        Must(visible("Examples") && visible("WriteCard") && !visible("OutputHint"), "Examples blocked by other panels");
                        if (size.Width == 1270)
                        {
                            Must(welcome.IsVisible && !visible("Focus0") && visible("ConfigureAudio"), "No welcome shortcuts");
                            Press(button("ShowQuestions"));
                            Must(!welcome.IsVisible && visible("ReplyPanel"), "Welcome obscured the questions");
                            Press(button("ShowReview"));
                            Must(welcome.IsVisible, "Welcome not restored");
                        }
                    }
                    Action<Key> shortcut = key => {
                        var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(input), Environment.TickCount, key)
                            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                        w.RaiseEvent(e);
                        w.UpdateLayout();
                        Must(e.Handled, "Shortcut not handled");
                    };
                    shortcut(Key.D2);
                    Must(visible("Welcome") && !visible("WriteCard"), "Compact welcome missing");
                    Snap(w, Path.Combine(dir, "welcome.png"));
                    shortcut(Key.D3);
                    Must(visible("ConfigureAudio") && !visible("AnswerCard"), "Compact audio setup missing");
                    Snap(w, Path.Combine(dir, "listen.png"));
                    shortcut(Key.D1);
                    Press(button("Fill0"));
                    var draft = input.Text;
                    Must(draft.Length > 0 && fake.Requests == 0 && !visible("Examples"), "Examples submitted or overwrote a draft");
                    Press(button("Translate"));
                    await Task.Delay(50);
                    Must(visible("CancelTranslation") && fake.Requests == 1, "No cancel action");
                    Press(button("CancelTranslation"));
                    Must(!visible("CancelTranslation") && input.Text == draft && button("Translate").IsEnabled, "Cancel lost the draft");
                    Press(button("Translate"));
                    await Task.Delay(50);
                    prefs.Save(new ApiProfile(Provider.DeepSeek, "fixture"));
                    for (int i=0; i<100 && fake.Cancelled<2; i++) await Task.Delay(10);
                    Must(fake.Cancelled == 2 && !button("Copy").IsEnabled && input.Text == draft, "Stale request survived service change");
                    Press(button("ClearInput"));
                    Must(input.Text.Length == 0 && visible("Examples"), "Clear did not restore examples");
                    shortcut(Key.D3);
                    var list = (ListBox)w.FindName("Captions");
                    var rows = (ObservableCollection<CaptionRow>)list.ItemsSource;
                    for (int i=0; i<40; i++) rows.Add(new CaptionRow { English=Fixture.English[0], Chinese=Fixture.Chinese[0] });
                    var scroll = (ScrollViewer)list.Template.FindName("CaptionViewport", list);
                    await Task.Delay(100);
                    scroll.ScrollToHome();
                    await Task.Delay(100);
                    Must(visible("JumpLatest"), "No way to resume subtitle following");
                    Press(button("JumpLatest"));
                    await Task.Delay(100);
                    Must(!visible("JumpLatest") && scroll.ScrollableHeight - scroll.VerticalOffset < 5, "Subtitle following not resumed");
                }
                finally { w.Close(); }
            }
            Console.WriteLine("PASS  LingoSeat workspace, four layouts, shortcuts, draft-only examples, cancel, service change and resume captions");
        }
    }
}
