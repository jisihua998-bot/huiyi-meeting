using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Huiyi
{
    internal static partial class Checks
    {
        private sealed class ComponentServer : HttpMessageHandler
        {
            internal readonly Dictionary<string,byte[]> Files = new Dictionary<string,byte[]>();
            internal int Requests;
            internal bool Resumed;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                Requests++;
                byte[] bytes = Files[request.RequestUri.AbsolutePath.TrimStart('/')];
                var range = request.Headers.Range;
                int offset = range == null ? 0 : (int)range.Ranges.Single().From.Value;
                Resumed |= offset > 0;
                var reply = new HttpResponseMessage(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent);
                reply.Content = new ByteArrayContent(bytes,offset,bytes.Length-offset);
                if (range != null) reply.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset,bytes.Length-1,bytes.Length);
                return Task.FromResult(reply);
            }
        }

        private static byte[] EngineZip(string name)
        {
            using (var bytes = new MemoryStream())
            {
                using (var zip = new ZipArchive(bytes,ZipArchiveMode.Create,true))
                using (var entry = zip.CreateEntry(name).Open()) entry.WriteByte(42);
                return bytes.ToArray();
            }
        }

        private static EngineAsset Component(ComponentServer server, string name, string group, string kind, string target, byte[] content)
        {
            server.Files.Add(name,content);
            using (var sha = SHA256.Create())
                return new EngineAsset {Name=name,Group=group,Kind=kind,Target=target,Size=content.Length,
                    Sha256=BitConverter.ToString(sha.ComputeHash(content)).Replace("-","").ToLowerInvariant(),
                    Urls=new[]{"https://engine.invalid/"+name}};
        }

        private static async Task EngineChecks(string root)
        {
            var xaml = Assets.Read<Window>("Components.xaml");
            Must(xaml.FindName("Install") != null && xaml.FindName("Reuse") != null,"Missing component setup controls.");
            xaml.Close();
            var locked = EngineInstaller.ReadCatalog();
            Must(locked.All(a => a.Size > 0 && a.Sha256.Length == 64 && a.Urls.All(u => new Uri(u).Scheme == "https"))
                && locked.Count(a => a.Group == "runtime") == 3,"Invalid component lock.");
            var server = new ComponentServer();
            using (var http = new HttpClient(server))
            {
                string folder = Path.Combine(root,"engine-test");
                var python = Component(server,"python","runtime","zip","Scripts",EngineZip("python.exe"));
                var pyav = Component(server,"av","runtime","wheel","Lib/site-packages",EngineZip("av/__init__.py"));
                var native = Component(server,"crt","runtime","wheel","Lib/site-packages",EngineZip("crt.data/data/Scripts/msvcp140.dll"));
                var local = Component(server,"asr","local","wheel","site-packages",EngineZip("faster_whisper/__init__.py"));
                byte[] weight = {1,2,3,4};
                var model = Component(server,"model","local","file","models/whisper-small/model.bin",weight);
                var installer = new EngineInstaller(folder,new[]{python,pyav,native,local,model},http);
                string cache = Path.Combine(folder,"downloads");
                Directory.CreateDirectory(cache);
                File.WriteAllBytes(Path.Combine(cache,python.Sha256+".part"),server.Files["python"].Take(20).ToArray());
                Action<string,double> report = (message,ratio) => Must(ratio >= 0 && ratio <= 1,"Invalid component progress.");
                await installer.InstallAsync(false,report,CancellationToken.None);
                Must(server.Resumed && installer.Ready("runtime") && !installer.Ready("local"),"Audio setup did not resume independently.");
                int count = server.Requests;
                await installer.InstallAsync(false,report,CancellationToken.None);
                Must(server.Requests == count,"Ready engine downloaded again.");
                server.Files["model"] = new byte[]{0,0,0,0};
                bool rejected = false;
                try { await installer.InstallAsync(true,report,CancellationToken.None); }
                catch (IOException) { rejected = true; }
                Must(rejected && installer.Ready("runtime") && !installer.Ready("local"),"Bad model corrupted the existing installation.");
                server.Files["model"] = weight;
                await installer.InstallAsync(true,report,CancellationToken.None);
                Must(installer.Ready("local"),"Model retry did not activate.");
                var unsafeFile = Component(server,"escape","runtime","wheel","Lib/site-packages",EngineZip("../../outside"));
                var unsafeRoot = Path.Combine(root,"invalid-engine");
                bool blocked = false;
                try { await new EngineInstaller(unsafeRoot,new[]{unsafeFile},http).InstallAsync(false,report,CancellationToken.None); }
                catch (InvalidDataException) { blocked = true; }
                Must(blocked && !File.Exists(Path.Combine(unsafeRoot,"runtime",".ready")),"Outside archive path was accepted.");
            }
            Console.WriteLine("PASS  component UI, ranged downloads, cached retries, checksums, safe paths and atomic audio/local activation");
        }
    }
}
