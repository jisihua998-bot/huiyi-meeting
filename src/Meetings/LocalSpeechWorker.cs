using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Huiyi
{
    internal sealed class LocalSpeechWorker
    {
        private readonly string engineFolder, script;
        internal LocalSpeechWorker(string engineFolder, string script)
        { this.engineFolder = engineFolder; this.script = script; }

        internal static LocalSpeechWorker Installed()
        {
            string engine = Environment.GetEnvironmentVariable("HUIYI_MEETING_ENGINE");
            if (String.IsNullOrEmpty(engine)) engine = Path.Combine(MeetingFiles.ProductRoot(), "会议引擎");
            return new LocalSpeechWorker(engine, Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "meeting_worker.py"));
        }
        internal Task ImportAsync(string media, string destination, Action<string,double> progress, CancellationToken token)
        {
            return RunToolAsync("--import-audio " + Quote(media) + " --output " + Quote(destination), progress, token);
        }
        internal Task PrepareCloudAsync(string meeting, string destination, Action<string,double> progress, CancellationToken token)
        {
            return RunToolAsync("--prepare-cloud --meeting " + Quote(meeting) + " --output " + Quote(destination), progress, token);
        }
        internal async Task<MeetingTranscript> RunAsync(MeetingArchive archive, Action<string,double> progress, CancellationToken token)
        {
            string output = Path.Combine(archive.Folder, "speech-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                await RunToolAsync("--meeting " + Quote(archive.Folder) + " --output " + Quote(output), progress, token).ConfigureAwait(false);
                var result = MeetingFiles.Read<MeetingTranscript>(output);
                if (result == null) throw new InvalidDataException("本地引擎没有返回逐字稿。");
                result.Validate(archive.Manifest);
                return result;
            }
            finally { if (File.Exists(output)) File.Delete(output); }
        }
        internal Task<LocalRealtimeWorker> OpenLiveAsync(CancellationToken token)
        {
            var info = StartInfo("--live");
            info.RedirectStandardInput = true;
            return LocalRealtimeWorker.OpenAsync(info, token);
        }
        private ProcessStartInfo StartInfo(string arguments)
        {
                string python = Path.Combine(engineFolder, "runtime", "Scripts", "python.exe");
                if (!File.Exists(python) || !File.Exists(script)) throw new MeetingError("找不到会议引擎。请完整解压迁移包。");
                var info = new ProcessStartInfo(python, "-X utf8 -B " + Quote(script) + " --models " +
                    Quote(Path.Combine(engineFolder, "models")) + " " + arguments) {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = engineFolder,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
                foreach (string key in new[] {"OPENAI_API_KEY","DEEPSEEK_API_KEY","HF_TOKEN","HUGGING_FACE_HUB_TOKEN"})
                    info.EnvironmentVariables.Remove(key);
                return info;
        }
        private Task RunToolAsync(string arguments, Action<string,double> progress, CancellationToken token)
        {
            return Task.Run(delegate {
                var info = StartInfo(arguments);
                using (var process = new Process {StartInfo = info})
                {
                    var errors = new StringBuilder();
                    process.ErrorDataReceived += (s,e) => { if (e.Data != null && errors.Length < 1200) errors.AppendLine(e.Data); };
                    process.OutputDataReceived += (s,e) => {
                        if (String.IsNullOrEmpty(e.Data)) return;
                        try
                        {
                            var data = Json.Read(e.Data);
                            object amount;
                            if (data != null && data.TryGetValue("progress", out amount))
                                progress(Json.Str(data, "message"), Math.Max(0, Math.Min(1, Convert.ToDouble(amount))));
                        }
                        catch (ArgumentException) { }
                        catch (InvalidOperationException) { }
                        catch (FormatException) { }
                    };
                    token.ThrowIfCancellationRequested();
                    process.Start();
                    using (token.Register(delegate {
                        try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException) { }
                    }))
                    {
                        process.BeginOutputReadLine(); process.BeginErrorReadLine(); process.WaitForExit();
                        token.ThrowIfCancellationRequested();
                        if (process.ExitCode != 0) throw new MeetingError("音频处理未完成。" + errors.ToString().Trim());
                    }
                }
            }, token);
        }
        private static string Quote(string path)
        {
            if (path.Contains("\"")) throw new ArgumentException("路径中包含无效字符。");
            return "\"" + path.TrimEnd('\\') + "\"";
        }
    }
}
