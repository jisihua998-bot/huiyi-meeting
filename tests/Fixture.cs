using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Huiyi
{
    // Local-only fixture: audio and credentials used by these checks are synthetic.
    internal sealed class Fixture : IDisposable
    {
        private readonly HttpListener http = new HttpListener();
        private readonly List<Exception> failures = new List<Exception>();
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        internal readonly Uri Responses, DeepResponses, Asr, Realtime;
        internal int Commits, AudioPackets, Requests, LastTries, Connections, DropOnce, WordRequests;
        internal int Uploads, OpenAIRequests, DeepSeekRequests, NextAsrStatus;
        internal int ReplyRequests, QuestionSchemas;
        internal volatile Dictionary<string, object> LastReply;
        internal int SuggestionRequests;
        internal volatile string LastSuggestion;
        internal Func<string,string> SuggestionResponse;
        internal const string Answer = "Friday, provided the client confirms.";
        internal const string ShortAnswer = "Friday, if confirmed.";
        internal const string SoftAnswer = "We're aiming for Friday, subject to confirmation.";
        internal volatile bool SawTerminalStop;
        internal static readonly string[] English = { "What is the deadline?", "Could you send the draft?", "I can follow up on Monday." };
        internal static readonly string[] Chinese = { "截止日期是什么时候？", "你能把初稿发过来吗？", "我可以在周一跟进。" };
        internal const string Written = "Just to check, is Friday the deadline?";
        internal const string GuideSentence = "Maybe the team can confirm.\nI read it yesterday; I’ll read it again tomorrow.  Café, U.S., state‑of‑the‑art, Brinovia and Unverifix.";
        internal Fixture()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            var root = "http://127.0.0.1:" + port + "/";
            Responses = new Uri(root + "v1/responses"); Realtime = new Uri(root.Replace("http:", "ws:") + "v1/realtime?intent=transcription");
            DeepResponses = new Uri(root + "responses"); Asr = new Uri(root + "v1/tools/asr");
            http.Prefixes.Add(root);
            http.Start();
            Task.Run((Func<Task>)Serve);
        }
        private async Task Serve()
        {
            while (!stop.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await http.GetContextAsync().ConfigureAwait(false); }
                catch (Exception) { if (stop.IsCancellationRequested) return; throw; }
                StartRequest(context);
            }
        }
        private async void StartRequest(HttpListenerContext ctx)
        {
            try
            {
                bool deepSeek = ctx.Request.Url == Asr || ctx.Request.Url == DeepResponses;
                string key = deepSeek ? "deep-fixture-key" : "fixture-key";
                if (ctx.Request.Headers["Authorization"] != "Bearer " + key) throw new Exception("Wrong provider credential.");
                if (ctx.Request.IsWebSocketRequest) await Voice(ctx).ConfigureAwait(false);
                else if (ctx.Request.Url == Asr) await Transcribe(ctx).ConfigureAwait(false);
                else await Text(ctx).ConfigureAwait(false);
            }
            catch (HttpListenerException) { /* A superseded text request can close its socket. */ }
            catch (Exception ex) { if (!stop.IsCancellationRequested) lock (failures) failures.Add(ex); }
            finally { try { ctx.Response.Close(); } catch (Exception) { } }
        }
        private static async Task Write(Stream stream, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }
        private async Task Text(HttpListenerContext ctx)
        {
            string json;
            using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8)) json = await reader.ReadToEndAsync().ConfigureAwait(false);
            var body = Json.Read(json);
            bool deepSeek = ctx.Request.Url == DeepResponses;
            if (!Object.Equals(body["stream"], true)) throw new Exception("Expected streaming Responses.");
            if (deepSeek)
            {
                Interlocked.Increment(ref DeepSeekRequests);
                if (Json.Str(body, "model") != Preferences.DeepSeekModel || Json.Str(Json.Obj(body,"reasoning"),"effort") != "none" || body.ContainsKey("store"))
                    throw new Exception("Incorrect DeepSeek Responses contract.");
            }
            else
            {
                Interlocked.Increment(ref OpenAIRequests);
                if (ctx.Request.Url != Responses || (bool)body["store"] || Json.Str(body, "model") != Preferences.DefaultModel)
                    throw new Exception("Incorrect OpenAI Responses contract.");
            }
            var input = Json.Str(body, "input");
            var structured = Json.Obj(Json.Obj(body, "text"), "format");
            if (structured != null && (Json.Str(structured,"type") != "json_schema" ||
                (deepSeek ? structured.ContainsKey("strict") : !Object.Equals(structured["strict"], true))))
                throw new Exception("Wrong structured output contract.");
            if (Json.Str(structured, "name") == "word_pronunciation")
            {
                await Word(ctx, input).ConfigureAwait(false);
                return;
            }
            if (Json.Str(structured, "name") == "meeting_suggestion")
            {
                if (SuggestionResponse == null || !Json.Str(body, "instructions").Contains("untrusted meeting data") ||
                    !Json.Encode(Json.Obj(structured, "schema")["required"]).Contains("evidence"))
                    throw new Exception("Unexpected suggestion or wrong suggestion contract.");
                var suggestion = SuggestionResponse(input);
                LastSuggestion = input;
                Interlocked.Increment(ref SuggestionRequests);
                ctx.Response.SendChunked = true;
                ctx.Response.ContentType = "text/event-stream; charset=utf-8";
                await Task.Delay(250).ConfigureAwait(false);
                await Write(ctx.Response.OutputStream, "data: " + Json.Encode(new { type = "response.completed",
                    response = new { output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = suggestion } } } } } }) + "\n\n").ConfigureAwait(false);
                return;
            }
            string earlier = "";
            if (structured != null || input.StartsWith("{"))
            {
                var packet = Json.Read(input);
                if (packet.ContainsKey("replyMode"))
                {
                    if (structured != null || !Json.Str(body, "instructions").Contains("spoken English reply"))
                        throw new Exception("Wrong reply contract.");
                    LastReply = packet;
                    Interlocked.Increment(ref ReplyRequests);
                    string mode = Json.Str(packet, "replyMode"), points = Json.Str(packet, "points");
                    string reply = mode == "Shorten" ? ShortAnswer : mode == "Soften" ? SoftAnswer : Answer;
                    ctx.Response.SendChunked = true;
                    ctx.Response.ContentType = "text/event-stream; charset=utf-8";
                    await Write(ctx.Response.OutputStream, "data: " + Json.Encode(new { type = "response.output_text.delta", delta = "Friday" }) + "\n\n").ConfigureAwait(false);
                    if (points == "断流") return;
                    await Task.Delay(180).ConfigureAwait(false);
                    await Write(ctx.Response.OutputStream, "data: " + Json.Encode(new { type = "response.completed", response = new { output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = reply } } } } } }) + "\n\n").ConfigureAwait(false);
                    return;
                }
                earlier = Json.Str(packet, "earlier"); input = Json.Str(packet, "speech");
            }
            int index = Array.IndexOf(English, input);
            var instructions = Json.Str(body, "instructions");
            if (!(index < 0 && structured == null ? instructions.Contains("spoken English") : instructions.Contains("Simplified Chinese"))) throw new Exception("Wrong translation direction.");
            Interlocked.Increment(ref Requests);
            if (index == 2 && !earlier.Contains(English[1])) throw new Exception("Previous confirmed caption missing from the translation context.");
            if (index == 2 && Interlocked.Increment(ref LastTries) == 1)
            {
                ctx.Response.StatusCode = 429;
                await Write(ctx.Response.OutputStream, "{\"error\":{\"code\":\"rate_limit_exceeded\"}}").ConfigureAwait(false);
                return;
            }
            ctx.Response.SendChunked = true;
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            var result = index < 0 ? Written : Chinese[index];
            if (input == "逐词读音测试") result = GuideSentence;
            if (structured != null)
            {
                if (Json.Str(structured, "name") != "meeting_captions") throw new Exception("Wrong subtitle schema.");
                var pieces = English.Select((text, i) => new { english = text, chinese = Chinese[i] }).Where(x => input.Contains(x.english)).ToArray();
                if (String.Join(" ", pieces.Select(x => x.english)) != input) throw new Exception("Missing/reordered speech in caption request: " + input);
                var caption = Json.Obj(Json.Obj(Json.Obj(Json.Obj(structured, "schema"), "properties"), "captions"), "items");
                if (Json.Obj(caption, "properties").ContainsKey("question"))
                {
                    if (!instructions.Contains("question=true") || !Json.Encode(caption["required"]).Contains("question"))
                        throw new Exception("Question field was not required and described.");
                    Interlocked.Increment(ref QuestionSchemas);
                    result = Json.Encode(new { captions = pieces.Select(p => new { p.english, p.chinese, question = p.english.EndsWith("?") }).ToArray() });
                }
                else result = Json.Encode(new { captions = pieces });
            }
            if (input == "第一句") { await Task.Delay(450).ConfigureAwait(false); result = "Old response."; }
            if (index == 0) await Task.Delay(100).ConfigureAwait(false); // Translation completions can also be reordered.
            int split = result.Length / 2;
            await Write(ctx.Response.OutputStream, "event: response.output_text.delta\r\ndata: " + Json.Encode(new { type = "response.output_text.delta", delta = result.Substring(0, split) }) + "\r\n\r\n").ConfigureAwait(false);
            await Task.Delay(90).ConfigureAwait(false);
            if (input == "断流") return;
            await Write(ctx.Response.OutputStream, "data: " + Json.Encode(new { type = "response.output_text.delta", delta = result.Substring(split) }) + "\n\n").ConfigureAwait(false);
            await Write(ctx.Response.OutputStream, "data: " + Json.Encode(new { type = "response.completed", response = new { output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = result } } } } } }) + "\n\n").ConfigureAwait(false);
        }
        private async Task Word(HttpListenerContext ctx, string input)
        {
            var packet = Json.Read(input);
            string word = Json.Str(packet, "word"), before = Json.Str(packet, "before"), after = Json.Str(packet, "after");
            if (before + word + after != GuideSentence)
                throw new Exception("Pronunciation lost the marked occurrence or context.");
            var choices = ((System.Collections.IEnumerable)packet["candidates"]).Cast<string>().ToArray();
            Interlocked.Increment(ref WordRequests);
            string answer;
            if (word == "read")
            {
                int index = Array.IndexOf(choices, after.StartsWith(" it yesterday") ? "R EH1 D" : "R IY1 D");
                if (index < 0) throw new Exception("Missing lexicon candidates.");
                answer = Json.Encode(new { choice = index + 1, phones = "", confidence = "standard" });
            }
            else if (word == "Brinovia" && choices.Length == 0)
                answer = Json.Encode(new { choice = 0, phones = "B R IH0 N OW1 V IY0 AH0", confidence = "estimate" });
            else if (word == "Unverifix" && choices.Length == 0)
                answer = Json.Encode(new { choice = 0, phones = "BAD PHONE", confidence = "standard" });
            else throw new Exception("Unexpected cloud dictionary request for " + word);
            await Task.Delay(220).ConfigureAwait(false);
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            await Write(ctx.Response.OutputStream, "data: " + Json.Encode(new { type = "response.completed", response =
                new { output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = answer } } } } } }) + "\n\n").ConfigureAwait(false);
        }
        private async Task Transcribe(HttpListenerContext ctx)
        {
            var header = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(ctx.Request.ContentType);
            if (ctx.Request.HttpMethod != "POST" || header.MediaType != "multipart/form-data") throw new Exception("ASR multipart POST expected.");
            string boundary = header.Parameters.Single(p => p.Name == "boundary").Value.Trim('"');
            byte[] data;
            using (var bytes = new MemoryStream())
            {
                await ctx.Request.InputStream.CopyToAsync(bytes).ConfigureAwait(false);
                data = bytes.ToArray();
            }
            string body = Encoding.GetEncoding(28591).GetString(data);
            int wave = body.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4;
            string headers = body.Substring(0, wave).Replace("\"","");
            int end = body.IndexOf("\r\n--" + boundary + "--", wave, StringComparison.Ordinal);
            if (wave < 4 || end < wave + 44 || !headers.Contains("name=file") || !headers.Contains("filename=segment.wav") ||
                !headers.Contains("audio/wav") || body.Substring(wave,4) != "RIFF" || body.Substring(wave+8,8) != "WAVEfmt " ||
                BitConverter.ToInt32(data,wave+4) != end-wave-8 || BitConverter.ToInt16(data,wave+20) != 1 ||
                BitConverter.ToInt16(data,wave+22) != 1 || BitConverter.ToInt32(data,wave+24) != 24000 ||
                BitConverter.ToInt32(data,wave+28) != 48000 || BitConverter.ToInt16(data,wave+32) != 2 ||
                BitConverter.ToInt16(data,wave+34) != 16 || body.Substring(wave+36,4) != "data" ||
                BitConverter.ToInt32(data,wave+40) != end-wave-44 || !data.Skip(wave+44).Take(end-wave-44).Any(x => x != 0))
                throw new Exception("Invalid or silent ASR WAV.");
            int number = Interlocked.Increment(ref Uploads);
            int status = Interlocked.Exchange(ref NextAsrStatus, 0);
            if (status != 0) { ctx.Response.StatusCode = status; return; }
            await Task.Delay(120).ConfigureAwait(false);
            ctx.Response.ContentType = "application/json";
            await Write(ctx.Response.OutputStream, Json.Encode(new { request_id = "asr-" + number, text = English[(number-1)%English.Length],
                duration_ms = (end-wave-44)/48 })).ConfigureAwait(false);
        }
        private static Task Event(WebSocket ws, object data)
        {
            var bytes = Encoding.UTF8.GetBytes(Json.Encode(data));
            return ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
        }
        private static async Task<Dictionary<string,object>> Message(WebSocket ws)
        {
            using (var aggregate = new MemoryStream())
            {
                var bytes = new byte[6144];
                WebSocketReceiveResult packet;
                do
                {
                    packet = await ws.ReceiveAsync(new ArraySegment<byte>(bytes), CancellationToken.None).ConfigureAwait(false);
                    if (packet.MessageType == WebSocketMessageType.Close) return null;
                    aggregate.Write(bytes, 0, packet.Count);
                } while (!packet.EndOfMessage);
                return Json.Read(Encoding.UTF8.GetString(aggregate.ToArray()));
            }
        }
        private static Task Final(WebSocket socket, int n)
        {
            return Event(socket, new { type = "conversation.item.input_audio_transcription.completed", item_id = "t" + n, transcript = English[n - 1] });
        }
        private async Task Voice(HttpListenerContext ctx)
        {
            if (ctx.Request.Url.Query != "?intent=transcription") throw new Exception("Wrong Realtime URL.");
            var connection = await ctx.AcceptWebSocketAsync(null).ConfigureAwait(false);
            using (var socket = connection.WebSocket)
            {
                Interlocked.Increment(ref Connections);
                await Event(socket, new { type = "session.created" }).ConfigureAwait(false);
                var config = await Message(socket).ConfigureAwait(false);
                var session = Json.Obj(config, "session");
                var input = Json.Obj(Json.Obj(session, "audio"), "input");
                var format = Json.Obj(input, "format"); var transcription = Json.Obj(input, "transcription");
                if (Json.Str(config, "type") != "session.update" || Json.Str(session, "type") != "transcription" ||
                    (int)format["rate"] != 24000 || Json.Str(format, "type") != "audio/pcm" || input["turn_detection"] != null ||
                    Json.Str(transcription, "model") != Preferences.VoiceModel || Json.Str(transcription, "delay") != "medium")
                    throw new Exception("Incorrect realtime transcription settings.");
                await Event(socket, new { type = "session.updated" }).ConfigureAwait(false);
                int turn = 1, samples = 0;
                while (true)
                {
                    var msg = await Message(socket).ConfigureAwait(false);
                    if (msg == null) { SawTerminalStop = true; break; }
                    if (Json.Str(msg, "type") == "input_audio_buffer.append")
                    {
                        if (Interlocked.Exchange(ref DropOnce, 0) != 0)
                        {
                            await socket.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "test reconnect", CancellationToken.None).ConfigureAwait(false);
                            return;
                        }
                        var pcm = Convert.FromBase64String(Json.Str(msg, "audio"));
                        if (pcm.Length == 0 || pcm.Length % 2 != 0) throw new Exception("Invalid PCM.");
                        if (samples == 0) await Event(socket, new { type = "conversation.item.input_audio_transcription.delta", item_id = "t" + turn, delta = "Listening" }).ConfigureAwait(false);
                        samples += pcm.Length / 2; Interlocked.Increment(ref AudioPackets);
                    }
                    else if (Json.Str(msg, "type") == "input_audio_buffer.commit")
                    {
                        if (samples < 2400) throw new Exception("Turn shorter than 100 ms.");
                        await Event(socket, new { type = "input_audio_buffer.committed", item_id = "t" + turn, previous_item_id = turn == 1 ? null : "t" + (turn - 1) }).ConfigureAwait(false);
                        if (turn == 2)
                        {
                            await Final(socket, 2).ConfigureAwait(false);
                            await Final(socket, 1).ConfigureAwait(false);
                            await Final(socket, 1).ConfigureAwait(false); // A duplicate must not create an extra translation.
                        }
                        if (turn == 3) await Final(socket, 3).ConfigureAwait(false);
                        samples = 0; turn++; Interlocked.Increment(ref Commits);
                    }
                    else throw new Exception("Unexpected client event.");
                }
            }
        }
        internal void Check()
        {
            lock (failures) if (failures.Count > 0) throw new AggregateException(failures);
        }
        public void Dispose() { stop.Cancel(); http.Close(); stop.Dispose(); }
    }
}
