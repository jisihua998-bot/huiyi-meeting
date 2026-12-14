using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;

namespace Huiyi
{
    internal static partial class Checks
    {
        private static async Task CheckSounds()
        {
            var dict = await PronouncingDictionary.Load();
            var maybe = AmericanSounds.Decode(dict.Find("Maybe").Single());
            var team = AmericanSounds.Decode(dict.Find("team").Single());
            var meeting = AmericanSounds.Decode(dict.Find("meeting").Single());
            Must(maybe.Ipa == "/ˈmeɪbi/" && maybe.Beats.SequenceEqual(new[] { "mei", "bi" }) &&
                maybe.Stresses.SequenceEqual(new[] { 1, 0 }), "Maybe spelling or stress was lost.");
            Must(team.Ipa == "/tiːm/" && team.Beats.Single() == "ti[m]" && team.Tip.Contains("双唇"), "Final consonant hint failed.");
            Must(meeting.Beats.SequenceEqual(new[] { "mi", "ting" }), "Nasal ending not expressed in pinyin.");
            Must(AmericanSounds.Decode("R AY1").Beats.Single() == "r＋ai" && AmericanSounds.Decode("JH IY1").Beats.Single() == "ji" &&
                AmericanSounds.Decode(dict.Find("shh").Single()).Ipa == "/ʃ/", "Unfamiliar initials or vowel-less interjections failed.");
            Must(dict.Find("read").Length == 2 && dict.Find("U.S.").Single() == dict.Find("US").Single() &&
                dict.Find("US").Single() != dict.Find("us")[0], "Heteronyms or abbreviations were collapsed.");
            Must(dict.Find("you’re").Length > 0 && dict.Find("state‑of‑the‑art").Length > 0 &&
                dict.Find("Brinovia").Length == 0, "Punctuation normalization or misses failed.");
            Must(AmericanSounds.Decode("R BAD") == null && AmericanSounds.Decode("EH3") == null &&
                AmericanSounds.Decode("S1 AH0") == null && AmericanSounds.Decode("EH10") == null, "Invalid phones accepted.");
            Console.WriteLine("PASS  embedded dictionary, US IPA, pinyin syllables and stress, abbreviations and contractions");
        }
        private static void PointAt(Run run, bool leave = false)
        {
            run.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) {
                RoutedEvent = leave ? Mouse.MouseLeaveEvent : Mouse.MouseEnterEvent });
        }
        private static async Task CheckWordGuide(Window w, Fixture server, string dir)
        {
            var output = (TextBlock)w.FindName("Spoken");
            var input = (TextBox)w.FindName("Input");
            var submit = (Button)w.FindName("Translate");
            var bar = (Border)w.FindName("ReadingBar");
            var ipa = (TextBlock)w.FindName("ReadingIpa"); var beats = (TextBlock)w.FindName("ReadingBeats");
            var tip = (TextBlock)w.FindName("ReadingTip");
            string draft = input.Text;
            input.Text = "逐词读音"; input.Text += "测试"; Press(submit);
            Must(bar.Visibility == Visibility.Collapsed, "Stale word bar after submission.");
            await Until(() => bar.IsVisible && output.Text == Fixture.GuideSentence, "new result with preserved whitespace", server);
            input.Text = draft;
            var runs = output.Inlines.OfType<Run>().Where(r => r.Tag is int).ToArray();
            var maybe = runs.First(r => r.Text == "Maybe");
            var team = runs.First(r => r.Text == "team");
            var read = runs.Where(r => r.Text == "read").ToArray();
            Must(read.Length == 2 && runs.Any(r => r.Text == "I’ll") && runs.Any(r => r.Text == "Café") &&
                runs.Any(r => r.Text == "U.S.") && runs.Any(r => r.Text == "state‑of‑the‑art"), "English hit targets were split.");
            w.UpdateLayout();
            var glyph = maybe.ContentStart.GetCharacterRect(LogicalDirection.Forward);
            Must(Object.ReferenceEquals(maybe, output.InputHitTest(new Point(glyph.Left + 3, glyph.Top + glyph.Height / 2))),
                "The translated glyph does not receive the real mouse hit.");
            FocusManager.SetFocusedElement(w, input);
            var focus = FocusManager.GetFocusedElement(w);
            PointAt(maybe);
            await Until(() => ipa.Text == "/ˈmeɪbi/", "offline hover", server);
            Must(beats.Inlines.OfType<Run>().Any(r => r.Text == "mei" && r.FontWeight == FontWeights.Bold), "Primary stress not visible.");
            PointAt(team);
            Must(ipa.Text == "/tiːm/" && beats.Inlines.OfType<Run>().Any(r => r.Text == "ti[m]") && server.WordRequests == 0,
                "Offline team reading: " + ipa.Text + " | " + beats.Text + " | requests " + server.WordRequests);
            PointAt(read[0]); PointAt(read[0], true);
            await Task.Delay(390);
            Must(server.WordRequests == 0, "Passing over a word triggered a remote lookup.");
            PointAt(read[0]);
            await Until(() => server.WordRequests == 1, "context lookup started", server);
            PointAt(team);
            await Task.Delay(400);
            Must(ipa.Text == "/tiːm/", "Late pronunciation replaced a newer word.");
            PointAt(read[0]);
            await Until(() => ipa.Text == "/ɹɛd/", "past-tense read", server);
            PointAt(read[1]);
            await Until(() => ipa.Text == "/ɹiːd/", "present-tense read", server);
            int count = server.WordRequests;
            PointAt(read[0]);
            Must(ipa.Text == "/ɹɛd/" && server.WordRequests == count, "Same occurrence charged twice or cached by spelling.");
            PointAt(runs.First(r => r.Text == "Brinovia"));
            await Until(() => tip.Text.Contains("估读") && ipa.Text.StartsWith("/"), "estimated proper name", server);
            var unknown = runs.First(r => r.Text == "Unverifix");
            PointAt(unknown);
            await Until(() => tip.Text.Contains("重试") && ipa.Text == "", "malformed remote pronunciation", server);
            Must(output.Text == Fixture.GuideSentence, "Hover changed translated wording or whitespace: " + Json.Encode(output.Text));
            Must(input.Text == draft, "Hover changed the current draft.");
            Must(focus == FocusManager.GetFocusedElement(w), "Hover moved logical focus out of the input.");
            PointAt(team);
            Snap(w, Path.Combine(dir, "pronunciation.png"));
            double width = w.Width, height = w.Height;
            w.Width = 450; w.Height = 485;
            w.UpdateLayout();
            Snap(w, Path.Combine(dir, "pronunciation-small.png"));
            var viewport = (ScrollViewer)w.FindName("SpokenScroll");
            Must(viewport.ViewportHeight >= 26 && bar.ActualHeight >= 70,
                "Compact layout heights: viewport " + viewport.ViewportHeight + ", bar " + bar.ActualHeight + ", window " + w.ActualHeight);
            w.Width = width; w.Height = height;
            count = server.WordRequests;
            unknown.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) {
                RoutedEvent = ContentElement.MouseLeftButtonDownEvent });
            await Until(() => server.WordRequests == count + 1, "click to retry", server);
            input.Text = "恢复示例"; Press(submit);
            await Until(() => output.Text == Fixture.Written && bar.IsVisible, "replace while looking up a word", server);
            await Task.Delay(250);
            Must(((ScrollViewer)w.FindName("ReadingDetails")).Visibility == Visibility.Collapsed, "Old lookup leaked into a new result.");
            input.Text = draft;
            Console.WriteLine("PASS  real glyph hit, silent hover, unchanged input, occurrence-aware lookups, dwell, cache, failure/retry, stale requests and 450 x 485 layout");
        }
    }
}
