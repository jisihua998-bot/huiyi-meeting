using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace Huiyi
{
    internal static class Json
    {
        public static string Encode(object value) { return new JavaScriptSerializer().Serialize(value); }
        public static Dictionary<string, object> Read(string json)
        {
            return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
        }
        public static string Str(IDictionary<string, object> obj, string key)
        {
            object value;
            return obj != null && obj.TryGetValue(key, out value) ? value as string ?? "" : "";
        }
        public static Dictionary<string, object> Obj(IDictionary<string, object> obj, string key)
        {
            object value;
            return obj != null && obj.TryGetValue(key, out value) ? value as Dictionary<string, object> : null;
        }
    }

    internal enum Provider { OpenAI, DeepSeek }

    internal sealed class ApiProfile
    {
        internal readonly Provider Service;
        internal readonly string Key, Model, MeetingModel;
        internal readonly bool Remember;
        internal string EnvironmentKey { get { return Service == Provider.DeepSeek ? "DEEPSEEK_API_KEY" : "OPENAI_API_KEY"; } }
        internal string EffectiveKey { get { return Key.Length > 0 ? Key : (Environment.GetEnvironmentVariable(EnvironmentKey) ?? "").Trim(); } }
        internal ApiProfile(Provider service, string key = "", string model = "", bool remember = false, string meetingModel = "")
        {
            Service = service; Key = key.Trim(); Model = model.Trim(); Remember = remember && Key.Length > 0;
            if (Model.Length == 0) Model = service == Provider.DeepSeek ? Preferences.DeepSeekModel : Preferences.DefaultModel;
            // Before 1.7.1 the same text model served both tasks, including user-entered IDs.
            MeetingModel = service == Provider.DeepSeek || String.IsNullOrWhiteSpace(meetingModel) ? Model : meetingModel.Trim();
        }

        // Meeting requests, cache keys and exported drafts must all refer to the same model.
        internal ApiProfile ForMeeting()
        {
            return Model == MeetingModel ? this : new ApiProfile(Service, Key, MeetingModel, Remember);
        }
    }

    internal sealed class Preferences
    {
        public const string DefaultModel = "gpt-5.4-mini";
        public const string VoiceModel = "gpt-live-transcribe";
        public const string DeepSeekModel = "deepseek-flash";
        private readonly string path, servicesPath;
        internal string LivePath { get { return Path.ChangeExtension(path, "live.json"); } }
        internal string MaterialsRoot { get { return Path.Combine(Path.GetDirectoryName(path), "项目资料"); } }
        private ApiProfile openAI = new ApiProfile(Provider.OpenAI), deepSeek = new ApiProfile(Provider.DeepSeek);
        public Provider Selected { get; private set; }
        public bool LocalLiveSpeech { get; private set; }
        public ApiProfile Active { get { return For(Selected); } }
        public ApiProfile For(Provider service) { return service == Provider.DeepSeek ? deepSeek : openAI; }
        public string LoadNotice = "";
        internal event Action Changed;
        public Preferences(string path)
        {
            this.path = path;
            servicesPath = Path.ChangeExtension(path, "services.json");
            Selected = deepSeek.EffectiveKey.Length == 0 && openAI.EffectiveKey.Length > 0 ? Provider.OpenAI : Provider.DeepSeek;
        }
        public static Preferences LoadDefault()
        {
            var p = new Preferences(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HuiyiMeeting", "settings.json"));
            p.Load();
            return p;
        }
        public void Load()
        {
            if (File.Exists(path))
            {
                Selected = Provider.OpenAI;
                try { openAI = ReadProfile(Provider.OpenAI, Json.Read(File.ReadAllText(path, Encoding.UTF8))); }
                catch (Exception) { LoadNotice = "无法读取 OpenAI 设置，请在 API 设置中重新填写。"; }
            }
            var data = new Dictionary<string, object>();
            try
            {
                if (File.Exists(servicesPath))
                {
                    data = Json.Read(File.ReadAllText(servicesPath, Encoding.UTF8)) ?? data;
                    ReadSelection(data);
                    object useLocal;
                    LocalLiveSpeech = data.TryGetValue("localLiveSpeech", out useLocal) && Object.Equals(useLocal, true);
                }
                ReadMeetingRelease(data);
                deepSeek = ReadProfile(Provider.DeepSeek, Json.Obj(data, "deepseek"));
            }
            catch (Exception) { LoadNotice = "无法读取服务商设置，请在 API 设置中重新选择。"; }
        }
        private void ReadSelection(Dictionary<string, object> data)
        {
            string name = Json.Str(data, "provider");
            if (name == "DeepSeek") Selected = Provider.DeepSeek;
            if (name == "OpenAI") Selected = Provider.OpenAI;
        }
        // Before the first unified save, prefer the newer file when both releases have a setting.
        private void ReadMeetingRelease(Dictionary<string, object> data)
        {
            if (data.ContainsKey("unifiedVersion")) return;
            var directory = Path.GetDirectoryName(path);
            var selection = Path.Combine(directory, "api-provider.json");
            var deep = Path.Combine(directory, "deepseek.json");
            var written = File.GetLastWriteTimeUtc(servicesPath);
            if (File.Exists(selection) && (!data.ContainsKey("provider") || File.GetLastWriteTimeUtc(selection) >= written))
                ReadSelection(ReadLegacyFile(selection));
            if (File.Exists(deep) && (!data.ContainsKey("deepseek") || File.GetLastWriteTimeUtc(deep) >= written))
            {
                var profile = ReadLegacyFile(deep);
                if (profile != null) data["deepseek"] = profile;
            }
        }
        private Dictionary<string, object> ReadLegacyFile(string file)
        {
            try { return Json.Read(File.ReadAllText(file, Encoding.UTF8)); }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            LoadNotice = "某项旧设置无法读取，可在 API 设置中重新保存。";
            return null;
        }
        private ApiProfile ReadProfile(Provider service, Dictionary<string, object> data)
        {
            string model = Json.Str(data, "model"), encrypted = Json.Str(data, "protectedKey");
            string meetingModel = Json.Str(data, "meetingModel");
            if (encrypted.Length > 0)
            {
                try
                {
                    byte[] clear = ProtectedData.Unprotect(Convert.FromBase64String(encrypted), null, DataProtectionScope.CurrentUser);
                    return new ApiProfile(service, Encoding.UTF8.GetString(clear), model, true, meetingModel);
                }
                catch (Exception) { LoadNotice = service + " 密钥需要在这台电脑上重新填写。"; }
            }
            return new ApiProfile(service, "", model, false, meetingModel);
        }
        public void Save(ApiProfile edited, bool? localLiveSpeech = null)
        {
            string encrypted = edited.Remember ? Convert.ToBase64String(ProtectedData.Protect(
                Encoding.UTF8.GetBytes(edited.Key), null, DataProtectionScope.CurrentUser)) : "";
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            // Merge the selected profile with the latest on disk, including concurrent app windows.
            using (var mutex = new Mutex(false, @"Local\HuiyiMeeting-Preferences"))
            {
                bool acquired;
                try { acquired = mutex.WaitOne(3000); } catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) throw new IOException("设置正在被其他窗口写入。");
                try
                {
                    var data = new Dictionary<string, object>();
                    if (File.Exists(servicesPath))
                    {
                        try { data = Json.Read(File.ReadAllText(servicesPath, Encoding.UTF8)) ?? data; }
                        catch (ArgumentException) { }
                        catch (InvalidOperationException) { }
                    }
                    var profile = new { model = edited.Model, meetingModel = edited.MeetingModel, protectedKey = encrypted };
                    ReadMeetingRelease(data);
                    // Older EXEs can still read and write the original OpenAI file without touching DeepSeek.
                    if (edited.Service == Provider.OpenAI) WriteAtomic(path, profile);
                    else data["deepseek"] = profile;
                    data["provider"] = edited.Service.ToString();
                    data["unifiedVersion"] = 1;
                    if (localLiveSpeech.HasValue) data["localLiveSpeech"] = localLiveSpeech.Value;
                    WriteAtomic(servicesPath, data);
                }
                finally { mutex.ReleaseMutex(); }
            }
            if (edited.Service == Provider.OpenAI) openAI = edited; else deepSeek = edited;
            Selected = edited.Service;
            if (localLiveSpeech.HasValue) LocalLiveSpeech = localLiveSpeech.Value;
            LoadNotice = "";
            var changed = Changed;
            if (changed != null) changed();
        }
        private static void WriteAtomic(string destination, object data)
        {
            string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, Json.Encode(data), new UTF8Encoding(false));
                if (File.Exists(destination)) File.Replace(temp, destination, null);
                else File.Move(temp, destination);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
