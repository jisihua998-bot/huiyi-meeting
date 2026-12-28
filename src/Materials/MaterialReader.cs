using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace Huiyi
{
    internal sealed class Passage
    {
        public string Location { get; set; }
        public string Text { get; set; }
    }

    internal sealed class MaterialReader
    {
        internal const int MaxBytes = 64 * 1024 * 1024;
        internal const string Formats = "*.docx;*.pptx;*.xlsx;*.pdf;*.txt;*.md;*.csv";
        internal readonly List<Passage> Parts = new List<Passage>();
        internal readonly CancellationToken Cancel;
        internal int Characters, EmptyPages;
        internal string Hash;

        internal MaterialReader(CancellationToken cancel) { Cancel = cancel; }

        internal static MaterialReader Read(string path, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (!Formats.Split(';').Contains("*" + ext))
                throw new InvalidDataException("不支持此格式，请另存为 DOCX、PPTX、XLSX、文字版 PDF 或纯文本。");
            byte[] bytes;
            using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (source.Length > MaxBytes) throw new InvalidDataException("文件超过 64 MB，请拆分后导入。");
                using (var reader = new BinaryReader(source)) bytes = reader.ReadBytes((int)source.Length);
            }
            var doc = new MaterialReader(cancel);
            using (var sha = SHA256.Create()) doc.Hash = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
            switch (ext)
            {
                case ".pdf":
                    PdfLibraries.Install();
                    doc.ReadPdf(bytes);
                    break;
                case ".pptx": case ".xlsx": case ".docx":
                    using (var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read))
                        new OfficeReader(archive, doc).Read(ext);
                    break;
                default:
                    using (var lines = new StringReader(Decode(bytes)))
                    {
                        string line;
                        int n = 0;
                        while ((line = lines.ReadLine()) != null) doc.Add("第 " + (++n) + " 行", line);
                    }
                    break;
            }
            if (doc.Parts.Count == 0)
                throw new InvalidDataException(ext == ".pdf" ? "未读到文字，扫描件请先做 OCR。" : "未读到可检索的正文，请检查文件内容。");
            return doc;
        }

        private static string Decode(byte[] data)
        {
            string s;
            try
            {
                using (var text = new StreamReader(new MemoryStream(data), new UTF8Encoding(false, true), true))
                    s = text.ReadToEnd();
            }
            catch (DecoderFallbackException)
            {
                s = Encoding.GetEncoding(54936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(data);
            }
            if (s.IndexOf('\0') >= 0) throw new InvalidDataException("无法作为纯文本打开，请另存为 UTF-8。");
            return s;
        }

        // Keep bounded, readable excerpts, retaining the original location for every continuation.
        internal void Add(string location, string value)
        {
            Cancel.ThrowIfCancellationRequested();
            string text = value.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\0", "").Trim();
            if (text.Length == 0) return;
            Characters += text.Length;
            if (Characters > 2000000) throw new InvalidDataException("正文超过 200 万字，请拆分后导入。");
            int start = 0, part = 0;
            while (start < text.Length)
            {
                if (Parts.Count >= 30000) throw new InvalidDataException("内容超过 3 万段，请拆分后导入。");
                int end = Math.Min(start + 950, text.Length);
                if (end < text.Length)
                {
                    int split = text.LastIndexOfAny(new[] { '\n', '。', '！', '？', '.', '?', '!', '；', ' ' }, end - 1, 440);
                    if (split >= start) end = split + 1;
                    if (Char.IsHighSurrogate(text[end - 1])) end--;
                }
                string chunk = text.Substring(start, end - start).Trim();
                part++;
                if (chunk.Length > 0) Parts.Add(new Passage {
                    Location = location + (text.Length > 950 ? " · 片段 " + part : ""), Text = chunk });
                start = end;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ReadPdf(byte[] bytes)
        {
            using (var pdf = PdfDocument.Open(bytes))
            {
                if (pdf.NumberOfPages > 2000) throw new InvalidDataException("PDF 超过 2000 页，请拆分后导入。");
                for (int page = 1; page <= pdf.NumberOfPages; page++)
                {
                    Cancel.ThrowIfCancellationRequested();
                    string text = ContentOrderTextExtractor.GetText(pdf.GetPage(page));
                    if (String.IsNullOrWhiteSpace(text)) EmptyPages++;
                    else Add("第 " + page + " 页", text);
                }
            }
        }
    }

    // Load only the binaries packaged at build time. No writable DLL directory or runtime download.
    internal static class PdfLibraries
    {
        private static readonly Dictionary<string, Assembly> loaded = new Dictionary<string, Assembly>();
        private static bool installed;
        internal static void Install()
        {
            lock (loaded)
            {
                if (installed) return;
                AppDomain.CurrentDomain.AssemblyResolve += Resolve;
                installed = true;
            }
        }
        private static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            string name = new AssemblyName(args.Name).Name;
            if (!name.StartsWith("UglyToad.PdfPig", StringComparison.Ordinal) && name != "Microsoft.Bcl.HashCode" &&
                name != "System.Memory" && name != "System.Buffers" && name != "System.Numerics.Vectors" &&
                name != "System.Runtime.CompilerServices.Unsafe") return null;
            lock (loaded)
            {
                Assembly assembly;
                if (loaded.TryGetValue(name, out assembly)) return assembly;
                using (var stream = typeof(PdfLibraries).Assembly.GetManifestResourceStream("pdf.zip"))
                using (var zip = new ZipArchive(stream))
                {
                    var entry = zip.GetEntry(name + ".dll");
                    if (entry == null) return null;
                    using (var dll = entry.Open())
                    using (var bytes = new MemoryStream())
                    {
                        dll.CopyTo(bytes);
                        return loaded[name] = Assembly.Load(bytes.ToArray());
                    }
                }
            }
        }
    }
}
