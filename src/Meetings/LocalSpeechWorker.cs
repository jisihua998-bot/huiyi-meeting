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
            return new LocalSpeechWorker(null, Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "meeting_worker.py"));
        }
        internal Task ImportAsync(string media, string destination, Action<string,double> progress, CancellationToken token)
        {
            return RunToolAsync(false, "--import-audio " + Quote(media) + " --output " + Quote(destination), progress, token);
        }
        internal Task PrepareCloudAsync(string meeting, string destination, Action<string,double> progress, CancellationToken token)
        {
            return RunToolAsync(false, "--prepare-cloud --meeting " + Quote(meeting) + " --output " + Quote(destination), progress, token);
        }
        internal async Task<MeetingTranscript> RunAsync(MeetingArchive archive, Action<string,double> progress, CancellationToken token)
        {
            string output = Path.Combine(archive.Folder, "speech-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                await RunToolAsync(true, "--meeting " + Quote(archive.Folder) + " --output " + Quote(output), progress, token).ConfigureAwait(false);
                var result = MeetingFiles.Read<MeetingTranscript>(output);
                if (result == null) throw new InvalidDataException("本地引擎没有返回逐字稿。");
                result.Validate(archive.Manifest);
                return result;
            }
            finally { if (File.Exists(output)) File.Delete(output); }
        }
        internal async Task<LocalRealtimeWorker> OpenLiveAsync(CancellationToken token)
        {
            var info = await StartInfoAsync(true,"--live",token).ConfigureAwait(false);
            info.RedirectStandardInput = true;
            return await LocalRealtimeWorker.OpenAsync(info, token).ConfigureAwait(false);
        }
        private async Task<ProcessStartInfo> StartInfoAsync(bool local, string arguments, CancellationToken token)
        {
            string engine = engineFolder ?? await EngineComponents.RequireAsync(local,token).ConfigureAwait(false);
            string python = Path.Combine(engine, "runtime", "Scripts", "python.exe");
            if (!File.Exists(python) || !File.Exists(script)) throw new MeetingError("找不到录音处理程序。请检查语音组件，或重新运行会译安装程序。");
            string models = engineFolder == null ? EngineComponents.ModelFolder(engine) : Path.Combine(engine,"models");
            var info = new ProcessStartInfo(python, "-X utf8 -B " + Quote(script) + " --models " + Quote(models) + " " + arguments) {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = engine,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            foreach (string key in new[] {"OPENAI_API_KEY","DEEPSEEK_API_KEY","HF_TOKEN","HUGGING_FACE_HUB_TOKEN"})
                info.EnvironmentVariables.Remove(key);
            return info;
        }
        private async Task RunToolAsync(bool local, string arguments, Action<string,double> progress, CancellationToken token)
        {
            var info = await StartInfoAsync(local,arguments,token).ConfigureAwait(false);
            await Task.Run(delegate {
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
            }, token).ConfigureAwait(false);
        }
        private static string Quote(string path)
        {
            if (path.Contains("\"")) throw new ArgumentException("路径中包含无效字符。");
            return "\"" + path.TrimEnd('\\') + "\"";
        }
    }
}
