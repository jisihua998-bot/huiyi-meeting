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
        internal object PlaybackRun;
        internal bool MicLeak;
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
    }

    internal sealed class CaptionBatch
    {
        internal readonly List<CaptionCue> Cues = new List<CaptionCue>();
        internal string Tail = "";
        // Keep contractions, currencies and decimal/time separators meaningful when aligning captions.
        private static readonly Regex Word = new Regex(@"[\p{L}\p{Nd}]+(?:['’][\p{L}]+|(?<=\d)[.,:/-](?=\d)\d+)*|[\p{Sc}%]", RegexOptions.Compiled);
        private static readonly Regex HangingClause = new Regex(@"\b(?:and|or|but|so|because|then)\s+(?:we|I|you|he|she|they|it)(?:['’](?:ll|re|ve|d)|\s+(?:will|would|can|could|should|might))\s*[.,…—-]*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static string Key(Match word) { return word.Value.Replace('’', '\''); }
        internal static bool SamePhrase(string a, string b)
        {
            var first = Word.Matches(a);
            return first.Count >= 4 && first.Cast<Match>().Select(Key).SequenceEqual(
                Word.Matches(b).Cast<Match>().Select(Key), StringComparer.OrdinalIgnoreCase);
        }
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
                    if (!finish && pos == source.Count && HangingClause.IsMatch(english)) { pos = before; break; }
                    result.Cues.Add(new CaptionCue { English = english, Chinese = chinese });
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
            internal bool MicLeak;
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
            idle.Tick += delegate {
                if (lifetime.IsCancellationRequested) { idle.Stop(); return; }
                long now = clock.ElapsedMilliseconds;
                if (now - carrySince < 1800 || (now - lastVoice < 1400 && now - carrySince < 8500)) return;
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
                    b.At = start.At; b.MicLeak = start.HasPlayback;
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
            Render();
            Pump();
        }
        private void Render()
        {
            string visible = String.Join(" ", new[] { carry }.Concat(pending.Select(x => x.Text.Trim())).Where(s => s.Length > 0));
            if (visible.Length == 0)
            {
                if (preview != null) { rows.Remove(preview); preview = null; }
                return;
            }
            DateTime at = carry.Length > 0 ? carryAt : pending.First(x => x.Text.Trim().Length > 0).At;
            if (preview != null && preview.At != at) { rows.Remove(preview); preview = null; }
            if (preview == null)
            {
                preview = new CaptionRow { IsPreview = true, English = visible };
                Publish(preview, at);
            }
            preview.English = visible;
            preview.State = busy ? "正在整理句意…" : carry.Length > 0 ? "等待后半句…" : "正在识别…";
        }
        private void Publish(CaptionRow row, DateTime at, bool micLeak = false)
        {
            row.At = at;
            if (feed != null)
            {
                row.Channel = feed.Index;
                row.Label = feed.Label;
                row.Accent = feed.Choice.Role == LiveRole.Self ? "#11664E" :
                    feed.Choice.Role == LiveRole.Other ? "#405E96" : "#805A27";
                if (feed.Echo != null && !row.IsPreview && row.State.Length == 0)
                {
                    row.PlaybackRun = feed.Echo.Run;
                    row.MicLeak = micLeak;
                    // Preserve an intentional repeat. Only fold near-simultaneous matching speech
                    // when the microphone waveform also contained sustained playback energy.
                    for (int j = rows.Count - 1; j >= 0; j--)
                    {
                        var other = rows[j];
                        double delta = (at - other.At).TotalMilliseconds;
                        if (delta > 550) break;
                        if (delta < -550 || other.Channel == row.Channel || other.PlaybackRun != row.PlaybackRun ||
                            !(other.MicLeak || row.MicLeak) || !CaptionBatch.SamePhrase(other.English, row.English)) continue;
                        var speaker = row.MicLeak ? other : row;
                        var mic = row.MicLeak ? row : other;
                        if (speaker.Chinese.Length == 0 && mic.Chinese.Length > 0) continue;
                        if (row.MicLeak) return;
                        rows.RemoveAt(j);
                        break;
                    }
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
                list.Add(b); last = b.Id; length += b.Text.Length;
                if (feed != null || length >= 900) break;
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
                    bool micLeak = carry.Length == 0 && take.Count == 1 && take[0].MicLeak;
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
                                batch.Cues.Add(new CaptionCue { English = speech, Chinese = "" });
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
                        foreach (var cue in batch.Cues)
                        {
                            Publish(new CaptionRow { English = cue.English, Chinese = cue.Chinese }, at, micLeak);
                            context.Enqueue(cue.English);
                            while (context.Count > 2) context.Dequeue();
                        }
                        carry = batch.Tail;
                        carryAt = batch.Cues.Count > 0 && take.Count > 0 ? take.Last().At : at;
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
