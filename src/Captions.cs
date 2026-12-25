using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Collections;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows.Threading;
using System.Text.RegularExpressions;
using System.Threading;

namespace Huiyi
{
    internal sealed class CaptionRow : INotifyPropertyChanged
    {
        private string english = "", chinese = "", state = "";
        private bool retry;
        internal DateTime At = DateTime.UtcNow;
        internal int Channel = -1;
        internal bool IsPreview;
        internal object Conversation;
        internal bool IncludeContext;
        public bool IsQuestion { get; internal set; }
        internal object PlaybackRun;
        internal SpeechStart MicSound;
        public bool CanFocus { get { return !IsPreview && !String.IsNullOrWhiteSpace(English); } }
        public string Label { get; internal set; }
        public string Time { get { return At.ToLocalTime().ToString("HH:mm:ss"); } }
        public string Accent { get; internal set; }
        public string English { get { return english; } set { if (english != value) { english = value; Changed("English"); } } }
        public string Chinese { get { return chinese; } set { if (chinese != value) { chinese = value; Changed("Chinese"); } } }
        public string State { get { return state; } set { if (state != value) { state = value; Changed("State"); } } }
        public bool Retry { get { return retry; } set { if (retry != value) { retry = value; Changed("Retry"); } } }
        internal string Context = "";
        internal Provider Service;
        internal CancellationTokenSource Work;
        public CaptionRow() { Label = ""; Accent = "#526D7E"; }
        public event PropertyChangedEventHandler PropertyChanged;
        private void Changed(string name)
        {
            var handler = PropertyChanged;
            if (handler != null) handler(this, new PropertyChangedEventArgs(name));
        }
    }

    internal sealed class CaptionCue
    {
        internal string English, Chinese;
        internal bool? Question;
    }

