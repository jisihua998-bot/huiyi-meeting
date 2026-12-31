using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Win32;

namespace Huiyi
{
    internal sealed partial class MainDesk
    {
        private MaterialsDesk materialsDesk;
        private void InitializeMaterials()
        {
            var library = new MaterialLibrary(settings.MaterialsRoot);
            try
            {
                string id = library.ActiveId();
                if (id != "") ProjectLabel(library.Load(id).Name);
            }
            catch (Exception) { ProjectLabel(""); }
            Get<Button>("Materials").Click += delegate { OpenMaterials(false); };
            Get<Button>("FindMaterials").Click += delegate { OpenMaterials(true); };
            Window.Closing += delegate(object sender, CancelEventArgs e) {
                if (materialsDesk != null && !e.Cancel)
                {
                    materialsDesk.Window.Close();
                    if (materialsDesk != null) e.Cancel = true;
                }
            };
        }
        private void ProjectLabel(string name)
        {
            CheckAdviceProject();
            var title = Get<TextBlock>("ProjectTitle");
            title.Text = String.IsNullOrEmpty(name) ? "" : "项目  ·  " + name;
            title.ToolTip = title.Text;
        }
        private string CurrentQuestion()
        {
            if (selectedReply == null) return "";
            var question = selectedReply.Question;
            return (question.English + " " + question.Chinese).Replace('\r', ' ').Replace('\n', ' ').Trim();
        }
        internal MaterialsDesk PrepareMaterials()
        {
            if (materialsDesk == null)
            {
                materialsDesk = new MaterialsDesk(settings.MaterialsRoot, CurrentQuestion, ProjectLabel);
                materialsDesk.Window.Owner = Window;
                materialsDesk.Window.Closed += delegate { materialsDesk = null; };
            }
            return materialsDesk;
        }
        private void OpenMaterials(bool useQuestion)
        {
            try
            {
                var panel = PrepareMaterials();
                if (!panel.Window.IsVisible) panel.Window.Show();
                if (panel.Window.WindowState == WindowState.Minimized) panel.Window.WindowState = WindowState.Normal;
                if (panel.Window.ShowActivated) panel.Window.Activate();
                if (useQuestion) panel.UseQuestion();
            }
            catch (Exception ex) { MessageBox.Show(Window, "无法打开会议资料。\n" + ex.Message, "译席"); }
        }
    }

    internal sealed class MaterialsDesk
    {
        internal readonly Window Window;
        private readonly MaterialLibrary library;
        private readonly Func<string> question;
        private readonly Action<string> updateLabel;
        private readonly ComboBox picker;
        private readonly ListBox files, results;
        private readonly TextBox query, preview;
        private MaterialProject project;
        private CancellationTokenSource work;
        private bool binding, dirty, closed, showingResults;
        private int previewVersion;
        private List<Passage> passages;
        private string source;
        private int position;
        private string details;
        private const string Help = "拖入文件或点击“导入文件”。本机保存文字副本，更新和移除均不改动原件。";
        private const string Welcome = "先填写项目名并保存，再导入资料。";
        private const string Formats = "支持 DOCX、PPTX（含备注）、XLSX、文字版 PDF、TXT、MD、CSV";

        private T Get<T>(string name) where T : FrameworkElement { return (T)Window.FindName(name); }
        private Button Button(string name) { return Get<Button>(name); }
        private TextBox Box(string name) { return Get<TextBox>(name); }
        private static Visibility Show(bool yes) { return yes ? Visibility.Visible : Visibility.Collapsed; }
        private MaterialFile Selected { get { return files.SelectedItem as MaterialFile; } }
        private bool Saved { get { return project != null && project.Revision != null; } }

