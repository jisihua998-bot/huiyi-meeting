using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Huiyi
{
    internal sealed class DeepSeekListening : IListeningSession
    {
        private readonly Func<string, byte[], CancellationToken, Task<string>> recognize;
        private readonly CaptureAudio capture;
        private readonly CancellationTokenSource stopCapture = new CancellationTokenSource(), abort = new CancellationTokenSource();
        private int open;
        public bool HasOpened { get { return Volatile.Read(ref open) != 0; } }
        public DeepSeekListening() : this(Translator.Shared, AudioTranscription.DeepSeekEndpoint, CoreAudio.Capture) { }
        internal DeepSeekListening(HttpClient client, Uri endpoint, CaptureAudio capture)
            : this(capture, (key, wav, token) => AudioTranscription.SendAsync(client, endpoint, Provider.DeepSeek, key, wav, 45, token)) { }
        internal DeepSeekListening(CaptureAudio capture, Func<string, byte[], CancellationToken, Task<string>> recognize)
        { this.recognize = recognize; this.capture = capture; }
        public void Stop() { stopCapture.Cancel(); abort.CancelAfter(TimeSpan.FromSeconds(60)); }
        public void Abort() { abort.Cancel(); stopCapture.Cancel(); }
        public void Dispose() { stopCapture.Dispose(); abort.Dispose(); }

        public async Task RunAsync(string key, AudioSource source, Action ready, Action<double> meter, Action<TurnEvent> publish)
        {
            abort.Token.ThrowIfCancellationRequested();
            using (var segments = new BlockingCollection<byte[]>(8))
            {
                var producer = Task.Factory.StartNew(delegate {
                    try
                    {
                        using (var pcm = new MemoryStream())
                            SpeechGate.Capture(capture, source, bytes => {
                                if (bytes != null) { pcm.Write(bytes, 0, bytes.Length); return; }
                                if (pcm.Length == 0) return;
                                if (!segments.TryAdd(AudioTranscription.Wave(pcm))) throw new MeetingError("等待转写的语音段已满，收音已暂停。请检查网络后重新开始。");
                                pcm.SetLength(0); pcm.Position = 0;
                            }, () => { Volatile.Write(ref open, 1); ready(); }, meter, stopCapture.Token);
                    }
                    finally { segments.CompleteAdding(); }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                var worker = Task.Run(async delegate {
                    try
                    {
                        int number = 0, consecutiveFailures = 0;
                        string previous = "";
                        foreach (byte[] segment in segments.GetConsumingEnumerable(abort.Token))
                        {
                            abort.Token.ThrowIfCancellationRequested();
                            string id = "segment-" + (++number);
                            publish(new TurnEvent { Kind = "order", Id = id, Previous = previous });
                            try
                            {
                                string text = await recognize(key, segment, abort.Token).ConfigureAwait(false);
                                abort.Token.ThrowIfCancellationRequested();
                                publish(new TurnEvent { Kind = "final", Id = id, Text = text });
                                consecutiveFailures = 0;
                            }
                            catch (Exception ex)
                            {
                                abort.Token.ThrowIfCancellationRequested();
                                publish(new TurnEvent { Kind = "failed", Id = id, Text = MeetingError.Describe(ex) });
                                var error = ex as MeetingError;
                                bool transient = ex is HttpRequestException || ex is IOException || ex is OperationCanceledException ||
                                    (error != null && (error.Status == 408 || error.Status == 429 || error.Status >= 500));
                                if (!transient || ++consecutiveFailures >= 3) throw;
                            }
                            previous = id;
                        }
                    }
                    finally { stopCapture.Cancel(); }
                });
                try { await Task.WhenAll(producer, worker).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    if (HasOpened && abort.IsCancellationRequested)
                        throw new MeetingError("本次分段听译已结束，等待中的语音未能全部完成转写。");
                    throw;
                }
            }
        }
    }
}
