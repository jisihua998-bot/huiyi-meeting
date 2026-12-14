using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Huiyi
{
    internal sealed class LocalRealtimeWorker : IDisposable
    {
        private readonly Process process;

        private volatile string lastError = "";

        private int nextId;

        private LocalRealtimeWorker(ProcessStartInfo start)
        {
            process = new Process
            {
                StartInfo = start
            };
            Process obj = process;
            DataReceivedEventHandler value = delegate(object sender, DataReceivedEventArgs e)
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    lastError = e.Data;
                }
            };
            obj.ErrorDataReceived += value;
            try
            {
                process.Start();
                process.BeginErrorReadLine();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal static async Task<LocalRealtimeWorker> OpenAsync(ProcessStartInfo start, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            LocalRealtimeWorker worker = new LocalRealtimeWorker(start);
            try
            {
                using (CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    deadline.CancelAfter(TimeSpan.FromSeconds(45.0));
                    Dictionary<string, object> reply;
                    try
                    {
                        reply = await worker.ReadAsync(deadline.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        cancel.ThrowIfCancellationRequested();
                        throw new MeetingError("启动本地听写超时，请检查会议引擎后重试。");
                    }
                    if (Json.Str(reply, "type") != "ready")
                    {
                        throw new MeetingError("本地听写引擎未正常启动。");
                    }
                    return worker;
                }
            }
            catch
            {
                worker.Dispose();
                throw;
            }
        }

        public async Task<string> TranscribeAsync(byte[] wav, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            int id = ++nextId;
            try
            {
                string request = Json.Encode(new
                {
                    id = id,
                    pcm = Convert.ToBase64String(wav, 44, wav.Length - 44)
                });
                await WithCancellation(process.StandardInput.WriteLineAsync(request), cancel).ConfigureAwait(false);
                await WithCancellation(process.StandardInput.FlushAsync(), cancel).ConfigureAwait(false);
                Dictionary<string, object> reply = await ReadAsync(cancel).ConfigureAwait(false);
                object responseId;
                if (Json.Str(reply, "type") != "transcript" || !reply.TryGetValue("id", out responseId) || !object.Equals(responseId, id))
                {
                    throw new MeetingError("本地听写引擎返回了无效片段。");
                }
                return Json.Str(reply, "text");
            }
            catch (IOException)
            {
                cancel.ThrowIfCancellationRequested();
                throw WorkerError();
            }
        }

        private async Task<Dictionary<string, object>> ReadAsync(CancellationToken cancel)
        {
            string line = await WithCancellation(process.StandardOutput.ReadLineAsync(), cancel).ConfigureAwait(false);
            if (line == null)
            {
                if (process.HasExited)
                {
                    process.WaitForExit();
                }
                throw WorkerError();
            }
            Dictionary<string, object> reply;
            try
            {
                reply = Json.Read(line);
            }
            catch (ArgumentException)
            {
                throw WorkerError();
            }
            catch (InvalidOperationException)
            {
                throw WorkerError();
            }
            if (reply == null)
            {
                throw WorkerError();
            }
            if (Json.Str(reply, "type") == "error")
            {
                throw new MeetingError("本地听写未完成。" + Json.Str(reply, "message"));
            }
            return reply;
        }

        private MeetingError WorkerError()
        {
            return new MeetingError("本地听写引擎中断。" + ((lastError.Length == 0) ? "请检查会议引擎后重试。" : (" " + lastError)));
        }

        private static async Task WithCancellation(Task task, CancellationToken cancel)
        {
            TaskCompletionSource<bool> interrupted = new TaskCompletionSource<bool>();
            Action callback = delegate
            {
                interrupted.TrySetResult(true);
            };
            using (cancel.Register(callback))
            {
                if (await Task.WhenAny(task, interrupted.Task).ConfigureAwait(false) != task)
                {
                    ObserveFailure(task);
                    cancel.ThrowIfCancellationRequested();
                }
                await task.ConfigureAwait(false);
            }
        }

        private static void ObserveFailure(Task task)
        {
            task.ContinueWith(delegate(Task done)
            {
                AggregateException exception = done.Exception;
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private static async Task<T> WithCancellation<T>(Task<T> task, CancellationToken cancel)
        {
            await WithCancellation((Task)task, cancel).ConfigureAwait(false);
            return await task.ConfigureAwait(false);
        }

        public void Dispose()
        {
            try
            {
                if (!process.HasExited)
                {
                    process.StandardInput.BaseStream.Close();
                    if (!process.WaitForExit(250))
                    {
                        process.Kill();
                    }
                }
            }
            catch (InvalidOperationException)
            {
            }
            catch (IOException)
            {
            }
            catch (Win32Exception)
            {
            }
            finally
            {
                process.Dispose();
            }
        }
    }
}
