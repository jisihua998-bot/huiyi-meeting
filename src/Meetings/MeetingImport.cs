using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Huiyi
{
    internal static class MeetingImport
    {
        internal static async Task<MeetingArchive> RunAsync(string library, string title, string path, LocalSpeechWorker worker,
            Action<string,double> report, CancellationToken token)
        {
            Directory.CreateDirectory(library);
            string staging = Path.Combine(library, ".import-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                string ready;
                var track = new MeetingTrack {Id = "file", Label = "导入录音"};
                using (var archive = MeetingArchive.Create(staging, title, new[] {track}))
                {
                    ready = archive.Folder;
                    await worker.ImportAsync(path, ready, report, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    archive.FinalizeRecording(0);
                    if (!archive.HasAudio) throw new MeetingError("录音文件没有可用的音轨。");
                }
                string published = Path.Combine(library, Path.GetFileName(ready));
                token.ThrowIfCancellationRequested();
                Directory.Move(ready, published);
                return MeetingArchive.Open(published);
            }
            finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
        }
    }
}
