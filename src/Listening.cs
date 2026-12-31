using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Huiyi
{
    internal delegate void CaptureAudio(AudioSource source, Action<byte[]> frame, Action gap, Action ready, CancellationToken stop);

    internal sealed class TurnEvent
    {
        public string Kind, Id, Previous, Text;
    }
    internal sealed class AudioPacket { public byte[] Bytes; }

    internal interface IListeningSession : IDisposable
    {
        bool HasOpened { get; }
        void Stop();
        void Abort();
        Task RunAsync(string key, AudioSource source, Action ready, Action<double> meter, Action<TurnEvent> publish);
    }

    internal sealed class Listening : IListeningSession
    {
        private readonly Uri endpoint;
        private readonly CaptureAudio capture;
        private readonly CancellationTokenSource abort = new CancellationTokenSource();
        private readonly CancellationTokenSource stopCapture = new CancellationTokenSource();
        private int open, sent, finished;
        private long lastProgress;
        public bool HasOpened { get { return Volatile.Read(ref open) != 0; } }
        public Listening() : this(new Uri("wss://api.openai.com/v1/realtime?intent=transcription"), CoreAudio.Capture) { }
        internal Listening(Uri endpoint, CaptureAudio capture) { this.endpoint = endpoint; this.capture = capture; }
        public void Stop()
        {
            stopCapture.Cancel();
            if (!HasOpened) abort.Cancel();
            else abort.CancelAfter(TimeSpan.FromSeconds(22));
        }
        public void Abort() { stopCapture.Cancel(); abort.Cancel(); }
        public void Dispose() { stopCapture.Dispose(); abort.Dispose(); }

        private static async Task Send(ClientWebSocket socket, object message, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            byte[] bytes = Encoding.UTF8.GetBytes(Json.Encode(message));
            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
        }
        private static async Task<Dictionary<string, object>> Read(ClientWebSocket socket, byte[] buffer, CancellationToken token)
        {
            using (var message = new MemoryStream())
            {
                WebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (part.MessageType == WebSocketMessageType.Close) throw new IOException("实时连接已关闭。");
                    if (part.MessageType != WebSocketMessageType.Text) throw new MeetingError("服务返回了不受支持的音频转写事件。");
                    message.Write(buffer, 0, part.Count);
                    if (message.Length > 2000000) throw new MeetingError("单条字幕超过可处理长度，请重新开始听译。");
                } while (!part.EndOfMessage);
                var data = MeetingError.Parse(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
                if (data==null) throw new MeetingError("服务返回的实时转写事件格式无法读取，请重新开始听译。");
                if (Json.Str(data, "type") == "error") throw MeetingError.Api(0, MeetingError.Code(data));
                return data;
            }
        }
        private async Task Configure(ClientWebSocket socket, string key, CancellationToken token)
        {
            socket.Options.SetRequestHeader("Authorization", "Bearer " + key);
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
            try { await socket.ConnectAsync(endpoint, token).ConfigureAwait(false); }
            catch (WebSocketException e)
            {
                var web = e.InnerException as WebException;
                var reply = web == null ? null : web.Response as HttpWebResponse;
                if (reply != null) { using (reply) { throw MeetingError.Api((int)reply.StatusCode, ""); } }
                throw;
            }
            var input = new {
                format = new { type = "audio/pcm", rate = 24000 },
                transcription = new { model = Preferences.VoiceModel, languages = new[] { "en" }, delay = "medium" },
                turn_detection = (object)null
            };
            await Send(socket, new { type = "session.update", session = new { type = "transcription", audio = new { input = input } } }, token).ConfigureAwait(false);
            byte[] buffer = new byte[8192];
            while (Json.Str(await Read(socket, buffer, token).ConfigureAwait(false), "type") != "session.updated") token.ThrowIfCancellationRequested();
        }
        private async Task Receive(ClientWebSocket socket, Action<TurnEvent> publish, CancellationToken token)
        {
            byte[] buffer = new byte[8192];
            var terminal = new HashSet<string>();
            while (true)
            {
                var data = await Read(socket, buffer, token).ConfigureAwait(false);
                string id = Json.Str(data, "item_id");
                string type = Json.Str(data, "type");
                if (id.Length == 0) continue;
                var evt = new TurnEvent { Id = id, Previous = Json.Str(data, "previous_item_id") };
                switch (type)
                {
                    case "input_audio_buffer.committed": evt.Kind = "order"; break;
                    case "conversation.item.input_audio_transcription.delta":
                        if (terminal.Contains(id)) continue;
                        evt.Kind = "delta"; evt.Text = Json.Str(data, "delta"); break;
                    case "conversation.item.input_audio_transcription.completed":
                        if (!terminal.Add(id)) continue;
                        evt.Kind = "final"; evt.Text = Json.Str(data, "transcript"); break;
                    case "conversation.item.input_audio_transcription.failed":
                        if (!terminal.Add(id)) continue;
                        evt.Kind = "failed"; evt.Text = MeetingError.Api(0, MeetingError.Code(data)).Message; break;
                    default: continue;
                }
                token.ThrowIfCancellationRequested();
                publish(evt);
                if (evt.Kind == "final" || evt.Kind == "failed")
                {
                    Interlocked.Exchange(ref lastProgress, Stopwatch.GetTimestamp());
                    Interlocked.Increment(ref finished);
                }
            }
        }
        private async Task SendAudio(ClientWebSocket socket, BlockingCollection<AudioPacket> queue)
        {
            try
            {
                foreach (var packet in queue.GetConsumingEnumerable(abort.Token))
                {
                    if (packet.Bytes == null)
                    {
                        if (Interlocked.Increment(ref sent) - Volatile.Read(ref finished) == 1)
                            Interlocked.Exchange(ref lastProgress, Stopwatch.GetTimestamp());
                        await Send(socket, new { type = "input_audio_buffer.commit" }, abort.Token).ConfigureAwait(false);
                    }
                    else await Send(socket, new { type = "input_audio_buffer.append", audio = Convert.ToBase64String(packet.Bytes) }, abort.Token).ConfigureAwait(false);
                }
            }
            finally { stopCapture.Cancel(); }
        }
        private async Task WatchTranscripts(CancellationToken token)
        {
            while (true)
            {
                await Task.Delay(1000, token).ConfigureAwait(false);
                long since = Interlocked.Read(ref lastProgress);
                if (since > 0 && Volatile.Read(ref sent) > Volatile.Read(ref finished) && Stopwatch.GetTimestamp() - since > Stopwatch.Frequency * 45L)
                    throw new IOException("实时服务未按时返回已提交的发言。");
            }
        }
        public async Task RunAsync(string key, AudioSource source, Action ready, Action<double> meter, Action<TurnEvent> publish)
        {
            abort.Token.ThrowIfCancellationRequested();
            if (String.IsNullOrWhiteSpace(key)) throw new MeetingError("请在 API 设置中填写 OpenAI 密钥。");
            using (var socket = new ClientWebSocket())
            using (var queue = new BlockingCollection<AudioPacket>(110))
            {
                using (var startup = CancellationTokenSource.CreateLinkedTokenSource(abort.Token))
                {
                    startup.CancelAfter(TimeSpan.FromSeconds(18));
                    await Configure(socket, key, startup.Token).ConfigureAwait(false);
                }
                Action<byte[]> enqueue = bytes => {
                    abort.Token.ThrowIfCancellationRequested();
                    if (!queue.TryAdd(new AudioPacket { Bytes = bytes })) throw new MeetingError("网络发送速度跟不上收音，听译已暂停。请检查连接并重新开始。");
                };
                var receiver = Receive(socket, publish, abort.Token);
                var watchdog = WatchTranscripts(abort.Token);
                var sender = Task.Run(() => SendAudio(socket, queue));
                var producer = Task.Factory.StartNew(delegate {
                    try
                    {
                        SpeechGate.Capture(capture, source, enqueue, () => { Volatile.Write(ref open, 1); ready(); }, meter, stopCapture.Token);
                    }
                    finally { queue.CompleteAdding(); }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

                Exception failure = null;
                var outgoing = Task.WhenAll(producer, sender);
                try
                {
                    var first = await Task.WhenAny(receiver, watchdog, producer, sender).ConfigureAwait(false);
                    await first.ConfigureAwait(false);
                    var next = await Task.WhenAny(receiver, watchdog, outgoing).ConfigureAwait(false);
                    await next.ConfigureAwait(false);
                    await outgoing.ConfigureAwait(false);
                    // Graceful stop sends any final buffered turn and waits for its authoritative text.
                    var drain = Stopwatch.StartNew();
                    while (Volatile.Read(ref finished) < Volatile.Read(ref sent))
                    {
                        if (drain.ElapsedMilliseconds > 16000) throw new MeetingError("已停止收音，最后一段未能及时完成转写。");
                        if (await Task.WhenAny(receiver, Task.Delay(50, abort.Token)).ConfigureAwait(false) == receiver) await receiver.ConfigureAwait(false);
                        abort.Token.ThrowIfCancellationRequested();
                    }
                    if (socket.State == WebSocketState.Open)
                    {
                        using (var close = new CancellationTokenSource(1500))
                            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "stop", close.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) { failure = ex; }
                Abort();
                socket.Abort();
                try { await Task.WhenAll(receiver, outgoing, watchdog).ConfigureAwait(false); } catch (Exception) { }
                if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }
    }
}
