using System;
using System.Threading;
using System.Threading.Tasks;

namespace Huiyi
{
    internal sealed class LocalListening : IListeningSession
    {
        private readonly LocalSpeechWorker engine;
        private readonly CancellationTokenSource loading = new CancellationTokenSource();
        private readonly DeepSeekListening segments;
        private LocalRealtimeWorker worker;
        public bool HasOpened { get { return segments.HasOpened; } }

        internal LocalListening(LocalSpeechWorker engine)
        {
            this.engine = engine;
            segments = new DeepSeekListening(CoreAudio.Capture, (unused, wav, cancel) => worker.TranscribeAsync(wav, cancel));
        }
        public async Task RunAsync(string unused, AudioSource source, Action ready, Action<double> meter, Action<TurnEvent> publish)
        {
            using (worker = await engine.OpenLiveAsync(loading.Token).ConfigureAwait(false))
                await segments.RunAsync("", source, ready, meter, publish).ConfigureAwait(false);
        }
        public void Stop() { loading.Cancel(); segments.Stop(); }
        public void Abort() { loading.Cancel(); segments.Abort(); }
        public void Dispose() { segments.Dispose(); loading.Dispose(); }
    }
}
