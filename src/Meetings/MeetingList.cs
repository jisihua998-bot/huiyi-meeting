using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace Huiyi
{
    internal sealed class MeetingList
    {
        private const string Help = "双击打开会议，点击列名排序。按住 Ctrl 或 Shift 多选，Ctrl + A 全选当前结果。";
        private readonly string library;
        private readonly DataGrid grid;
        private readonly TextBox query;
        private readonly ComboBox filter;
        private readonly Action<string> release;
        private ListCollectionView view;
        private string destination;
        private bool editing;
        internal readonly Window Window;
        internal bool Busy { get; private set; }
        internal string Active { get; private set; }
        internal string Chosen { get; private set; }

        private T Get<T>(string name) where T : FrameworkElement { return (T)Window.FindName(name); }
        private MeetingEntry Selected { get { return grid.SelectedItems.Count == 1 ? grid.SelectedItem as MeetingEntry : null; } }

        internal MeetingList(string library, string active, Action<string> release)
        {
            this.library = library;
            this.release = release;
            Active = active;
            Window = Assets.Read<Window>("MeetingList.xaml");
            Window.Icon = Assets.Mark();
            var area = SystemParameters.WorkArea;
            Window.Width = Math.Min(Window.Width, area.Width - 16);
            Window.Height = Math.Min(Window.Height, area.Height - 16);
            grid = Get<DataGrid>("Records");
            query = Get<TextBox>("Query");
            filter = Get<ComboBox>("Filter");
            query.TextChanged += delegate { Filter(); };
            filter.SelectionChanged += delegate { Filter(); };
            grid.SelectionChanged += delegate { Selection(); };
            grid.MouseDoubleClick += (s,e) => {
                if (ItemsControl.ContainerFromElement(grid, e.OriginalSource as DependencyObject) is DataGridRow) Choose();
            };
            grid.PreviewKeyDown += (s,e) => { if (e.Key == Key.Enter) { e.Handled = true; Choose(); } };
            Get<Button>("Open").Click += delegate { Choose(); };
            Get<Button>("Refresh").Click += async delegate { await Refresh(); };
            Get<Button>("ChangeDefault").Click += async delegate {
                var path = Pick("选择新录音和导入会议的默认保存目录。已有会议保留原位。", true);
                if (path != null) await SetDefault(path);
            };
            Get<Button>("ResetDefault").Click += async delegate { await SetDefault(library); };
            Get<Button>("AddFolder").Click += async delegate {
                var path = Pick("选择包含多场会议的上级目录，也可选择一场会议的目录。", false);
                if (path != null) await AddFolder(path);
            };
            Get<Button>("ShowDefault").Click += delegate { ShowFolder(destination); };
            Get<Button>("ShowFolder").Click += delegate { if (Selected != null) ShowFolder(Selected.Folder); };
            Get<Button>("ShowDrafts").Click += delegate { if (Selected != null) ShowFolder(Selected.Drafts); };
            Get<Button>("Rename").Click += delegate { Edit(true); };
            Get<Button>("CancelName").Click += delegate { Edit(false); };
            Get<Button>("SaveName").Click += async delegate { await Rename(); };
            Window.PreviewKeyDown += async (s,e) => {
                if (!editing && e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
                {
                    e.Handled = true;
                    query.Focus();
                    query.SelectAll();
                    return;
                }
                if (editing && e.Key == Key.Escape) { e.Handled = true; Edit(false); }
                if (editing && e.Key == Key.Enter) { e.Handled = true; await Rename(); }
            };
            Get<Button>("Move").Click += async delegate {
                var path = Pick("选择要移入的上级目录，每场会议会保留独立文件夹。", true);
                if (path != null) await Move(path);
            };
            Get<Button>("ToDefault").Click += async delegate { await Move(destination); };
            Get<Button>("Delete").Click += async delegate { await Delete(); };
            Window.Closing += (s,e) => { if (Busy) e.Cancel = true; };
            Window.Loaded += async delegate { await Refresh(active); };
        }

        private void Message(string text, bool error = false)
        {
            var label = Get<TextBlock>("Status");
            label.Text = text;
            label.Foreground = error ? Brushes.Sienna : (Brush)Window.FindResource("Muted");
        }

        private void ShowFolder(string path)
        {
            try
            {
                if (!Directory.Exists(path)) throw new MeetingError("此目录当前不可用，请检查磁盘连接。");
                Process.Start(new ProcessStartInfo(path) {UseShellExecute=true});
            }
            catch (Exception ex) { Message(ex.Message, true); }
        }

        private string Pick(string description, bool create)
        {
            using (var pick = new Forms.FolderBrowserDialog {Description=description, ShowNewFolderButton=create})
            {
                if (Directory.Exists(destination)) pick.SelectedPath = destination;
                return pick.ShowDialog() == Forms.DialogResult.OK ? pick.SelectedPath : null;
            }
        }

        private void Selection()
        {
            var one = Selected;
            int count = grid.SelectedItems.Count;
            Get<Button>("Open").IsEnabled = Get<Button>("ShowFolder").IsEnabled =
                Get<Button>("Rename").IsEnabled = Get<Button>("Delete").IsEnabled = one != null;
            Get<Button>("ShowDrafts").IsEnabled = one != null && Directory.Exists(one.Drafts);
            Get<Button>("Move").IsEnabled = count > 0;
            Get<Button>("ToDefault").IsEnabled = destination != null && grid.SelectedItems.Cast<MeetingEntry>()
                .Any(item => !MeetingLibraries.Same(Path.GetDirectoryName(item.Folder), destination));
            Get<TextBlock>("Location").Text = one != null ? one.Folder : count == 0 ? "选择会议查看保存位置" :
                "已选 " + count + " 场会议  ·  " + Total(grid.SelectedItems.Cast<MeetingEntry>());
        }

        private void Filter(string prefer = null)
        {
            if (view == null) return;
            string needle = query.Text.Trim();
            string source = filter.SelectedIndex <= 0 ? null : ((ComboBoxItem)filter.SelectedItem).Content.ToString();
            view.Filter = item => {
                var row = (MeetingEntry)item;
                return (source == null || source == row.Source) &&
                    (row.Title.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0 ||
                     row.Folder.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0);
            };
            Get<TextBlock>("Count").Text = view.Count + " 场";
            var empty = Get<TextBlock>("Empty");
            empty.Text = view.SourceCollection.Cast<MeetingEntry>().Any() ? "没有匹配的会议，试试其他名称或来源。" : "暂无会议。可以录音、导入文件或添加已有目录。";
            empty.Visibility = view.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            grid.UnselectAll();
            var pick = view.Cast<MeetingEntry>().FirstOrDefault(x => MeetingLibraries.Same(x.Folder, prefer));
            if (pick != null) { grid.SelectedItem = pick; grid.ScrollIntoView(pick); }
            Selection();
        }

        private static string Total(IEnumerable<MeetingEntry> entries)
        {
            return MeetingEntry.FormatSize(entries.Where(x => x.Bytes >= 0).Sum(x => x.Bytes))
                + (entries.Any(x => x.Bytes < 0) ? "（部分未统计）" : "");
        }

        private void Choose()
        {
            if (Busy || editing || Selected == null) return;
            Chosen = Selected.Folder;
            Window.Close();
        }

        private async Task Refresh(string prefer = null, Func<Task<string>> change = null)
        {
            if (Busy) return;
            Busy = true;
            ((FrameworkElement)Window.Content).IsEnabled = false;
            string error = null;
            try
            {
                if (prefer == null && Selected != null) prefer = Selected.Folder;
                Message("正在更新会议列表…");
                if (change != null)
                {
                    try { prefer = await change() ?? prefer; }
                    catch (Exception ex) { error = ex.Message; }
                }
                string path = null;
                string free = "默认目录不可用";
                var records = await Task.Run(() => {
                    try
                    {
                        Directory.CreateDirectory(library);
                        path = MeetingLibraries.DefaultFolder(library);
                        if (Directory.Exists(path))
                        {
                            var drive = new DriveInfo(Path.GetPathRoot(path));
                            free = "默认盘可用 " + MeetingEntry.FormatSize(drive.AvailableFreeSpace);
                        }
                    }
                    catch (Exception ex) { if (error == null) error = ex.Message; }
                    var rows = MeetingLibraries.List(library);
                    foreach (var row in rows) row.Inspect();
                    return rows;
                });
                destination = path;
                Get<TextBlock>("DefaultPath").Text = path ?? "请重新选择默认目录";
                Get<Button>("ResetDefault").IsEnabled = !MeetingLibraries.Same(path, library);
                Get<Button>("ShowDefault").IsEnabled = path != null;
                Get<TextBlock>("Stats").Text = "共 " + records.Count + " 场     ·     已用 " + Total(records) + "     ·     " + free;
                var order = view == null || view.SortDescriptions.Count == 0 ?
                    new SortDescription("Started", ListSortDirection.Descending) : view.SortDescriptions[0];
                view = new ListCollectionView(records);
                view.SortDescriptions.Add(order);
                grid.ItemsSource = view;
                foreach (var column in grid.Columns)
                    column.SortDirection = column.SortMemberPath == order.PropertyName ? (ListSortDirection?)order.Direction : null;
                Filter(prefer);
                if (error != null) Message(error, true);
                else if (change == null) Message(Help);
            }
            catch (Exception ex) { Message(ex.Message, true); }
            finally { Busy = false; ((FrameworkElement)Window.Content).IsEnabled = true; }
        }

        internal Task SetDefault(string path)
        {
            return Refresh(null, async () => {
                await Task.Run(() => MeetingLibraries.SetDefault(library, path));
                Message("新录音和导入会议将保存到所选目录，已有会议保留原位。");
                return null;
            });
        }

        internal Task AddFolder(string path)
        {
            return Refresh(null, async () => {
                var first = await Task.Run(() => {
                    bool single = File.Exists(Path.Combine(path, "meeting.json"));
                    var folder = MeetingLibraries.CheckLibrary(single ? Path.GetDirectoryName(path) : path);
                    var entries = MeetingArchive.List(folder);
                    var found = entries.FirstOrDefault(e => !single || MeetingLibraries.Same(e.Folder, path));
                    if (found == null) throw new MeetingError("未找到会议记录。请选择包含 meeting.json 的会议目录或它的上一级。");
                    MeetingLibraries.Remember(library, folder);
                    return found.Folder;
                });
                query.Clear(); filter.SelectedIndex = 0;
                Message("已添加会议目录，录音和稿件仍在原位置。");
                return first;
            });
        }

        private void Edit(bool enable)
        {
            if (enable && Selected == null) return;
            editing = enable;
            Get<DockPanel>("Actions").Visibility = enable ? Visibility.Collapsed : Visibility.Visible;
            Get<DockPanel>("Edit").Visibility = enable ? Visibility.Visible : Visibility.Collapsed;
            foreach (var child in ((Grid)Window.Content).Children.Cast<FrameworkElement>())
                if (Grid.GetRow(child) < 5) child.IsEnabled = !enable;
            if (!enable) { Message(Help); return; }
            var name = Get<TextBox>("NewName");
            name.Text = Selected.Title; name.Focus(); name.SelectAll();
            Message("只修改会议名称，原目录名和文件路径保持不变。");
        }

        private async Task Rename()
        {
            var entry = Selected;
            if (Busy || entry == null) return;
            string title = Get<TextBox>("NewName").Text.Trim();
            if (title.Length == 0) { Message("会议名称不能为空。", true); return; }
            Edit(false);
            if (entry.Title == title) return;
            await Refresh(entry.Folder, () => {
                release(entry.Folder);
                MeetingStorage.Rename(entry, title);
                query.Clear();
                Message("会议已改名，文件位置保持不变。");
                return Task.FromResult(entry.Folder);
            });
        }

        private bool Confirm(string text, string caption)
        {
            return MessageBox.Show(Window, text, caption, MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) == MessageBoxResult.Yes;
        }

        private async Task Move(string path)
        {
            var rows = grid.SelectedItems.Cast<MeetingEntry>().Where(e =>
                !MeetingLibraries.Same(Path.GetDirectoryName(e.Folder), path)).ToList();
            if (rows.Count == 0) { Message("所选会议已经保存在该目录。"); return; }
            string label = rows.Count == 1 ? "「" + rows[0].Title + "」" : rows.Count + " 场会议";
            if (!Confirm("将" + label + "（" + Total(rows) + "）移至以下目录？\n\n" + path +
                "\n\n录音、稿件和历史版本会一起移动。已在目标目录的会议会跳过。", "移动会议")) return;
            await MoveSelected(rows, path);
        }

        internal Task MoveSelected(List<MeetingEntry> rows, string path)
        {
            return Refresh(null, async () => {
                var folder = MeetingLibraries.CheckLibrary(path);
                MeetingLibraries.Remember(library, folder);
                int done = 0;
                string focus = null;
                var errors = new List<string>();
                foreach (var entry in rows)
                {
                    Message("正在移动 " + (done + errors.Count + 1) + " / " + rows.Count + "   " + entry.Title);
                    try
                    {
                        release(entry.Folder);
                        string moved = await Task.Run(() => MeetingStorage.Move(entry, folder));
                        if (MeetingLibraries.Same(Active, entry.Folder)) Active = moved;
                        if (focus == null) focus = moved;
                        done++;
                    }
                    catch (Exception ex) { errors.Add(entry.Title + "  " + ex.Message); }
                }
                string result = "已移动 " + done + " 场会议。";
                if (errors.Count != 0) result += "另有 " + errors.Count + " 场未完成。\n" + String.Join("\n", errors);
                Message(result, errors.Count != 0);
                return focus;
            });
        }

        private async Task Delete()
        {
            var entry = Selected;
            if (entry == null || !Confirm("确认将「" + entry.Title + "」的整个会议文件夹移入 Windows 回收站？\n\n" +
                entry.Folder + "\n\n将一并移除录音、逐字稿、纪要及目录内其他文件。目录外的导入原件不受影响。" +
                "若 Windows 提示永久删除，请取消并检查存储位置。", "删除会议")) return;
            await Refresh(null, () => {
                release(entry.Folder);
                MeetingStorage.Recycle(entry, folder => MeetingStorage.SendToRecycleBin(folder, new WindowInteropHelper(Window).Handle));
                if (MeetingLibraries.Same(Active, entry.Folder)) Active = null;
                Message("已移除「" + entry.Title + "」。");
                return Task.FromResult<string>(null);
            });
        }
    }
}