        internal MaterialsDesk(string root, Func<string> question, Action<string> updateLabel)
        {
            library = new MaterialLibrary(root);
            this.question = question;
            this.updateLabel = updateLabel;
            Window = Assets.Read<Window>("Materials.xaml");
            Window.Icon = Assets.Mark();
            var area = SystemParameters.WorkArea;
            Window.Width = Math.Min(Window.Width, area.Width - 12);
            Window.Height = Math.Min(Window.Height, area.Height - 12);
            picker = Get<ComboBox>("ProjectPicker");
            files = Get<ListBox>("Files");
            results = Get<ListBox>("Results");
            query = Box("Query");
            preview = Box("Preview");
            foreach (string field in new[] { "ProjectName", "Background", "Terms", "Limits" })
                Box(field).TextChanged += delegate {
                    if (binding) return;
                    dirty = true;
                    Button("SaveProject").Content = "保存并使用";
                    if (showingResults) ShowFiles();
                    Notice("项目内容有修改，请保存后再检索。");
                };
            picker.SelectionChanged += delegate {
                if (!binding) Switch(picker.SelectedItem as MaterialProject);
            };
            Button("NewProject").Click += delegate { Switch(null); };
            Button("Detach").Click += delegate { Switch(null, true); };
            Button("SaveProject").Click += delegate { Save(); };
            Button("DeleteProject").Click += delegate { Delete(); };
            Button("Import").Click += delegate { Pick(false); };
            Button("Replace").Click += delegate { Pick(true); };
            Button("Remove").Click += delegate { Modify(true); };
            Button("Toggle").Click += delegate { Modify(false); };
            Button("BackToFiles").Click += delegate { ShowFiles(); Notice(Help); };
            Button("Search").Click += delegate { Search(); };
            Button("UseQuestion").Click += delegate { UseQuestion(); };
            query.TextChanged += delegate {
                Get<TextBlock>("QueryHint").Visibility = Show(query.Text.Length == 0);
                if (showingResults) ShowFiles();
            };
            Window.PreviewKeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Key != Key.F || Keyboard.Modifiers != ModifierKeys.Control || !query.IsEnabled) return;
                e.Handled = true;
                query.Focus();
                query.SelectAll();
            };
            query.PreviewKeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Key == Key.Escape && query.Text.Length > 0)
                {
                    e.Handled = true;
                    query.Clear();
                    Notice(Help);
                }
                if (e.Key == Key.Return) { e.Handled = true; if (!e.IsRepeat) Search(); }
            };
            Button("CopyText").Click += delegate {
                try { Clipboard.SetText(preview.Text); Notice("已复制当前段落。"); }
                catch (Exception) { Notice("剪贴板忙，请重试。", true); }
            };
            Button("Next").Click += delegate { Display(position + 1); };
            Button("Previous").Click += delegate { Display(position - 1); };
            Button("Details").Click += delegate { MessageBox.Show(Window, details, "会议资料 · 详情"); };
            Button("CancelWork").Click += delegate { if (work != null) { work.Cancel(); Notice("正在取消…"); } };
            files.SelectionChanged += delegate { if (!binding && !showingResults) Browse(); };
            results.SelectionChanged += delegate {
                var hit = results.SelectedItem as MaterialHit;
                if (hit != null && showingResults) Preview(hit.Source, hit.Parts, hit.Index);
            };
            Window.PreviewDragOver += delegate(object sender, DragEventArgs e) {
                if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
                e.Effects = work == null ? DragDropEffects.Copy : DragDropEffects.None;
                e.Handled = true;
            };
            Window.PreviewDrop += async delegate(object sender, DragEventArgs e) {
                if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
                e.Handled = true;
                var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (work == null && paths != null) await Import(paths, null);
            };
            Window.Closing += delegate(object sender, CancelEventArgs e) {
                if (!AllowLeave()) { e.Cancel = true; return; }
                if (work != null) work.Cancel();
            };
            Window.Closed += delegate { closed = true; previewVersion++; };
            Reload(library.ActiveId());
        }

        private void Notice(string message, bool warning = false, string more = "")
        {
            var label = Get<TextBlock>("Notice");
            label.Text = message;
            label.ToolTip = message;
            label.Foreground = warning ? System.Windows.Media.Brushes.Sienna :
                (System.Windows.Media.Brush)Window.FindResource("Muted");
            details = more;
            Button("Details").Visibility = Show(more.Length > 0);
        }
        private void Reload(string id)
        {
            int failed;
            var projects = library.List(out failed);
            binding = true;
            try { picker.ItemsSource = projects; }
            finally { binding = false; }
            Bind(projects.FirstOrDefault(x => x.Id == id));
            if (failed > 0 || (id != "" && !Saved)) Notice("部分项目目录无法读取。请检查本地项目资料，原数据已保留。", true);
        }
        private void Bind(MaterialProject selected)
        {
            project = selected ?? new MaterialProject();
            binding = true;
            try
            {
                picker.SelectedItem = selected;
                Get<TextBlock>("ProjectHint").Text = Saved ? "" : picker.Items.Count == 0 ?
                    "在下方填写项目名并保存" : "选择已有项目，或在下方新建";
                picker.ToolTip = selected == null ? "选择已有项目或填写新项目" : project.Name;
                Box("ProjectName").Text = project.Name;
                Box("Background").Text = project.Background;
                Box("Terms").Text = project.Terms;
                Box("Limits").Text = project.Limits;
                Button("SaveProject").Content = Saved ? "保存修改" : "保存并使用";
                Button("DeleteProject").IsEnabled = Saved;
                Button("Detach").IsEnabled = Saved;
                updateLabel(project.Name);
                dirty = false;
            }
            finally { binding = false; }
            ShowFiles();
            Notice(Saved ? Help : Welcome);
        }
        private bool Save()
        {
            try
            {
                var draft = project.Clone();
                draft.Name = Box("ProjectName").Text;
                draft.Background = Box("Background").Text;
                draft.Terms = Box("Terms").Text;
                draft.Limits = Box("Limits").Text;
                project = library.Save(draft);
                library.Select(project);
                Reload(project.Id);
                Notice("项目已保存在本机。可导入资料，或直接检索项目背景。");
                return true;
            }
            catch (Exception ex) { Notice(ex.Message, true); return false; }
        }
        private bool AllowLeave()
        {
            if (!dirty) return true;
            var answer = MessageBox.Show(Window, "项目内容有未保存的修改。要先保存吗？", "会议资料",
                MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);
            return answer == MessageBoxResult.No || (answer == MessageBoxResult.Yes && Save());
        }
        private void Switch(MaterialProject next, bool detach = false)
        {
            binding = true;
            try { picker.SelectedItem = Saved ? project : null; }
            finally { binding = false; }
            if (!AllowLeave()) return;
            try
            {
                library.Select(next);
                Reload(next == null ? "" : next.Id);
                query.Clear();
                if (next == null) Box("ProjectName").Focus();
                if (detach) Notice("已取消当前项目关联，可在上方切换回已保存的项目。");
            }
            catch (Exception ex) { Notice(ex.Message, true); }
        }
        private void Delete()
        {
            if (!Saved || MessageBox.Show(Window, "将“" + project.Name + "”的项目资料和全部文字副本移到回收站？\n原始文件和会议记录会保留，后续将无法使用该项目检索或生成建议。",
                "删除项目", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            try
            {
                library.Recycle(project, path => MeetingStorage.SendToRecycleBin(path, new WindowInteropHelper(Window).Handle));
                Reload("");
                query.Clear();
                Notice("已将该项目移到回收站。");
            }
            catch (Exception ex) { Notice(ex.Message, true); }
        }

        private bool Ready()
        {
            if (work != null) return false;
            if (dirty || !Saved)
            {
                Notice(dirty ? "请先保存左侧项目修改。" : Welcome, true);
                if (!Saved) Box("ProjectName").Focus();
                return false;
            }
            return true;
        }
        private void Busy(bool busy)
        {
            if (busy) work = new CancellationTokenSource();
            else { work.Dispose(); work = null; }
            Get<DockPanel>("ProjectBar").IsEnabled = Get<Border>("Editor").IsEnabled =
                Get<StackPanel>("FileActions").IsEnabled = Button("Search").IsEnabled =
                Button("UseQuestion").IsEnabled = Button("BackToFiles").IsEnabled = query.IsEnabled = !busy;
            Button("CancelWork").Visibility = Show(busy);
        }
        private async void Pick(bool replace)
        {
            if (!Ready()) return;
            var old = replace ? Selected : null;
            if (replace && old == null) return;
            var dialog = new OpenFileDialog { Multiselect = !replace, CheckFileExists = true,
                Filter = "会议资料|" + MaterialReader.Formats,
                Title = replace ? "选择新版文件，更新 " + old.Name : "导入会议资料 · 可多选" };
            if (dialog.ShowDialog(Window) != true) return;
            if (replace && !String.Equals(Path.GetFileName(dialog.FileName), old.Name, StringComparison.OrdinalIgnoreCase) &&
                MessageBox.Show(Window, "用“" + Path.GetFileName(dialog.FileName) + "”替换“" + old.Name + "”的文字副本？",
                    "更新副本", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            await Import(dialog.FileNames, old);
        }
        internal async Task Import(string[] paths, MaterialFile replace)
        {
            if (!Ready() || paths.Length == 0) return;
            int count = 0;
            var notes = new List<string>();
            string focus = null;
            Busy(true);
            try
            {
                var cancel = work.Token;
                for (int i = 0; i < paths.Length && !cancel.IsCancellationRequested; i++)
                {
                    string path = paths[i], name = Path.GetFileName(path);
                    Notice("正在读取 " + (i + 1) + " / " + paths.Length + "    " + name);
                    try
                    {
                        var before = project;
                        project = await Task.Run(() => library.Import(before, path, replace, cancel));
                        var added = project.Files.First(x => x.Name == name);
                        focus = added.Id;
                        count++;
                        if (added.EmptyPages > 0) notes.Add(name + "    " + added.EmptyPages + " 页未提取到文字，请检查是否为扫描页。");
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex)
                    {
                        string message = ex is InvalidDataException || ex is IOException || ex is UnauthorizedAccessException ?
                            ex.Message : "文件损坏、加密或格式不受支持，请检查后重新导入。";
                        notes.Add(name + "    " + message);
                    }
                    if (closed) return;
                }
                if (closed) return;
                if (count > 0)
                {
                    Reload(project.Id);
                    files.SelectedItem = project.Files.FirstOrDefault(x => x.Id == focus);
                    if (Selected != null) files.ScrollIntoView(Selected);
                }
                string summary = (cancel.IsCancellationRequested ? "已取消。 " : "") + (replace == null ? "已导入 " : "已更新 ") + count + " 份。";
                if (notes.Count > 0) summary += "  " + notes[0];
                Notice(summary, notes.Count > 0, String.Join("\n\n", notes));
            }
            catch (Exception ex) { Notice(ex.Message, true); }
            finally { Busy(false); }
        }
        private void Modify(bool remove)
        {
            var item = Selected;
            if (item == null || !Ready()) return;
            if (remove && MessageBox.Show(Window, "移除“" + item.Name + "”的本地文字副本？原文件将保留。",
                "移除资料", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            try
            {
                project = library.Change(project, item, remove ? null : item.Toggle());
                Reload(project.Id);
                if (!remove) files.SelectedItem = project.Files.First(x => x.Id == item.Id);
                Notice(remove ? "已移除文字副本。" : item.Excluded ? "已重新加入检索。" : "已停用，检索将跳过这份资料。");
            }
            catch (Exception ex) { Notice(ex.Message, true); }
        }

        private void Mode(bool search, string heading, string empty)
        {
            showingResults = search;
            Get<StackPanel>("FileActions").Visibility = files.Visibility = Show(!search);
            Button("BackToFiles").Visibility = results.Visibility = Show(search);
            Get<TextBlock>("ListHeading").Text = heading;
            Get<Border>("NoItems").Visibility = Show(empty.Length > 0);
            Get<TextBlock>("EmptyText").Text = empty;
            Preview(null, null, 0);
        }
        private void ShowFiles()
        {
            binding = true;
            try
            {
                Mode(false, "资料文件  ·  " + project.Files.Count, project.Files.Count == 0 ?
                    (Saved ? "拖入文件，或点击“导入文件”" : Welcome) + "\n" + Formats : "");
                results.ItemsSource = null;
                files.ItemsSource = project.Files;
                if (project.Files.Count > 0 && Selected == null) files.SelectedIndex = 0;
                Button("Import").IsEnabled = Saved;
            }
            finally { binding = false; }
            Browse();
        }
        private async void Browse()
        {
            var file = Selected;
            Button("Replace").IsEnabled = Button("Toggle").IsEnabled = Button("Remove").IsEnabled = file != null;
            Button("Toggle").Content = file != null && file.Excluded ? "启用" : "停用";
            Preview(null, null, 0);
            if (file == null) return;
            var snapshot = project;
            int version = previewVersion;
            try
            {
                var parts = await Task.Run(() => library.Read(snapshot, file));
                if (version == previewVersion) Preview(file.Name, parts, 0);
            }
            catch (Exception)
            {
                if (version == previewVersion) Notice("无法读取“" + file.Name + "”的本地副本，请选中后更新。", true);
            }
        }
        private void Preview(string name, List<Passage> parts, int index)
        {
            previewVersion++;
            passages = parts;
            source = name;
            Display(index);
        }
        private void Display(int index)
        {
            var label = Get<TextBlock>("Source");
            bool valid = passages != null && index >= 0 && index < passages.Count;
            position = index;
            label.Text = valid ? source + "  ·  " + passages[index].Location : "原文预览";
            label.ToolTip = label.Text;
            preview.Text = valid ? passages[index].Text.Replace("\n", "\r\n") : "";
            preview.ScrollToHome();
            var match = results.SelectedItem as MaterialHit;
            if (valid && showingResults && match != null && match.Index == index && match.Length > 0)
            {
                int version = previewVersion;
                preview.Dispatcher.BeginInvoke(new Action(delegate {
                    if (version != previewVersion || index != position) return;
                    int offset = passages[index].Text.Substring(0, match.Offset).Replace("\n", "\r\n").Length;
                    if (offset + match.Length > preview.Text.Length) return;
                    preview.Select(offset, match.Length);
                    int line = preview.GetLineIndexFromCharacterIndex(offset);
                    if (line >= 0 && line < preview.LineCount) preview.ScrollToLine(Math.Max(0, line - 1));
                }), System.Windows.Threading.DispatcherPriority.Loaded);
            }
            Button("Previous").IsEnabled = valid && index > 0;
            Button("Next").IsEnabled = valid && index + 1 < passages.Count;
            Button("CopyText").IsEnabled = valid;
        }
        internal void UseQuestion()
        {
            if (work != null) { Notice("正在处理资料，请稍后再查。"); return; }
            string text = question();
            if (text.Length == 0) { Notice("请先在会议应答中选择一条问题，或手动输入关键词。"); return; }
            query.Text = text;
            Search();
        }
        private async void Search()
        {
            if (!Ready()) return;
            string text = query.Text.Trim();
            if (text.Length == 0) { Notice("请输入关键词，或点击“用当前问题”。"); query.Focus(); return; }
            if (text.Length > 1600) text = text.Substring(0, Char.IsHighSurrogate(text[1599]) ? 1599 : 1600);
            Busy(true);
            Notice("正在检索当前项目…");
            try
            {
                var snapshot = project;
                var cancel = work.Token;
                var found = await Task.Run(() => MaterialSearch.Find(library, snapshot, text, cancel));
                if (closed) return;
                cancel.ThrowIfCancellationRequested();
                Mode(true, "检索结果  ·  " + found.Matches + (found.Matches > 60 ? "（显示前 60 段）" : ""),
                    found.Matches > 0 ? "" : "当前项目没有匹配段落。\n试试更短的关键词，或补充中英术语。");
                results.ItemsSource = found.Hits;
                if (found.Hits.Count > 0) results.SelectedIndex = 0;
                if (found.Errors.Count > 0)
                    Notice("部分资料副本无法读取，请使用“更新副本”。", true, String.Join("\n", found.Errors));
                else Notice("按关键词匹配度排列。点击结果查看原文，可用上一段和下一段核对上下文。");
            }
            catch (OperationCanceledException) { Notice("已取消检索。"); }
            catch (Exception ex) { Notice("检索失败。" + ex.Message, true); }
            finally { Busy(false); }
        }
    }
}
