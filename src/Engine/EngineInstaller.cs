using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Huiyi
{
    internal sealed class EngineAsset
    {
        public string Group { get; set; }
        public string Name { get; set; }
        public string Kind { get; set; }
        public string Target { get; set; }
        public long Size { get; set; }
        public string Sha256 { get; set; }
        public string[] Urls { get; set; }
    }

    // Each component becomes visible to speech workers with a single directory rename.
    internal sealed class EngineInstaller
    {
        internal const string Edition = "win64-1";
        internal readonly string Root;
        internal readonly EngineAsset[] Catalog;
        private readonly HttpClient http;

        internal EngineInstaller(string root, EngineAsset[] catalog, HttpClient client)
        { Root = root; Catalog = catalog; http = client; }

        internal static EngineAsset[] ReadCatalog()
        {
            using (var input = typeof(EngineInstaller).Assembly.GetManifestResourceStream("engine-components.json"))
            using (var reader = new StreamReader(input, Encoding.UTF8))
                return new JavaScriptSerializer().Deserialize<EngineAsset[]>(reader.ReadToEnd());
        }

        internal bool Ready(string group)
        {
            string path = Path.Combine(Root,group);
            if (!File.Exists(Path.Combine(path,".ready"))) return false;
            if (group == "runtime") return File.Exists(Path.Combine(path,@"Scripts\python.exe"))
                && File.Exists(Path.Combine(path,@"Scripts\msvcp140.dll"))
                && File.Exists(Path.Combine(path,@"Lib\site-packages\av\__init__.py"));
            return File.Exists(Path.Combine(path,@"site-packages\faster_whisper\__init__.py"))
                && Catalog.Where(a => a.Group == group && a.Kind == "file").All(a => {
                    var file = new FileInfo(Path.Combine(path,a.Target));
                    return file.Exists && file.Length == a.Size;
                });
        }

        internal long NeededBytes(bool local)
        {
            bool runtime = !Ready("runtime"), models = local && !Ready("local");
            return Catalog.Where(a => a.Group == "runtime" ? runtime : models).Sum(a => a.Size);
        }

        internal async Task InstallAsync(bool local, Action<string,double> report, CancellationToken token)
        {
            Directory.CreateDirectory(Root);
            FileStream gate;
            try { gate = new FileStream(Path.Combine(Root,"install.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None); }
            catch (IOException) { throw new IOException("另一个会译窗口正在安装组件，请等它完成后再试。"); }
            using (gate)
            {
                string cache = Path.Combine(Root,"downloads");
                Directory.CreateDirectory(cache);
                long done = 0, total = Math.Max(1,NeededBytes(local));
                foreach (string group in local ? new[] {"runtime","local"} : new[] {"runtime"})
                {
                    token.ThrowIfCancellationRequested();
                    if (Ready(group)) continue;
                    string stage = Path.Combine(Root,".preparing-" + group);
                    RemoveDirectory(stage);
                    Directory.CreateDirectory(stage);
                    var assets = Catalog.Where(a => a.Group == group).ToArray();
                    try
                    {
                        foreach (var item in assets)
                        {
                            long completed = done;
                            string path = await FetchAsync(cache,item,n => report("正在下载 " + item.Name,
                                (double)(completed+n)/total),token).ConfigureAwait(false);
                            report("正在安装 " + item.Name, (double)(done + item.Size)/total);
                            Unpack(path,stage,item,token);
                            done += item.Size;
                        }
                        if (group == "runtime")
                            File.WriteAllText(Path.Combine(stage,@"Scripts\python311._pth"),
                                "python311.zip\r\n.\r\n..\\Lib\\site-packages\r\n..\\..\\local\\site-packages\r\n", Encoding.ASCII);
                        token.ThrowIfCancellationRequested();
                        File.WriteAllText(Path.Combine(stage,".ready"),Edition, Encoding.ASCII);
                        Activate(stage,Path.Combine(Root,group));
                        foreach (var item in assets) TryRemoveFile(Path.Combine(cache,item.Sha256 + ".part"));
                    }
                    finally { RemoveDirectory(stage); }
                }
                report("组件已安装",1);
            }
        }

        private static void Activate(string stage, string target)
        {
            string backup = target + ".previous";
            if (!Directory.Exists(target) && Directory.Exists(backup)) Directory.Move(backup,target);
            if (Directory.Exists(backup)) RemoveDirectory(backup);
            if (Directory.Exists(target)) Directory.Move(target,backup);
            try { Directory.Move(stage,target); }
            catch { if (Directory.Exists(backup) && !Directory.Exists(target)) Directory.Move(backup,target); throw; }
            RemoveDirectory(backup);
        }

        private static void RemoveDirectory(string path)
        {
            if (Directory.Exists(path)) Directory.Delete(path,true);
        }
        private static void TryRemoveFile(string path)
        {
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private async Task<string> FetchAsync(string cache, EngineAsset item, Action<long> progress, CancellationToken token)
        {
            string path = Path.Combine(cache,item.Sha256 + ".part");
            Exception error = null;
            for (int attempt = 0; attempt < Math.Max(2,item.Urls.Length); attempt++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    long size = File.Exists(path) ? new FileInfo(path).Length : 0;
                    if (size > item.Size) { File.Delete(path); size = 0; }
                    if (size < item.Size)
                        await DownloadAsync(item.Urls[attempt % item.Urls.Length],path,size,item.Size,progress,token).ConfigureAwait(false);
                    using (var sha = SHA256.Create())
                    using (var file = File.OpenRead(path))
                    {
                        string actual = BitConverter.ToString(sha.ComputeHash(file)).Replace("-","");
                        if (!String.Equals(actual,item.Sha256,StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("文件校验失败。");
                    }
                    progress(item.Size);
                    return path;
                }
                catch (InvalidDataException ex) { TryRemoveFile(path); error = ex; }
                catch (HttpRequestException ex) { error = ex; }
                catch (IOException ex) { error = ex; }
                catch (OperationCanceledException ex) { token.ThrowIfCancellationRequested(); error = ex; }
            }
            throw new IOException(item.Name + " 下载未完成。请检查网络或可用磁盘空间，再点下载安装。",error);
        }

        private async Task DownloadAsync(string url, string path, long offset, long length, Action<long> progress, CancellationToken token)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (var request = new HttpRequestMessage(HttpMethod.Get,url))
            {
                if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset,null);
                timeout.CancelAfter(TimeSpan.FromSeconds(40));
                using (var response = await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token).ConfigureAwait(false))
                {
                    if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                        throw new InvalidDataException("下载来源无法续传这段内容。");
                    response.EnsureSuccessStatusCode();
                    var range = response.Content.Headers.ContentRange;
                    if (response.StatusCode == HttpStatusCode.PartialContent)
                    {
                        if (range == null || range.Unit != "bytes" || range.From != offset || range.Length != length)
                            throw new InvalidDataException("下载来源返回了不同的文件范围。");
                    }
                    else offset = 0;
                    using (var incoming = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (timeout.Token.Register(incoming.Dispose))
                    using (var output = new FileStream(path,offset == 0 ? FileMode.Create : FileMode.Append,FileAccess.Write,FileShare.None))
                    {
                        var buffer = new byte[131072];
                        var timer = Stopwatch.StartNew();
                        while (true)
                        {
                            timeout.CancelAfter(TimeSpan.FromSeconds(40));
                            int read;
                            try { read = await incoming.ReadAsync(buffer,0,buffer.Length,timeout.Token).ConfigureAwait(false); }
                            catch (ObjectDisposedException) { timeout.Token.ThrowIfCancellationRequested(); throw; }
                            if (read == 0) break;
                            if (offset + read > length) throw new InvalidDataException("文件大小与清单不一致。");
                            output.Write(buffer,0,read);
                            offset += read;
                            if (timer.ElapsedMilliseconds >= 180) { progress(offset); timer.Restart(); }
                        }
                        token.ThrowIfCancellationRequested();
                        if (offset != length) throw new IOException("文件尚未接收完整。");
                    }
                }
            }
        }

        private static string Below(string root, string relative)
        {
            if (String.IsNullOrEmpty(relative) || relative.Contains(":") || Path.IsPathRooted(relative))
                throw new InvalidDataException("组件内的路径无效。");
            string basePath = Path.GetFullPath(root).TrimEnd('\\') + "\\";
            string file = Path.GetFullPath(Path.Combine(basePath,relative.Replace('/','\\')));
            if (!file.StartsWith(basePath,StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("组件路径超出安装目录。");
            return file;
        }

        private static void Unpack(string file, string stage, EngineAsset asset, CancellationToken token)
        {
            string destination = Below(stage,asset.Target);
            if (asset.Kind == "file")
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination));
                File.Copy(file,destination);
                return;
            }
            using (var zip = ZipFile.OpenRead(file))
            {
                foreach (var entry in zip.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    string name = entry.FullName.Replace('\\','/');
                    if (name.EndsWith("/",StringComparison.Ordinal)) continue;
                    string basePath = destination;
                    if (asset.Kind == "wheel")
                    {
                        var parts = name.Split(new[] {'/'},3);
                        if (parts[0].EndsWith(".data",StringComparison.Ordinal))
                        {
                            if (parts.Length != 3) continue;
                            if (parts[1] == "platlib" || parts[1] == "purelib") name = parts[2];
                            else if (asset.Group == "runtime" && parts[1] == "data"
                                && parts[2].StartsWith("Scripts/",StringComparison.Ordinal) && parts[2].EndsWith(".dll",StringComparison.OrdinalIgnoreCase))
                            {
                                basePath = Path.Combine(stage,"Scripts");
                                name = parts[2].Substring("Scripts/".Length);
                            }
                            else continue;
                        }
                    }
                    string path = Below(basePath,name);
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    using (var source = entry.Open())
                    using (var output = new FileStream(path,FileMode.Create,FileAccess.Write,FileShare.None))
                        source.CopyTo(output);
                }
            }
        }
    }
}
