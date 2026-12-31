using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Huiyi
{
    internal sealed class TermSheet
    {
        internal readonly Window Window;
        private readonly MeetingArchive archive;
        private readonly TerminologyClient client;
        private readonly Preferences settings;
        private readonly Func<Window,string,bool> editSettings;
        private readonly TermTable table;
        private readonly ListBox terms, contexts;
        private readonly TextBox search;
        private CancellationTokenSource work;
        private bool closing;

        private T Get<T>(string name) where T : FrameworkElement { return (T)Window.FindName(name); }

        internal TermSheet(MeetingArchive archive, TerminologyClient client, Preferences settings,
            Func<Window,string,bool> editSettings)
        {
            this.archive=archive; this.client=client; this.settings=settings; this.editSettings=editSettings;
            table=new TermTable(archive);
            Window=Assets.Read<Window>("TermSheet.xaml");
            Window.Icon=Assets.Mark();
            Window.Width=Math.Min(Window.Width,SystemParameters.WorkArea.Width-16);
            Window.Height=Math.Min(Window.Height,SystemParameters.WorkArea.Height-16);
            Get<TextBlock>("TitleText").Text=archive.Manifest.Title;
            terms=Get<ListBox>("Terms"); contexts=Get<ListBox>("Contexts"); search=Get<TextBox>("Search");
            terms.SelectionChanged += delegate {
                var current=terms.SelectedItem as TermRow;
                contexts.ItemsSource=current==null ? null : current.Hits;
                Get<TextBlock>("ContextHelp").Visibility=current==null ? Visibility.Visible : Visibility.Collapsed;
                if (contexts.Items.Count>0) contexts.ScrollIntoView(contexts.Items[0]);
            };
            terms.GotKeyboardFocus += (s,e) => {
                var box=e.OriginalSource as TextBox;
                if (box!=null && box.DataContext is TermRow) terms.SelectedItem=box.DataContext;
            };
            search.TextChanged += delegate { Filter(); };
            search.PreviewKeyDown += (s,e) => { if (e.Key==Key.Enter) { e.Handled=true; Add(); } };
            Get<Button>("Add").Click += delegate { Add(); };
            Get<Button>("Save").Click += delegate { Save(); };
            Get<Button>("Update").Click += delegate { Apply(); };
            Get<Button>("Extract").Click += async delegate { await Extract(); };
            Get<Button>("Legacy").Click += delegate {
                try
                {
                    OpenReferences(archive);
                    Message("旧版参考词只供 AI 参考。要指定实际改法，请填写右栏并保存。");
                }
                catch (Exception ex) { Message(ex.Message,true); }
            };
            Get<Button>("Close").Click += delegate { Window.Close(); };
            Window.PreviewKeyDown += (s,e) => { if (e.Key==Key.Escape) {e.Handled=true; Window.Close();} };
            Window.Closing += (s,e) => {
                if (work!=null) {closing=true; work.Cancel(); e.Cancel=true; return;}
                if (!table.Dirty) return;
                var answer=MessageBox.Show(Window,"要保存本场术语对照表吗？保存不会更新逐字稿。","尚未保存",
                    MessageBoxButton.YesNoCancel,MessageBoxImage.Question,MessageBoxResult.Yes);
                e.Cancel=answer==MessageBoxResult.Cancel || (answer==MessageBoxResult.Yes && !Save());
            };
            foreach (var row in table.Rows) Observe(row);
            Filter();
            Get<TextBlock>("ContextHelp").Visibility=terms.SelectedItem==null ? Visibility.Visible : Visibility.Collapsed;
            Get<Button>("Update").IsEnabled=table.HasSaved && table.PendingCount>0;
            Hint();
            Message("右栏已预填，可直接改。点「AI 提取术语」让模型结合上下文推测。保存后再更新逐字稿。");
        }

        internal static void OpenReferences(MeetingArchive archive)
        {
            if (!File.Exists(archive.GlossaryFile)) MeetingFiles.WriteText(archive.GlossaryFile,"");
            Process.Start(new ProcessStartInfo("notepad.exe","\""+archive.GlossaryFile+"\""){UseShellExecute=false});
        }

        private void Hint()
        {
            Get<TextBlock>("Hint").Text=settings.Selected+" 使用原稿、上版对应段落、匹配词及关联资料片段推测写法。更新时可选「仅改本场」。";
        }

        private void Observe(TermRow row)
        {
            row.Changed=Changed;
            foreach (var hit in row.Hits) hit.Changed=Changed;
        }

        private void Changed()
        {
            Get<Button>("Update").IsEnabled=false;
            Message("对照表有改动，请先保存。留空和取消勾选的位置会保留现稿写法。");
        }

        private void Message(string text, bool error=false)
        {
            var status=Get<TextBlock>("Status");
            status.Text=text;
            status.Foreground=error ? Brushes.Sienna : (Brush)Window.FindResource("Muted");
        }

        private void Filter(TermRow prefer=null)
        {
            string text=search.Text.Trim();
            var rows=table.Rows.Where(r=>r.Heard.IndexOf(text,StringComparison.OrdinalIgnoreCase)>=0 ||
                (r.Correction ?? "").IndexOf(text,StringComparison.OrdinalIgnoreCase)>=0).ToList();
            terms.ItemsSource=rows;
            Get<TextBlock>("LeftHeader").Text="初次识别   ·   "+rows.Count+" 个词";
            Get<TextBlock>("Empty").Text=rows.Count!=0 ? "" : text.Length>0 ? "没有匹配项，可输入原稿中的词并点「补充原词」。"
                : "点击「AI 提取术语」，或在搜索框中输入原词并补充。";
            if (rows.Count>0)
            {
                terms.SelectedItem=rows.Contains(prefer) ? prefer : rows[0];
                terms.ScrollIntoView(terms.SelectedItem);
            }
        }

        private void Add()
        {
            string word=search.Text.Trim();
            var row=table.Add(word);
            if (row!=null) {Observe(row); Changed();}
            else row=table.Rows.FirstOrDefault(r=>r.Heard==word);
            if (row==null) {Message("请逐字输入原始逐字稿里出现的词，保留大小写和空格。",true);return;}
            search.Clear(); Filter(row);
        }

        private bool Save()
        {
            try
            {
                table.Save();
                int places=table.PendingCount;
                Get<Button>("Update").IsEnabled=places>0;
                Message(places>0 ? "对照表已保存。点「更新逐字稿」将修改 "+places+" 处，含筛选隐藏的行。" :
                    "对照表已保存。勾选位置的写法与现稿一致，无需更新。");
                return true;
            }
            catch (Exception ex) { Message(ex.Message,true); return false; }
        }

        private void Apply()
        {
            try
            {
                int total=table.Apply(Get<CheckBox>("OnlyHere").IsChecked==true);
                Get<Button>("Update").IsEnabled=false;
                Message(total==0 ? "没有需要更新的位置。请检查右栏和原句勾选。" :
                    "已更新 "+total+" 处并保存校对稿。原稿保留，已有纪要需要手动重新生成。");
            }
            catch (Exception ex) { Message(ex.Message,true); }
        }

        private void EnableEditing(bool enabled)
        {
            foreach (var name in new[] {"Add","Legacy","Search","Save","Terms","Contexts"})
                Get<FrameworkElement>(name).IsEnabled=enabled;
            Get<Button>("Extract").Content=enabled ? "AI 提取术语" : "取消提取";
        }

        private async Task Extract()
        {
            if (work!=null) { work.Cancel(); return; }
            if (settings.Active.EffectiveKey.Length==0 && !editSettings(Window,"填写 API 密钥以提取候选术语。")) return;
            Hint();
            var update=Get<Button>("Update");
            bool ready=update.IsEnabled;
            update.IsEnabled=false;
            var current=work=new CancellationTokenSource();
            EnableEditing(false);
            try
            {
                var progress=new Progress<string>(s=>{if (work==current) Message(s);});
                var requested=table.Rows.Where(r=>r.Automatic && !r.HasAppliedSpelling).Select(r=>r.Heard).ToArray();
                var result=await client.RecommendationsAsync(archive,settings.Active,((IProgress<string>)progress).Report,current.Token,requested);
                current.Token.ThrowIfCancellationRequested();
                int added=0, revised=0;
                TermRow first=null;
                foreach (var term in result)
                {
                    var row=table.Add(term.Heard);
                    bool isNew=row!=null;
                    if (isNew) { Observe(row); added++; }
                    else row=table.Rows.FirstOrDefault(r=>r.Heard==term.Heard);
                    if (row==null) continue;
                    bool changed=table.Recommend(row,term.Term);
                    if (!isNew && changed) revised++;
                    if (first==null && (isNew || changed)) first=row;
                }
                if (first!=null) { ready=false; search.Clear(); Filter(first); }
                Message(first!=null ? "新增 "+added+" 个词，更新 "+revised+" 个已有推荐。右栏可以直接修改，保存后再更新逐字稿。" :
                    "本轮没有新增或变更的推荐。可在搜索框补充原词。");
            }
            catch (OperationCanceledException) { Message("已取消提取，原有对照表未变。"); }
            catch (Exception ex) { Message(MeetingError.Describe(ex),true); }
            finally
            {
                work=null; current.Dispose(); EnableEditing(true); update.IsEnabled=ready;
                if (closing) { closing=false; Window.Close(); }
            }
        }
    }
}
