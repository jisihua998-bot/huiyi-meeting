using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Forms = System.Windows.Forms;

namespace Huiyi
{
    internal static class EngineComponents
    {
        internal static readonly string UserFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"HuiyiMeeting");
        internal static readonly EngineInstaller Installer = new EngineInstaller(Path.Combine(UserFolder,"components",EngineInstaller.Edition),
            EngineInstaller.ReadCatalog(),new HttpClient());
        private static readonly SemaphoreSlim Prompt = new SemaphoreSlim(1,1);
        private static string Preference { get { return Path.Combine(UserFolder,"engine-location.txt"); } }

        internal static bool IsLegacy(string path, bool local)
        {
            if (String.IsNullOrWhiteSpace(path) || !File.Exists(Path.Combine(path,@"runtime\Scripts\python.exe"))) return false;
            if (!local) return File.Exists(Path.Combine(path,@"runtime\Lib\site-packages\av\__init__.py"));
            return File.Exists(Path.Combine(path,@"models\whisper-small\model.bin"))
                && File.Exists(Path.Combine(path,@"models\speaker-segmentation.onnx"))
                && File.Exists(Path.Combine(path,@"models\speaker-embedding.onnx"));
        }

        private static string Locate(bool local)
        {
            string saved = "";
            try { if (File.Exists(Preference)) saved = File.ReadAllText(Preference).Trim(); }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
            foreach (string path in new[] {Environment.GetEnvironmentVariable("HUIYI_MEETING_ENGINE"),saved,
                Path.Combine(MeetingFiles.ProductRoot(),"会议引擎")})
                if (IsLegacy(path,local)) return path;
            return Installer.Ready("runtime") && (!local || Installer.Ready("local")) ? Installer.Root : null;
        }

        internal static string ModelFolder(string engine)
        {
            return Path.Combine(engine,String.Equals(engine,Installer.Root,StringComparison.OrdinalIgnoreCase) ? @"local\models" : "models");
        }

        internal static async Task<string> RequireAsync(bool local, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string path = Locate(local);
            if (path != null) return path;
            await Prompt.WaitAsync(token).ConfigureAwait(false);
            try
            {
                path = Locate(local);
                if (path != null) return path;
                var dispatcher = Application.Current.Dispatcher;
                await dispatcher.InvokeAsync(new Action(delegate {
                    token.ThrowIfCancellationRequested();
                    Window owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current.MainWindow;
                    Show(owner,local,token);
                })).Task.ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                path = Locate(local);
                if (path == null) throw new MeetingError("需要相应的语音组件。可在「API 设置 → 语音组件」中安装，再试一次。");
                return path;
            }
            finally { Prompt.Release(); }
        }

        internal static void Show(Window owner, bool? required, CancellationToken token)
        {
            var w = Assets.Read<Window>("Components.xaml");
            w.Owner = owner;
            w.Icon = owner == null ? null : owner.Icon;
            var audio = (RadioButton)w.FindName("Audio");
            var local = (RadioButton)w.FindName("Local");
            var install = (Button)w.FindName("Install");
            var close = (Button)w.FindName("Close");
            var reuse = (Button)w.FindName("Reuse");
            var state = (TextBlock)w.FindName("State");
            var progress = (ProgressBar)w.FindName("Progress");
            CancellationTokenSource work = null;
            bool closing = false;
            local.IsChecked = required == true;
            audio.IsChecked = required != true;
            Action refresh = delegate {
                bool wantsLocal = local.IsChecked == true;
                string ready = Locate(wantsLocal);
                install.IsEnabled = ready == null;
                audio.IsEnabled = !required.HasValue;
                local.IsEnabled = !required.HasValue;
                reuse.IsEnabled = true;
                progress.Value = ready == null ? 0 : 100;
                state.Text = ready == null ? String.Format("需要下载约 {0:0} MiB。中断后可继续下载。", Installer.NeededBytes(wantsLocal)/1048576.0)
                    : "已就绪  ·  " + ready;
            };
            audio.Checked += delegate { refresh(); };
            local.Checked += delegate { refresh(); };
            close.Click += delegate { w.Close(); };
            w.Closing += (sender,e) => { if (work != null) { e.Cancel = true; closing = true; work.Cancel(); } };
            reuse.Click += delegate {
                using (var pick = new Forms.FolderBrowserDialog { Description = "选择旧版本中的「会议引擎」文件夹", ShowNewFolderButton = false })
                {
                    if (pick.ShowDialog() != Forms.DialogResult.OK) return;
                    if (!IsLegacy(pick.SelectedPath,true)) { state.Text = "请选择含 runtime 和 models 的完整「会议引擎」文件夹。"; return; }
                    try { Directory.CreateDirectory(UserFolder); MeetingFiles.WriteText(Preference,pick.SelectedPath); }
                    catch (Exception ex) { state.Text = "保存目录失败。" + ex.Message; return; }
                    refresh();
                    if (required.HasValue) w.DialogResult = true;
                }
            };
            install.Click += async delegate {
                if (work != null) return;
                var current = CancellationTokenSource.CreateLinkedTokenSource(token);
                work = current;
                bool wantsLocal = local.IsChecked == true;
                audio.IsEnabled = local.IsEnabled = install.IsEnabled = reuse.IsEnabled = false;
                close.Content = "取消下载";
                state.Text = "正在连接下载源…";
                var updates = new Progress<Tuple<string,double>>(p => {
                    if (work != current) return;
                    progress.Value = 100*p.Item2;
                    state.Text = String.Format("{0}  ·  {1:0}%",p.Item1,progress.Value);
                });
                bool success = false;
                string failure = null;
                try
                {
                    await Task.Run(() => Installer.InstallAsync(wantsLocal,(message,ratio) =>
                        ((IProgress<Tuple<string,double>>)updates).Report(Tuple.Create(message,ratio)), current.Token));
                    success = true;
                }
                catch (OperationCanceledException) { failure = "下载已暂停，重新选择组件即可继续。"; }
                catch (Exception ex) { failure = ex.Message; }
                finally { work = null; current.Dispose(); }
                close.Content = "关闭";
                refresh();
                if (failure != null) state.Text = failure;
                if (closing) w.Close();
                else if (success && required.HasValue) w.DialogResult = true;
            };
            refresh();
            using (token.Register(() => w.Dispatcher.BeginInvoke(new Action(() => { if (w.IsVisible) w.Close(); }))))
                if (!token.IsCancellationRequested) w.ShowDialog();
        }
    }
}
