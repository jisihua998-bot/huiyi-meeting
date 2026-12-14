using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Huiyi
{
    internal static class AudioTranscription
    {
        internal const string OpenAIFileModel = "gpt-transcribe";
        internal static readonly Uri OpenAIEndpoint = new Uri("https://api.openai.com/v1/audio/transcriptions");
        internal static readonly Uri DeepSeekEndpoint = new Uri("https://api.deepseek.com/v1/tools/asr");

        // SpeechGate delivers little-endian mono PCM16 at 24 kHz. The ASR API accepts a complete WAV per request.
        internal static byte[] Wave(MemoryStream pcm)
        {
            int length = checked((int)pcm.Length);
            using (var wave = new MemoryStream(length + 44))
            using (var writer = new BinaryWriter(wave))
            {
                writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(length + 36);
                writer.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); writer.Write(16);
                writer.Write((short)1); writer.Write((short)1); writer.Write(24000); writer.Write(48000);
                writer.Write((short)2); writer.Write((short)16);
                writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(length);
                writer.Write(pcm.GetBuffer(), 0, length);
                return wave.ToArray();
            }
        }

        internal static Task<string> MeetingAsync(HttpClient client, ApiProfile profile, byte[] wave, CancellationToken token)
        {
            var endpoint = profile.Service == Provider.OpenAI ? OpenAIEndpoint : DeepSeekEndpoint;
            return SendAsync(client, endpoint, profile.Service, profile.EffectiveKey, wave, 180, token);
        }

        internal static async Task<string> SendAsync(HttpClient client, Uri endpoint, Provider service, string key,
            byte[] wave, int timeoutSeconds, CancellationToken token)
        {
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (var request = new HttpRequestMessage(HttpMethod.Post, endpoint))
            {
                limit.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                var form = new MultipartFormDataContent();
                request.Content = form;
                var file = new ByteArrayContent(wave);
                file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
                form.Add(file, "file", "segment.wav");
                if (service == Provider.OpenAI) form.Add(new StringContent(OpenAIFileModel), "model");
                using (var response = await client.SendAsync(request, limit.Token).ConfigureAwait(false))
                {
                    var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    Dictionary<string,object> data = null;
                    try { data = Json.Read(body); }
                    catch (ArgumentException) { }
                    catch (InvalidOperationException) { }
                    if (!response.IsSuccessStatusCode)
                        throw MeetingError.Api((int)response.StatusCode, Json.Str(Json.Obj(data,"error"),"code"));
                    object text;
                    if (data == null || !data.TryGetValue("text", out text) || !(text is string))
                        throw new MeetingError(service + " 未返回可读取的转写文本。");
                    return ((string)text).Trim();
                }
            }
        }
    }
}
