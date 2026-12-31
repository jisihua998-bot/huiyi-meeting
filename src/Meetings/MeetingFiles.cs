using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace Huiyi
{
    internal static class MeetingFiles
    {
        private static JavaScriptSerializer Serializer()
        {
            JavaScriptSerializer javaScriptSerializer = new JavaScriptSerializer();
            javaScriptSerializer.MaxJsonLength = 33554432;
            return javaScriptSerializer;
        }

        internal static T Read<T>(string path)
        {
            return Serializer().Deserialize<T>(File.ReadAllText(path, Encoding.UTF8));
        }

        internal static string Encode(object value)
        {
            return Serializer().Serialize(value);
        }

        internal static string Digest(string value)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "");
        }

        internal static object ResponseDocument(string reply)
        {
            string text = (reply ?? "").Trim().TrimStart('\uFEFF').Trim();
            const string fence = "\u0060\u0060\u0060";
            if (text.StartsWith(fence, StringComparison.Ordinal) && text.EndsWith(fence, StringComparison.Ordinal))
            {
                int firstLine = text.IndexOf('\n');
                if (firstLine >= 0 && firstLine < text.Length - 3)
                    text = text.Substring(firstLine + 1, text.Length - firstLine - 4).Trim();
            }
            try { return new JavaScriptSerializer().DeserializeObject(text); }
            catch (ArgumentException) { throw new InvalidDataException("服务未返回完整 JSON。"); }
            catch (InvalidOperationException) { throw new InvalidDataException("服务未返回完整 JSON。"); }
        }

        internal static void WriteText(string path, string content, string backup = null)
        {
            string text = Path.Combine(Path.GetDirectoryName(path), "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllText(text, content, new UTF8Encoding(false));
                if (File.Exists(path))
                {
                    File.Replace(text, path, backup);
                }
                else
                {
                    File.Move(text, path);
                }
            }
            finally
            {
                if (File.Exists(text))
                {
                    File.Delete(text);
                }
            }
        }

        internal static string Time(long ms)
        {
            TimeSpan timeSpan = TimeSpan.FromMilliseconds(ms);
            return ((long)timeSpan.TotalHours).ToString("D2") + ":" + timeSpan.Minutes.ToString("D2") + ":" + timeSpan.Seconds.ToString("D2");
        }

        internal static string UserLibrary()
        {
            string library = Path.Combine(EngineComponents.UserFolder,"会议记录");
            string previous = Path.Combine(ProductRoot(),"会议记录");
            if (Directory.Exists(previous)) MeetingLibraries.Remember(library,previous);
            return library;
        }

        internal static bool IsBundleName(string name)
        {
            return name.StartsWith("译席-",StringComparison.Ordinal) || name.StartsWith("会译-",StringComparison.Ordinal);
        }

        internal static string ProductRoot()
        {
            DirectoryInfo directoryInfo = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            DirectoryInfo directoryInfo2 = (directoryInfo.Name.Equals("build", StringComparison.OrdinalIgnoreCase) ? directoryInfo.Parent : directoryInfo);
            if (directoryInfo2 != null && IsBundleName(directoryInfo2.Name) && directoryInfo2.Parent != null)
            {
                return directoryInfo2.Parent.FullName;
            }
            return (directoryInfo2 ?? directoryInfo).FullName;
        }
    }
}