    internal sealed class CaptionBatch
    {
        internal readonly List<CaptionCue> Cues = new List<CaptionCue>();
        internal string Tail = "";
        // Keep contractions, currencies and decimal/time separators meaningful when aligning captions.
        private static readonly Regex Word = new Regex(@"[\p{L}\p{Nd}]+(?:['’][\p{L}]+|(?<=\d)[.,:/-](?=\d)\d+)*|[\p{Sc}%]", RegexOptions.Compiled);
        private static readonly Regex HangingClause = new Regex(@"\b(?:and|or|but|so|because|then)\s+(?:we|I|you|he|she|they|it)(?:['’](?:ll|re|ve|d)|\s+(?:will|would|can|could|should|might))\s*[.,…—-]*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static string Key(Match word) { return word.Value.Replace('’', '\''); }
        internal static int WordCount(string text) { return Word.Matches(text).Count; }
        private static readonly Regex OpenEnding = new Regex(@"\b(?:the|and|because|unless|whether|so that|in order to|would like to|going to)\s*[,.:…—-]*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        internal static bool Incomplete(string speech)
        {
            return HangingClause.IsMatch(speech) || (OpenEnding.IsMatch(speech) && WordCount(speech) >= 3);
        }
        internal static string[] EchoWords(string s)
        {
            return Word.Matches(s).Cast<Match>().Select(w => Key(w).ToLowerInvariant()).ToArray();
        }
        internal static string AfterWords(string s, int count) { return s.Substring(Word.Matches(s)[count].Index); }
        internal static bool TryRead(string speech, string json, bool finish, out CaptionBatch result)
        {
            result = new CaptionBatch();
            try
            {
                var data = Json.Read(json);
                object entries;
                if (data == null || !data.TryGetValue("captions", out entries) || !(entries is IList)) return false;
                var source = Word.Matches(speech);
                int pos = 0;
                foreach (object entry in (IList)entries)
                {
                    var obj = entry as Dictionary<string, object>;
                    string english = Json.Str(obj, "english").Trim(), chinese = Json.Str(obj, "chinese").Trim();
                    var words = Word.Matches(english);
                    if (words.Count == 0 || chinese.Length == 0) return false;
                    int before = pos;
                    foreach (Match word in words)
                    {
                        if (pos >= source.Count || !String.Equals(Key(word), Key(source[pos]), StringComparison.OrdinalIgnoreCase)) return false;
                        pos++;
                    }
                    if (!finish && pos == source.Count && Incomplete(english)) { pos = before; break; }
                    object flag;
                    bool? question = obj.TryGetValue("question", out flag) && flag is bool ? (bool?)flag : null;
                    result.Cues.Add(new CaptionCue { English = english, Chinese = chinese, Question = question });
                }
                // Recover the unsaid ending locally. The model cannot drop or rewrite words from this suffix.
                if (pos < source.Count) result.Tail = pos == 0 ? speech : speech.Substring(source[pos].Index);
                return !finish || result.Tail.Length == 0;
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
        }
    }

    internal sealed class CaptionSession
    {
        private sealed class Turn
        {
            internal string Id, Previous = "", Text = "", Error;
            internal bool Ordered, Final;
            internal long Order;
            internal SpeechStart Sound;
            internal bool Registered;
            internal DateTime At = DateTime.UtcNow;
        }
        private readonly List<Turn> pending = new List<Turn>();
        private readonly Dictionary<string, Turn> byId = new Dictionary<string, Turn>();
        private readonly HashSet<string> retired = new HashSet<string>();
        private readonly Queue<string> context = new Queue<string>();
        private readonly ObservableCollection<CaptionRow> rows;
        private readonly Func<string, string, bool, CancellationToken, Task<CaptionBatch>> interpret;
        private readonly CancellationToken lifetime;
        private readonly Provider service;
        private readonly LiveFeed feed;
        private readonly EchoGuard echo;
        private readonly bool checkMic;
        private DateTime carryAt;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly DispatcherTimer idle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        private readonly TaskCompletionSource<bool> drained = new TaskCompletionSource<bool>();
        private CaptionRow preview;
        private string carry = "";
        private long carrySince, lastVoice;
        private bool busy, ending, expired;

        public CaptionSession(ObservableCollection<CaptionRow> rows, Func<string,string,bool,CancellationToken,Task<CaptionBatch>> interpret,
            CancellationToken lifetime, Provider service = Provider.OpenAI, LiveFeed feed = null)
        {
            this.rows = rows; this.interpret = interpret; this.lifetime = lifetime; this.service = service;
            this.feed = feed;
            if (feed != null && feed.Echo != null)
            {
                echo = feed.Echo.Captions;
                checkMic = feed.Source.Microphone;
            }
            idle.Tick += delegate {
                if (lifetime.IsCancellationRequested) { idle.Stop(); return; }
                long now = clock.ElapsedMilliseconds;
                if (now - carrySince < 1800 || (now - carrySince < 8500 &&
                    (now - lastVoice < 1400 || pending.Any(x => !x.Final)))) return;
                expired = true; idle.Stop(); Pump();
            };
        }
        public void HeardSpeech() { lastVoice = clock.ElapsedMilliseconds; }
        public void Accept(TurnEvent evt)
        {
            if (ending || retired.Contains(evt.Id)) return;
            Turn b;
            if (!byId.TryGetValue(evt.Id, out b))
            {
                b = new Turn { Id = evt.Id };
                byId.Add(evt.Id, b); pending.Add(b);
            }
            if (evt.Kind == "order")
            {
                if (b.Ordered) return;
                if (feed != null)
                {
                    var start = feed.NextStart();
                    b.At = start.At; b.Order = start.Order; b.Sound = start;
                }
                b.Ordered = true; b.Previous = evt.Previous ?? "";
                pending.Remove(b);
                int parent = pending.FindIndex(x => x.Id == b.Previous);
                int insert = parent >= 0 ? parent + 1 : pending.FindIndex(x => x.Previous == b.Id || !x.Ordered);
                pending.Insert(insert < 0 ? pending.Count : insert, b);
            }
            else if (!b.Final)
            {
                if (evt.Kind == "failed") { b.Final = true; b.Error = "这段语音转写失败。" + evt.Text; }
                else if (evt.Kind == "final") { b.Final = true; b.Text = evt.Text ?? ""; }
                else { b.Text += evt.Text; HeardSpeech(); }
            }
            if (echo != null && !checkMic && b.Ordered && b.Final && !b.Registered)
            {
                b.Registered = true;
                echo.Remember(b.Sound, b.Text, rows);
            }
            Render();
            Pump();
        }
        private bool PreviewAllowed(Turn turn)
        {
            if (!checkMic || turn.Error != null) return true;
            var sound = turn.Sound;
            if (sound == null) feed.Starts.TryPeek(out sound);
            return !EchoGuard.Candidate(sound);
        }
        private void Render()
        {
            var shown = pending.Where(x => x.Text.Trim().Length > 0 && PreviewAllowed(x)).ToList();
            string visible = String.Join(" ", new[] { carry }.Concat(shown.Select(x => x.Text.Trim())).Where(s => s.Length > 0));
            if (visible.Length == 0)
            {
                if (preview != null) { rows.Remove(preview); preview = null; }
                return;
            }
            DateTime at = carry.Length > 0 ? carryAt : shown[0].At;
            if (preview != null && preview.At != at) { rows.Remove(preview); preview = null; }
            if (preview == null)
            {
                preview = new CaptionRow { IsPreview = true, English = visible };
                Publish(preview, at);
            }
            preview.English = visible;
            preview.State = busy ? "正在整理句意…" : carry.Length > 0 ? "等待后半句…" : "正在识别…";
        }
        private void Publish(CaptionRow row, DateTime at, SpeechStart micSound = null, bool? question = null)
        {
            row.At = at;
            if (feed != null)
            {
                row.Channel = feed.Index;
                row.Service = service;
                row.Conversation = feed.Timeline;
                row.IncludeContext = feed.Choice.Context;
                row.IsQuestion = row.CanFocus && (row.State.Length == 0 || row.Retry) &&
                    feed.Choice.Ask && (question ?? MeetingReplies.LooksLikeQuestion(row.English));
                row.Label = feed.Label;
                row.Accent = feed.Choice.Role == LiveRole.Self ? "#11664E" :
                    feed.Choice.Role == LiveRole.Other ? "#405E96" : "#805A27";
                if (checkMic && EchoGuard.Candidate(micSound) && !row.IsPreview && row.State.Length == 0)
                {
                    if (echo.Matches(micSound, row.English)) return;
                    row.PlaybackRun = echo.Run;
                    row.MicSound = micSound;
                }
            }
            int i = rows.Count;
            while (i > 0 && (rows[i - 1].At > at ||
                (rows[i - 1].At == at && rows[i - 1] == preview))) i--;
            rows.Insert(i, row);
        }
        private string Earlier()
        {
            string text = String.Join(" ", context);
            return text.Length <= 600 ? text : text.Substring(text.Length - 600);
        }
        private void Remove(Turn b)
        {
            pending.Remove(b); byId.Remove(b.Id); retired.Add(b.Id);
        }
        private List<Turn> Ready()
        {
            var list = new List<Turn>();
            int length = carry.Length;
            string last = "";
            foreach (var b in pending)
            {
                if (!b.Final || b.Error != null) break;
                if (!ending && (!b.Ordered || (b.Previous.Length > 0 && b.Previous != last && !retired.Contains(b.Previous)))) break;
                if (list.Count > 0 && feed != null)
                {
                    // Batch consecutive segments for interpretation, but keep exact ASR rows
                    // and potential echo matches independent. Never cross the other speaker.
                    var prior = list[list.Count - 1];
                    if (!feed.Choice.Translate || EchoGuard.Candidate(prior.Sound) || EchoGuard.Candidate(b.Sound) ||
                        (b.Order > 0 && b.Order != prior.Order + 1)) break;
                }
                list.Add(b); last = b.Id; length += b.Text.Length;
                if (length >= 900) break;
            }
            return list;
        }
        private async void Pump()
        {
            if (busy || lifetime.IsCancellationRequested) return;
            busy = true;
            try
            {
                while (!lifetime.IsCancellationRequested)
                {
                    var head = pending.FirstOrDefault();
                    bool gap = head != null && (head.Error != null || (ending && !head.Final));
                    if (gap && carry.Length == 0)
                    {
                        Publish(new CaptionRow { English = head.Text, State = head.Error ?? "收音已结束，这段英文未获最终确认。" }, head.At);
                        Remove(head); context.Clear(); Render();
                        continue;
                    }
                    var take = Ready();
                    bool finish = ending || expired || gap || carry.Length >= 1000;
                    if (take.Count == 0 && (carry.Length == 0 || !finish)) break;
                    DateTime at = carry.Length > 0 ? carryAt : take[0].At;
                    int carriedWords = CaptionBatch.WordCount(carry);
                    SpeechStart micSound = checkMic && take.Count == 1 ? take[0].Sound : null;
                    if (EchoGuard.Candidate(micSound))
                    {
                        bool duplicate = await echo.CheckAsync(micSound, head.Text, lifetime);
                        if (lifetime.IsCancellationRequested) break;
                        if (pending.FirstOrDefault() != head) continue;
                        if (duplicate) { Remove(head); Render(); continue; }
                        string reply = echo.ReplyOnly(micSound, head.Text);
                        if (reply != head.Text) { head.Text = reply; micSound = null; }
                    }
                    string speech = String.Join(" ", new[] { carry }.Concat(take.Select(x => x.Text.Trim())).Where(s => s.Length > 0));
                    string earlier = Earlier();
                    CaptionBatch batch = null;
                    Exception failure = null;
                    if (speech.Length > 0)
                    {
                        Render();
                        try
                        {
                            if (feed != null && !feed.Choice.Translate)
                            {
                                batch = new CaptionBatch();
                                if (!finish && CaptionBatch.Incomplete(speech)) batch.Tail = speech;
                                else batch.Cues.Add(new CaptionCue { English = speech, Chinese = "" });
                            }
                            else batch = await interpret(speech, earlier, finish, lifetime);
                        }
                        catch (Exception ex) { failure = ex; }
                    }
                    if (lifetime.IsCancellationRequested) break;
                    // An acknowledgement can reorder not-yet-published turns while the request is in flight.
                    if (!pending.Take(take.Count).SequenceEqual(take)) continue;
                    foreach (var b in take) Remove(b);
                    carry = ""; expired = false;
                    if (failure != null)
                    {
                        Publish(new CaptionRow { English = speech, Context = earlier, Service = service, State = MeetingError.Describe(failure), Retry = true }, at);
                        context.Enqueue(speech);
                        while (context.Count > 2) context.Dequeue();
                    }
                    else if (batch != null)
                    {
                        // Preserve the onset time of each cue even if the model combined
                        // two audio segments or finished a clause carried over from before.
                        int turnIndex = 0, spokenWords = 0, endWord = carriedWords;
                        DateTime cueAt = at;
                        Action advance = () => {
                            while (spokenWords >= endWord && turnIndex < take.Count)
                            {
                                var part = take[turnIndex++];
                                cueAt = part.At;
                                endWord += CaptionBatch.WordCount(part.Text);
                            }
                        };
                        foreach (var cue in batch.Cues)
                        {
                            advance();
                            Publish(new CaptionRow { English = cue.English, Chinese = cue.Chinese }, cueAt, micSound, cue.Question);
                            spokenWords += CaptionBatch.WordCount(cue.English);
                            context.Enqueue(cue.English);
                            while (context.Count > 2) context.Dequeue();
                        }
                        carry = batch.Tail;
                        advance();
                        carryAt = cueAt;
                        carrySince = clock.ElapsedMilliseconds;
                    }
                    Render();
                }
            }
            finally
            {
                busy = false;
                Render();
                if (carry.Length > 0 && !ending && !lifetime.IsCancellationRequested) idle.Start();
                else idle.Stop();
                if (lifetime.IsCancellationRequested || (ending && pending.Count == 0 && carry.Length == 0)) drained.TrySetResult(true);
            }
        }
        public Task EndSession()
        {
            ending = true; idle.Stop(); Pump();
            if (lifetime.IsCancellationRequested) drained.TrySetResult(true);
            return drained.Task;
        }
    }
}
