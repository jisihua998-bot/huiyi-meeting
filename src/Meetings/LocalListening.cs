using System;
using System.Threading;
using System.Threading.Tasks;

namespace Huiyi
{
    // One Whisper model per listening run. Capture and segmentation stay independent.
    // The Python worker's request/reply pipe accepts only one request at a time.
    internal sealed class LocalListening : IDisposable
    {
        private readonly LocalRealtimeWorker worker;
        private readonly SemaphoreSlim access = new SemaphoreSlim(1, 1);

        internal LocalListening(LocalRealtimeWorker worker) { this.worker = worker; }
        internal IListeningSession CreateSession(CaptureAudio capture = null)
        {
            return new DeepSeekListening(capture ?? CoreAudio.Capture, Transcribe);
        }
        private async Task<string> Transcribe(string unused, byte[] wav, CancellationToken token)
        {
            await access.WaitAsync(token).ConfigureAwait(false);
            try { return await worker.TranscribeAsync(wav, token).ConfigureAwait(false); }
            finally { access.Release(); }
        }
        public void Dispose() { worker.Dispose(); access.Dispose(); }
    }
}
