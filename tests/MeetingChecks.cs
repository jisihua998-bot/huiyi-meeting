using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Huiyi
{
    internal static partial class Checks
    {
        private static MeetingTranscript ExampleTranscript(int count)
        {
            var turns = Enumerable.Range(1,count).Select(i => new MeetingTurn {Id = "T" + i.ToString("D6"), Track = "mic",
                StartMs = i, EndMs = i + 1, Text = "Test agenda " + i, Speaker = "mic:one"}).ToList();
            return new MeetingTranscript {Revision = 1, Engine = "test", Turns = turns,
                Speakers = new List<MeetingSpeaker> { new MeetingSpeaker {Id = "mic:one", Name = "Alex"} }};
        }

        private sealed class MinutesFixture : HttpMessageHandler
        {
            internal int Calls;
            internal int ProofCalls;
            internal Provider Service = Provider.DeepSeek;
            internal bool AllowLast;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
            {
                bool open = Service == Provider.OpenAI;
                Must(req.RequestUri.AbsolutePath == (open ? "/open" : "/deep") && req.Headers.Authorization.Parameter == (open ? "open-fixture" : "fixture"),
                    "Meeting minutes sent to unexpected provider.");
                var body = Json.Read(await req.Content.ReadAsStringAsync());
                var input = Json.Str(body, "input");
                var instructions = Json.Str(body, "instructions");
                if (instructions.Contains("你在校对会议逐字稿"))
                {
                    ProofCalls++;
                    return MeetingResponse("{\"findings\":[]}");
                }
                Calls++;
                Must(instructions.Contains("items") && instructions.Contains("sources") && input.Contains("T000"), "Missing meeting format or evidence IDs.");
                string id = input.Contains("T000201") ? "T000201" : input.Contains("T000101") ? "T000101" : "T000001";
                string reply;
                if (instructions.Contains("你是核稿人"))
                {
                    Must(open ? !body.ContainsKey("reasoning") : Json.Str(Json.Obj(body,"reasoning"),"effort") == "high", "Wrong provider settings in minutes review.");
                    bool combined = input.Contains("T000201");
                    if (combined) Must(input.Contains("coverage") && input.Contains("T000001 Test agenda 1"),
                        "Final audit lost the original evidence for topics omitted during consolidation.");
                    var sources = combined ? new[]{"T000101","T000201"} : new[]{"T000001"};
                    var wording = combined && !instructions.Contains("上次结果") ? "ambiguous phrase" : "Verified discussion";
                    reply = Json.Encode(new {title="测试会议纪要",overview="讨论本次议程。",uncertain_terms=new[]{"ambiguous phrase"}, items=new[]{
                        new {section="议程进度",subsection="",label="阶段进展",category="topic",text=wording,owner="",due="",sources=sources}}});
                }
                else if (instructions.Contains("候选要点"))
                {
                    Must(input.Contains("Test agenda 101") && input.Contains("Test agenda 201"), "Consolidation lost original evidence.");
                    reply = Json.Encode(new {title="测试会议纪要",overview="讨论本次议程。",items=new[]{new {section="议程进度",subsection="",label="阶段进展",category="decision", text="One whole-meeting result",
                        owner="", due="", sources=new[]{"T000101","T000201"}}}});
                }
                else if (id == "T000201" && !AllowLast) reply = "Incomplete JSON {";
                else
                {
                    string source = id == "T000101" && !instructions.Contains("上次结果") ? "T999999" : id;
                    var entry = new {section="议程进度",subsection="",label="阶段进展",category="action", text="Action " + id, owner="Alex", due="", sources=new[]{source}};
                    string fence = new string((char)96,3);
                    reply = fence + "json\n" + Json.Encode(new {title="测试会议纪要",overview="讨论本次议程。",items=new[]{entry} }) + "\n" + fence;
                }
                return MeetingResponse(reply);
            }
        }
        private static HttpResponseMessage MeetingResponse(string reply)
        {
            return new HttpResponseMessage(HttpStatusCode.OK) {Content = new StringContent("data: " + Json.Encode(new {
                type="response.completed", response=new {output=new[]{new {type="message",content=new[]{new {type="output_text",text=reply}}}}}
            }) + "\n\n",Encoding.UTF8,"text/event-stream")};
        }
        private static void MigratedSettings(string root)
        {
            string dir = Path.Combine(root, "migrated-configuration"); Directory.CreateDirectory(dir);
            string path = Path.Combine(dir,"settings.json");
            var older = new Preferences(path);
            older.Save(new ApiProfile(Provider.DeepSeek,"old-test-key","old-model",true));
            string combined = Path.Combine(dir,"settings.services.json");
            var oldFormat = Json.Read(File.ReadAllText(combined)); oldFormat.Remove("unifiedVersion");
            MeetingFiles.WriteText(combined,Json.Encode(oldFormat));
            string wrapped = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes("migrated-test-key"),null,DataProtectionScope.CurrentUser));
            MeetingFiles.WriteText(Path.Combine(dir,"deepseek.json"),Json.Encode(new {protectedKey=wrapped,model="migrated-model"}));
            MeetingFiles.WriteText(Path.Combine(dir,"api-provider.json"),"{\"provider\":\"DeepSeek\"}");
            File.SetLastWriteTimeUtc(combined,DateTime.UtcNow.AddHours(-3));
            var merged = new Preferences(path); merged.Load();
            Must(merged.Selected == Provider.DeepSeek && merged.Active.Key == "migrated-test-key" && merged.Active.Model == "migrated-model",
                "Meeting-release profile lost during migration.");
            merged.Save(new ApiProfile(Provider.OpenAI));
            var reopened = new Preferences(path); reopened.Load();
            Must(reopened.Selected == Provider.OpenAI && reopened.For(Provider.DeepSeek).Key == "migrated-test-key", "Provider selection resurrected a stale settings file.");
        }
        private static void CheckMeetingAudio(string root)
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "meeting-chunks")).FullName;
            byte[] minute = new byte[60 * 48000];
            for (int i = 0; i < minute.Length; i += 2) minute[i+1] = 8;
            // A one-minute file with a natural pause still retains its surrounding context in one request.
            Array.Clear(minute, 56 * 48000, 48000);
            using (var pcm = new MemoryStream()) {
                pcm.Write(minute, 0, minute.Length);
                File.WriteAllBytes(Path.Combine(folder,"file-00000.wav"), AudioTranscription.Wave(pcm));
            }
            var first = MeetingAudioChunk.Read(folder,"file",CancellationToken.None).Single();
            Must(first.Start == 0 && first.End == 60000 && first.Wav.Length == minute.Length + 44, "One minute fragmented or trimmed incorrectly.");
            File.Copy(Path.Combine(folder,"file-00000.wav"), Path.Combine(folder,"file-00001.wav"));
            var chunks = MeetingAudioChunk.Read(folder,"file",CancellationToken.None).ToList();
            Must(chunks.Count == 2 && chunks[1].End == 120000 && chunks.All(c => c.End - c.Start <= 90000 && c.Wav.Length < 8*1024*1024),
                "Long audio lost time alignment or exceeded ASR limits.");
            byte[] silent = new byte[48000];
            using (var pcm = new MemoryStream()) { pcm.Write(silent,0,silent.Length);
                File.WriteAllBytes(Path.Combine(folder,"play-00000.wav"), AudioTranscription.Wave(pcm)); }
            Must(!MeetingAudioChunk.Read(folder,"play",CancellationToken.None).Any(),"Digital silence produced cloud input.");
        }

        private static async Task MeetingChecks(string root)
        {
            MigratedSettings(root);
            CheckMeetingAudio(root);
            await TerminologyChecks(root);
            await MeetingProviderChecks(root);
            var fixture = new MinutesFixture();
            using (var http = new HttpClient(fixture))
            using (var meeting = MeetingArchive.Create(Path.Combine(root,"records"), "QA", new[]{new MeetingTrack {Id="mic",Label="Mic"}}))
            {
                meeting.FinalizeRecording(500);
                meeting.ReplaceTranscript(ExampleTranscript(201));
                var api = new MinutesClient(new Translator(http,new Uri("https://fixture/open"),new Uri("https://fixture/deep")), 200, 100);
                var profile = new ApiProfile(Provider.DeepSeek,"fixture");
                try { await api.GenerateAsync(meeting,profile,s=>{},CancellationToken.None); throw new Exception("Invalid final batch accepted."); }
                catch (MeetingError ex) { Must(ex.Message.Contains("3 / 3"),"Failure lost batch position."); }
                Must(fixture.Calls == 5 && fixture.ProofCalls == 1 && MeetingMinutes.Load(meeting,"DeepSeek") == null
                    && File.Exists(Path.Combine(meeting.Drafts,MeetingArchive.ReviewedDraft)), "Failed minutes lost the preceding review.");
                fixture.AllowLast = true;
                var result = await api.GenerateAsync(meeting,profile,s=>{},CancellationToken.None);
                Must(fixture.Calls == 9 && result.Items.Count == 1 && result.Items[0].Text == "Verified discussion" && result.Items[0].Sources.SequenceEqual(new[]{"T000101","T000201"}),
                    "Completed batches repeated, evidence invalid, or no global synthesis.");
                result.Save(meeting);
                Must(MeetingMinutes.Load(meeting,"DeepSeek").Items.Count == 1, "Minutes did not round-trip.");
                fixture.Service = Provider.OpenAI;
                var openResult = await api.GenerateAsync(meeting,new ApiProfile(Provider.OpenAI,"open-fixture"),s=>{},CancellationToken.None);
                openResult.Save(meeting);
                Must(openResult.Title == result.Title && openResult.Items.Single().Sources.SequenceEqual(result.Items.Single().Sources)
                    && File.Exists(Path.Combine(meeting.Drafts,MeetingMinutes.DraftName("GPT"))), "Long OpenAI minutes lost an agenda section or its evidence.");
                meeting.ReplaceTranscript(ExampleTranscript(2));
                Must(meeting.Transcript.Revision == result.TranscriptRevision + 1 && Directory.GetFiles(Path.Combine(meeting.Folder,"历次转写"),"transcript.json",SearchOption.AllDirectories).Length == 1,
                    "Replacing a transcript lost the previous revision.");
            }
            var prefs = new Preferences(Path.Combine(root,"timer-settings.json"));
            prefs.Save(new ApiProfile(Provider.DeepSeek,"fixture"));
            var uiFixture = new MinutesFixture();
            var uiHttp = new HttpClient(uiFixture);
            int rawCalls = 0;
            var local = LocalSpeechWorker.Installed();
            WaveCapture capture = (source,format,packet,ready,cancel) => {
                byte[] header = {1,0,1,0,128,62,0,0,0,125,0,0,2,0,16,0};
                format(new WaveFormat(header)); ready(); cancel.WaitHandle.WaitOne();
            };
            var desk = new MeetingDesk(prefs,Path.Combine(root,"timer"),capture,
                (archive,progress,cancel)=>Task.FromResult(ExampleTranscript(1)),
                new MinutesClient(new Translator(uiHttp,new Uri("https://fixture/open"),new Uri("https://fixture/deep"))),
                (w,s)=>false,local, (archive,profile,progress,cancel)=>{
                    Must(profile.Service == uiFixture.Service && profile.EffectiveKey == (profile.Service==Provider.OpenAI ? "open-fixture" : "fixture"),
                        "Recording routed through the wrong speech service.");
                    rawCalls++;
                    var fresh=ExampleTranscript(1); fresh.Engine=CloudMeetingTranscriber.EngineName(profile.Service);
                    fresh.Turns[0].Text = "Fresh original audio transcript.";
                    return Task.FromResult(fresh);
                });
            var window = desk.Window;
            window.WindowStartupLocation = WindowStartupLocation.Manual; window.Left = -15000; window.Top = -15000;
            window.ShowInTaskbar = false; window.ShowActivated = false; window.Show();
            try
            {
                var button = (Button)window.FindName("Record");
                var time = (TextBlock)window.FindName("RecordTime");
                var speech = (ComboBox)window.FindName("SpeechChoice");
                string newRoot = Directory.CreateDirectory(Path.Combine(root,"timer-alternate")).FullName;
                MeetingLibraries.SetDefault(Path.Combine(root,"timer"), newRoot);
                Must(speech.SelectedIndex == 1, "Configured DeepSeek did not offer original audio.");
                speech.SelectedIndex = 0;
                ((ComboBox)window.FindName("PlaybackInput")).SelectedIndex = 0;
                Press(button);
                await Task.Delay(1500);
                Must(time.Text != "00:00:00" && (string)button.Content == "结束录音", "Recording timer did not tick while recording.");
                Must(!((Button)window.FindName("MeetingList")).IsEnabled && MeetingArchive.List(newRoot).Count == 1,
                    "The recorder ignored a new location or left management enabled while recording.");
                Snap(window, Path.Combine(root,"meeting-recording.png"));
                Press(button);
                for (int i=0;i<100 && !((Button)window.FindName("Summarize")).IsEnabled;i++) await Task.Delay(30);
                var stopped = time.Text;
                await Task.Delay(1100);
                Must(time.Text == stopped && stopped != "00:00:00" && (string)button.Content == "开始录音"
                    && ((Button)window.FindName("Summarize")).IsEnabled, "Stop did not retain elapsed time and the transcript.");
                Snap(window, Path.Combine(root,"meeting-finished.png"));
                var manage = window.Dispatcher.InvokeAsync(new Func<Task>(async () => {
                    var list = Application.Current.Windows.OfType<Window>().First(w => w.Owner==window);
                    try
                    {
                        var grid = (DataGrid)list.FindName("Records");
                        for (int i=0; i<250 && (!list.IsLoaded || !grid.IsEnabled || grid.Items.Count==0); i++) await Task.Delay(20);
                        Must(grid.SelectedItem!=null, "The current meeting was not selected in the list.");
                        Press((Button)list.FindName("Rename"));
                        ((TextBox)list.FindName("NewName")).Text="改名回听测试";
                        Press((Button)list.FindName("SaveName"));
                        for (int i=0; i<250 && !grid.IsEnabled; i++) await Task.Delay(20);
                        Must(((MeetingEntry)grid.SelectedItem).Title=="改名回听测试","The desk did not release the meeting.");
                        Press((Button)list.FindName("Open"));
                    }
                    finally { if (list.IsVisible) list.Close(); }
                }));
                Press((Button)window.FindName("MeetingList"));
                await manage.Task.Unwrap();
                Must(((TextBlock)window.FindName("TranscriptTitle")).Text.StartsWith("改名回听测试") && time.Text==stopped,
                    "The active recording did not reopen after renaming.");
                var proofButton = (Button)window.FindName("Proofread");
                Press(proofButton);
                for (int i=0; i<100 && !proofButton.IsEnabled; i++) await Task.Delay(30);
                Must(uiFixture.ProofCalls == 1 && uiFixture.Calls == 0 && ((TextBlock)window.FindName("ProofStatus")).Text.Contains("已校对"),
                    "Standalone terminology button did not stop after proofreading.");
                var turns = (ListBox)window.FindName("Turns");
                turns.SelectedIndex = 0;
                ((TextBox)window.FindName("TurnText")).Text = "Manually corrected.";
                Press((Button)window.FindName("SaveEdit"));
                var manual = ((TranscriptLine)turns.SelectedItem).Turn;
                Must(manual.ManuallyConfirmed && manual.RawText == "Test agenda 1" && manual.Text == "Manually corrected.", "Manual correction lost raw speech.");
                ((TabControl)window.FindName("MeetingTabs")).SelectedItem = (TabItem)window.FindName("MinutesTab");
                var audioMinutes=(Button)window.FindName("AudioMinutes");
                Must(rawCalls == 0 && audioMinutes.IsEnabled, "Audio uploaded automatically or audio minutes unavailable.");
                Press(audioMinutes);
                for (int i=0;i<100 && !audioMinutes.IsEnabled;i++) await Task.Delay(30);
                Must(rawCalls == 1 && uiFixture.ProofCalls == 2 && ((ListBox)window.FindName("MinuteItems")).Items.Count == 1,
                    "Original-audio button reused a local transcript or failed to generate minutes.");
                Snap(window, Path.Combine(root,"meeting-audio-minutes.png"));
                Press(audioMinutes);
                for (int i=0;i<100 && !audioMinutes.IsEnabled;i++) await Task.Delay(30);
                Must(rawCalls == 1, "Already transcribed audio uploaded again.");
                uiFixture.Service = Provider.OpenAI;
                prefs.Save(new ApiProfile(Provider.OpenAI,"open-fixture"));
                Must(audioMinutes.Visibility == Visibility.Visible && audioMinutes.IsEnabled &&
                    ((ComboBoxItem)window.FindName("CloudSpeech")).Content.ToString().Contains("OpenAI"), "OpenAI recording entry is missing.");
                Press(audioMinutes);
                for (int i=0;i<100 && !audioMinutes.IsEnabled;i++) await Task.Delay(30);
                Must(rawCalls == 2 && uiFixture.ProofCalls == 3 && ((ListBox)window.FindName("MinuteItems")).Items.Count == 1 &&
                    ((TextBlock)window.FindName("ProofStatus")).Text.Contains("OpenAI"), "OpenAI did not complete all three stages.");
                Press(audioMinutes);
                for (int i=0;i<100 && !audioMinutes.IsEnabled;i++) await Task.Delay(30);
                Must(rawCalls == 2 && uiFixture.ProofCalls == 3, "OpenAI resubmitted audio or proof for the same draft.");
                speech.SelectedIndex = 1;
                Press(button); await Task.Delay(400); Press(button);
                for (int i=0;i<100 && !audioMinutes.IsEnabled;i++) await Task.Delay(30);
                Must(rawCalls == 2 && !((Button)window.FindName("Summarize")).IsEnabled && audioMinutes.IsEnabled,
                    "Cloud mode must keep a fresh recording local until manually submitted.");
                var transcribeOnly = (Button)window.FindName("Transcribe");
                Press(transcribeOnly);
                for (int i=0;i<100 && !transcribeOnly.IsEnabled;i++) await Task.Delay(30);
                Must(rawCalls == 3 && uiFixture.ProofCalls == 3 && proofButton.IsEnabled, "OpenAI standalone transcription did not stop after ASR.");
                Must(((Button)window.FindName("MeetingList")).IsEnabled, "Meeting management stayed locked after recording.");
                if (!String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HUIYI_MEETING_ENGINE")))
                {
                    string original = Path.Combine(root,"synthetic-meeting.wav");
                    var before = File.ReadAllBytes(original);
                    await desk.ImportAudio(original);
                    Must(MeetingArchive.List(newRoot).Count(e => e.Source == "导入录音") == 1 &&
                        before.SequenceEqual(File.ReadAllBytes(original)), "Import ignored the new directory or touched the external source.");
                }
            }
            finally { window.Close(); uiHttp.Dispose(); }
            Console.WriteLine("PASS  migrated API settings, cited minutes, format repair, resume, transcript revisions, recording UI and elapsed timer");
        }
    }
}
