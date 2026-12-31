using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace Huiyi
{
    internal sealed class WordGuide
    {
        // Keep apostrophes, compound words, dotted initialisms and common technical spellings together.
        private static readonly Regex Words = new Regex(
            @"(?:[A-Za-z]\.){2,}[A-Za-z]?|[\p{L}\p{Nd}][\p{L}\p{M}\p{Nd}]*(?:['’‐‑-][\p{L}\p{Nd}][\p{L}\p{M}\p{Nd}]*)*(?:\+\+|#)?",
            RegexOptions.CultureInvariant);
        private static readonly Brush Highlight = new SolidColorBrush(Color.FromRgb(0xCB, 0xE4, 0xD6));
        private readonly TextBlock output, prompt, selectedWord, ipa, beats, tip;
        private readonly Border bar;
        private readonly ScrollViewer details;
        private readonly Preferences settings;
        private readonly Translator translator;
        private readonly Task<PronouncingDictionary> dictionary;
        // A heteronym can occur twice with different sounds in the same sentence.
        private readonly Dictionary<int, WordReading> readings = new Dictionary<int, WordReading>();
        private CancellationTokenSource pending;
        private Run active;
        private string termHint="";
        private bool waitingForHover;
        private Provider sentenceProvider;
        internal string Sentence { get; private set; }

        internal WordGuide(Window window, Preferences settings, Translator translator)
        {
            this.settings = settings;
            this.translator = translator;
            output = (TextBlock)window.FindName("Spoken");
            bar = (Border)window.FindName("ReadingBar");
            details = (ScrollViewer)window.FindName("ReadingDetails");
            prompt = (TextBlock)window.FindName("ReadingPrompt");
            selectedWord = (TextBlock)window.FindName("ReadingWord");
            ipa = (TextBlock)window.FindName("ReadingIpa");
            beats = (TextBlock)window.FindName("ReadingBeats");
            tip = (TextBlock)window.FindName("ReadingTip");
            dictionary = PronouncingDictionary.Load();
            Sentence = "";
        }
        private void Cancel()
        {
            var work = pending;
            pending = null;
            waitingForHover = false;
            if (work != null) work.Cancel();
        }
        internal void CancelLookup()
        {
            if (pending == null) return;
            Cancel();
            if (active != null) active.ClearValue(TextElement.BackgroundProperty);
            active = null;
            details.Visibility = Visibility.Collapsed;
            prompt.Visibility = Visibility.Visible;
        }
        internal void Reset()
        {
            Cancel();
            active = null;
            readings.Clear();
            Sentence = "";
            bar.Visibility = Visibility.Collapsed;
            details.Visibility = Visibility.Collapsed;
            prompt.Visibility = Visibility.Visible;
            output.Inlines.Clear();
        }
        internal void SetSentence(string sentence)
        {
            Reset();
            Sentence = sentence;
            sentenceProvider = settings.Selected;
            int cursor = 0;
            foreach (Match match in Words.Matches(sentence))
            {
                if (!match.Value.Any(c => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= 'À' && c <= 'ɏ'))) continue;
                if (match.Index > cursor) output.Inlines.Add(new Run(sentence.Substring(cursor, match.Index - cursor)));
                var run = new Run(match.Value) { Tag = match.Index, Cursor = Cursors.Hand, Focusable = false };
                run.MouseEnter += Enter;
                run.MouseLeave += Leave;
                run.MouseLeftButtonDown += Click;
                output.Inlines.Add(run);
                cursor = match.Index + match.Length;
            }
            if (cursor < sentence.Length) output.Inlines.Add(new Run(sentence.Substring(cursor)));
            if (cursor > 0) bar.Visibility = Visibility.Visible;
        }
        private void Enter(object sender, MouseEventArgs e) { Select((Run)sender, false); }
        private void Click(object sender, MouseButtonEventArgs e) { e.Handled = true; Select((Run)sender, true); }
        private void Leave(object sender, MouseEventArgs e)
        {
            if (sender != active || !waitingForHover) return;
            Cancel();
            active.ClearValue(TextElement.BackgroundProperty);
            active = null;
            details.Visibility = Visibility.Collapsed;
            prompt.Visibility = Visibility.Visible;
        }
        private void Message(string message)
        {
            ipa.Text = "";
            beats.Inlines.Clear();
            beats.Visibility = Visibility.Collapsed;
            tip.Text = termHint + message;
        }
        private void Display(WordReading reading, string note)
        {
            ipa.Text = reading.Ipa;
            beats.Inlines.Clear();
            beats.Visibility = Visibility.Visible;
            beats.Inlines.Add(new Run("拼音近读   ") { FontSize = 12, Foreground = tip.Foreground });
            for (int i = 0; i < reading.Beats.Count; i++)
            {
                if (i > 0) beats.Inlines.Add(new Run(" · ") { Foreground = tip.Foreground });
                beats.Inlines.Add(new Run(reading.Beats[i]) { FontWeight = reading.Stresses[i] == 1 ? FontWeights.Bold : FontWeights.Normal });
            }
            tip.Text = termHint+String.Join(" ", new[] { note, reading.Estimated ? "估读。" : "", reading.Tip }.Where(x => !String.IsNullOrEmpty(x)));
        }
        private async void Select(Run run, bool click)
        {
            if (run.Parent != output || Sentence.Length == 0) return;
            int offset = (int)run.Tag;
            var profile = settings.Active;
            if (run == active && (readings.ContainsKey(offset) || (pending != null && !(click && waitingForHover)))) return;
            Cancel();
            if (active != null) active.ClearValue(TextElement.BackgroundProperty);
            active = run;
            string term=translator.Bank==null ? "" : translator.Bank.Reading(Sentence,offset);
            termHint=term.Length==0 ? "" : "术语库  "+term+"　";
            active.Background = Highlight;
            selectedWord.Text = run.Text;
            prompt.Visibility = Visibility.Collapsed;
            details.Visibility = Visibility.Visible;
            details.ScrollToTop();
            WordReading result;
            if (readings.TryGetValue(offset, out result)) { Display(result, ""); return; }
            Message("正在查读音…");
            var work = new CancellationTokenSource();
            pending = work;
            waitingForHover = !click;
            string[] options = new string[0];
            try
            {
                var lexicon = await dictionary;
                if (pending != work) return;
                options = lexicon.Find(run.Text);
                if (options.Length == 1) result = AmericanSounds.Decode(options[0]);
                else
                {
                    if (!click && sentenceProvider != profile.Service)
                    {
                        Message("服务已切换。点击单词可将附近英文发给 " + profile.Service + " 查读音。");
                        return;
                    }
                    if (!click) await Task.Delay(320, work.Token);
                    if (pending != work) return;
                    waitingForHover = false;
                    Message(options.Length == 0 ? "正在查询这个词的读音…" : "正在按这句话确认读音…");
                    int start = Math.Max(0, offset - 240);
                    int end = offset + run.Text.Length;
                    result = await translator.PronounceAsync(profile, run.Text,
                        Sentence.Substring(start, offset - start), Sentence.Substring(end, Math.Min(240, Sentence.Length - end)), options, work.Token);
                }
                if (pending != work) return;
                if (result != null) { readings[offset] = result; Display(result, ""); }
                else Fallback(options, "读音尚未确认。");
            }
            catch (Exception ex)
            {
                if (pending == work) Fallback(options, MeetingError.Describe(ex));
            }
            finally
            {
                if (pending == work) { pending = null; waitingForHover = false; }
                work.Dispose();
            }
        }
        private void Fallback(string[] options, string reason)
        {
            var first = options.Length > 0 ? AmericanSounds.Decode(options[0]) : null;
            if (first == null) Message(reason + " 点这个词可重试。");
            else Display(first, "词典候选，本句读音待确认。" + (reason == "读音尚未确认。" ? "" : reason) + " 点词可重试。");
        }
    }
}
