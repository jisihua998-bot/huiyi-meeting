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
                GroupActions(current);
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
            Get<Button>("Separate").Click += delegate {
                var row=terms.SelectedItem as TermRow;
                if (row==null || work!=null) return;
                row.Separate=!row.Separate;
                Changed();
                table.Regroup();
                Filter(row);
                Message(row.Separate ? "已将「"+row.Heard+"」单独列出。保存对照表后记住这次选择。" : "已恢复自动归簇。请保存对照表。");
            };
            Get<Button>("Unify").Click += delegate {
                var row=terms.SelectedItem as TermRow;
                if (row==null || work!=null) return;
                int changed=table.Unify(row);
                Message(changed>0 ? "已把本簇另 "+changed+" 行填为「"+row.Correction.Trim()+"」。保存并更新后生效。" :
                    "没有其他可统一的推荐。已手改、未勾选及受保护的写法会保留。");
            };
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
            Window.PreviewKeyDown += (s,e) => {
                if (e.Key==Key.Escape) { e.Handled=true; Window.Close(); return; }
                if (work!=null || Keyboard.Modifiers!=ModifierKeys.Control) return;
                if (e.Key==Key.F) { e.Handled=true; search.Focus(); search.SelectAll(); }
                if (e.Key==Key.S) { e.Handled=true; Save(); }
            };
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
            Message("同一术语的写法排在一起，保存后重新归簇。右栏可以修改，点「更新逐字稿」才会改稿。");
        }

        internal static void OpenReferences(MeetingArchive archive)
        {
            if (!File.Exists(archive.GlossaryFile)) MeetingFiles.WriteText(archive.GlossaryFile,"");
            Process.Start(new ProcessStartInfo("notepad.exe","\""+archive.GlossaryFile+"\""){UseShellExecute=false});
        }

        private void Hint()
        {
            var label=Get<TextBlock>("Hint");
            label.Text=settings.Selected+" 会根据原稿、上版对应段落和匹配词"+(archive.Knowledge!=null && archive.Knowledge.Linked ? "及关联资料" : "")+"推荐写法。更新时可选「仅改本场」。";
            label.ToolTip=settings.Active.MeetingModel+" · AI 提取使用会议整理模型。保存与更新在本地完成。";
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

        private void GroupActions(TermRow row)
        {
            bool grouped=row!=null && row.Grouped;
            var separate=Get<Button>("Separate");
            separate.Content=row!=null && row.Separate ? "恢复归簇" : "单独列出";
            separate.Visibility=grouped || (row!=null && row.Separate) ? Visibility.Visible : Visibility.Collapsed;
            Get<Button>("Unify").Visibility=grouped ? Visibility.Visible : Visibility.Collapsed;
            Get<TextBlock>("ContextRule").Visibility=separate.Visibility==Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        }

        private void Filter(TermRow prefer=null)
        {
            string text=search.Text.Trim();
            var groups=table.Rows.Select(r=>r.Cluster).Distinct().Where(g=>g.Matches(text)).ToList();
            TermCluster.Headings(groups);
            var rows=groups.SelectMany(g=>g.Members).ToList();
            terms.ItemsSource=rows;
            int count=groups.Count(g=>g.Members.Count>1);
            Get<TextBlock>("LeftHeader").Text="初次识别   ·   "+rows.Count+" 个词"+(count==0 ? "" : "   ·   "+count+" 簇");
            Get<TextBlock>("Empty").Text=rows.Count!=0 ? "" : text.Length>0 ? "没有匹配项，可输入原稿中的词并点「补充原词」。"
                : "点击「AI 提取术语」，或在搜索框中输入原词并补充。";
            if (rows.Count>0)
            {
                var match=rows.FirstOrDefault(r=>r.Heard.IndexOf(text,StringComparison.OrdinalIgnoreCase)>=0 ||
                    (r.Correction ?? "").IndexOf(text,StringComparison.OrdinalIgnoreCase)>=0);
                terms.SelectedItem=rows.Contains(prefer) ? prefer : (match ?? rows[0]);
                terms.ScrollIntoView(terms.SelectedItem);
            }
            GroupActions(terms.SelectedItem as TermRow);
        }

        private void Add()
        {
            string word=search.Text.Trim();
            var row=table.Add(word);
            if (row!=null) {Observe(row); Changed(); table.Regroup();}
            else row=table.Rows.FirstOrDefault(r=>r.Heard==word);
            if (row==null) {Message("请逐字输入原始逐字稿里出现的词，保留大小写和空格。",true);return;}
            search.Clear(); Filter(row);
        }

        private bool Save()
        {
            try
            {
                var selected=terms.SelectedItem as TermRow;
                table.Save();
                Filter(selected);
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
            foreach (var name in new[] {"Add","Legacy","Search","Save","Terms","Contexts","Separate","Unify"})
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
                var requested=table.Rows.Where(r=>r.Automatic)
                    .Select(r=>r.Heard).OrderBy(w=>w,StringComparer.Ordinal).ToArray();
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
                    if (row.Automatic && term.Cluster.Length>0 && term.Cluster!=row.ClusterHint)
                    {
                        row.ClusterHint=term.Cluster;
                        changed=true;
                    }
                    if (!isNew && changed) revised++;
                    if (first==null && (isNew || changed)) first=row;
                }
                table.Regroup();
                if (first!=null) search.Clear();
                Filter(first ?? terms.SelectedItem as TermRow);
                ready=table.HasSaved && !table.Dirty && table.PendingCount>0;
                Message(first!=null ? "新增 "+added+" 个词，更新 "+revised+" 个已有推荐或归簇。保存后再更新逐字稿。" :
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
