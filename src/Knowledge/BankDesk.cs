using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;

namespace Huiyi
{
    internal sealed class BankDesk
    {
        internal readonly Window Window;
        internal bool Changed;
        private readonly MeetingArchive archive;
        private readonly MaterialLibrary library;
        private readonly TermBank bank;
        private readonly ComboBox scope, filter, level;
        private readonly ListBox words;
        private readonly TextBox query;
        private List<BankTerm> entries;
        private List<TermMention> history;
        private MaterialProject project;
        private BankTerm selected, original;
        private bool binding, dirty;
        private static readonly string[] levels={
            "自动沿用写法和译法，可随时修正。",
            "人工指定，优先于模型推荐的写法。",
            "仅记录提及时间，不用于翻译和自动纠错。",
            "停止记录新提及，不用于翻译和自动纠错。"
        };
        private T Get<T>(string name) where T:FrameworkElement { return (T)Window.FindName(name); }
        private TextBox Box(string name) { return Get<TextBox>(name); }
        private TextBlock Label(string name) { return Get<TextBlock>(name); }
        private string Scope { get { return project==null ? "" : project.Id; } }
        internal BankDesk(Preferences settings,MeetingArchive archive)
        {
            this.archive=archive;
            bank=new TermBank(settings);
            library=new MaterialLibrary(settings.MaterialsRoot);
            Window=Assets.Read<Window>("TermBank.xaml");
            Window.Icon=Assets.Mark();
            Window.Width=Math.Min(Window.Width,SystemParameters.WorkArea.Width-16);
            Window.Height=Math.Min(Window.Height,SystemParameters.WorkArea.Height-16);
            scope=Get<ComboBox>("Scope");
            filter=Get<ComboBox>("Filter");
            level=Get<ComboBox>("Level");
            words=Get<ListBox>("Words");
            query=Box("Query");
            level.ItemsSource=BankTerm.Levels;
            filter.ItemsSource=new[]{"全部级别"}.Concat(BankTerm.Levels);
            filter.SelectedIndex=0;
            Get<Button>("Collect").Visibility=archive!=null && archive.Transcript!=null ? Visibility.Visible : Visibility.Collapsed;
            Get<Button>("Collect").Click+=delegate {
                Try(()=>{
                    if (!Leave()) return;
                    archive.Knowledge.Refresh(); archive.Knowledge.Check(); archive.Knowledge.Remember();
                    if (archive.Knowledge.IndexWarning!="") throw new MeetingError(archive.Knowledge.IndexWarning);
                    Changed=true;
                    Load(archive.Knowledge.ProjectId,null);
                    Notice("已收录本场校对用词和提及时间，重复收录会更新同一场的记录。");
                });
            };
            Get<Button>("Reload").Click+=delegate { Try(()=>{if (Leave()) Load(Scope,null);}); };
            Get<Button>("New").Click+=delegate {
                if (!Leave()) return;
                binding=true; words.SelectedItem=null; binding=false; Display(null); Box("Word").Focus();
            };
            Get<Button>("Save").Click+=delegate { Try(Save); };
            foreach (var name in new[]{"Word","Meaning","Aliases"})
                Box(name).TextChanged+=delegate { if(!binding) dirty=true; };
            level.SelectionChanged+=delegate {
                if (level.SelectedIndex>=0) Label("LevelHelp").Text=levels[level.SelectedIndex];
                if(!binding) dirty=true;
            };
            scope.SelectionChanged+=delegate {
                if (binding) return;
                if (!Leave()) { binding=true; scope.SelectedItem=(object)project ?? scope.Items[0]; binding=false; return; }
                project=scope.SelectedItem as MaterialProject;
                binding=true; query.Clear(); filter.SelectedIndex=0; binding=false;
                Filter(null);
            };
            words.SelectionChanged+=delegate {
                if (binding) return;
                if (!Leave()) { binding=true; words.SelectedItem=selected; binding=false; return; }
                Display(words.SelectedItem as BankTerm);
            };
            query.TextChanged+=delegate { if (!binding && Leave()) Filter(null); };
            filter.SelectionChanged+=delegate { if (!binding && Leave()) Filter(null); };
            Window.PreviewKeyDown+=(s,e)=>{
                if (Keyboard.Modifiers!=ModifierKeys.Control) return;
                if (e.Key==Key.F) { e.Handled=true; query.Focus(); query.SelectAll(); }
                if (e.Key==Key.S && dirty) { e.Handled=true; Try(Save); }
            };
            Window.Closing+=(s,e)=>{ if (!Leave()) e.Cancel=true; };
            Load(archive==null ? library.ActiveId() : archive.Knowledge.ProjectId,null);
        }
        private void Notice(string message,bool error=false)
        {
            Label("Notice").Text=message;
            Label("Notice").Foreground=error ? Brushes.Sienna : (Brush)Window.FindResource("Muted");
        }
        private void Try(Action action)
        {
            try { action(); }
            catch (Exception ex) { Notice(ex.Message,true); }
        }
        private bool Leave()
        {
            if (!dirty) return true;
            return MessageBox.Show(Window,"此词条尚未保存，放弃本次编辑吗？","术语库",MessageBoxButton.YesNo,
                MessageBoxImage.Question,MessageBoxResult.No)==MessageBoxResult.Yes;
        }
        private void Load(string id,string focus)
        {
            entries=bank.Read();
            history=bank.Mentions();
            int failed;
            var projects=library.List(out failed);
            binding=true;
            project=projects.FirstOrDefault(x=>x.Id==id);
            scope.ItemsSource=new object[]{"通用词 · 所有项目"}.Concat(projects).ToList();
            scope.SelectedItem=(object)project ?? scope.Items[0];
            filter.SelectedIndex=0;
            query.Clear();
            binding=false;
            Filter(focus);
            Notice(failed>0 ? "部分项目无法读取，原数据已保留。" : "翻译和提示只使用匹配的有效词条。通用词跨项目使用，项目同名词优先。时间按发言段记录。",failed>0);
        }
        private void Filter(string focus)
        {
            string text=query.Text.Trim();
            var items=TermBank.Effective(entries,project).Where(t=>t.Scope==Scope &&
                (filter.SelectedIndex==0 || (int)t.Level==filter.SelectedIndex-1) &&
                t.Description.IndexOf(text,StringComparison.OrdinalIgnoreCase)>=0).OrderBy(t=>t.Level).ThenBy(t=>t.Word).ToList();
            Label("Count").Text="词条  ·  "+items.Count;
            Label("SearchHint").Visibility=text.Length==0 ? Visibility.Visible : Visibility.Collapsed;
            Label("Empty").Visibility=items.Count==0 ? Visibility.Visible : Visibility.Collapsed;
            binding=true;
            words.ItemsSource=items;
            words.SelectedItem=items.FirstOrDefault(t=>t.Id==focus) ?? items.FirstOrDefault();
            binding=false;
            Display(words.SelectedItem as BankTerm);
            if (selected!=null) words.ScrollIntoView(selected);
        }
        private void Display(BankTerm item)
        {
            binding=true;
            selected=item;
            original=item==null ? null : entries.FirstOrDefault(x=>x.Id==item.Id);
            Box("Word").Text=item==null ? "" : item.Word;
            Box("Meaning").Text=item==null ? "" : item.Meaning;
            Box("Aliases").Text=item==null ? "" : item.Aliases;
            level.SelectedIndex=item==null ? (int)TermLevel.Fixed : (int)item.Level;
            Label("EditTitle").Text=item==null ? "新建词条" : "用词与译法";
            Label("Origin").Text=item==null ? "例如 SEP、标准必要专利、S E P。保存后在当前范围生效。" :
                "来源  "+item.Origin+"    ·    改动用于后续处理，已有稿件保持原样。";
            var hits=history.Where(m=>item!=null && m.TermId==item.Id).ToList();
            Label("Stats").Text=hits.Select(m=>m.History.Started).Distinct().Count()+" 场会议   ·   "+hits.Count+" 条记录";
            Get<ListBox>("History").ItemsSource=hits;
            Label("NoHistory").Visibility=hits.Count==0 ? Visibility.Visible : Visibility.Collapsed;
            binding=dirty=false;
        }
        private void Save()
        {
            var item=selected==null ? new BankTerm {Scope=Scope} : selected.Copy();
            item.Word=Box("Word").Text;
            item.Meaning=Box("Meaning").Text;
            item.Aliases=Box("Aliases").Text;
            item.Level=(TermLevel)level.SelectedIndex;
            bank.Save(item,original);
            Changed=true;
            Load(Scope,item.Id);
            Notice("已保存。需要更新已有逐字稿时，请在对应会议重新校对。");
        }
    }
}
