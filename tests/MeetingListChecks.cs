using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Huiyi
{
    internal static partial class Checks
    {
        private static void ExpectMeetingError(Action operation, string failure)
        {
            try { operation(); }
            catch (MeetingError) { return; }
            throw new Exception(failure);
        }

        private static string ListSample(string library, string name, string source, int minutes)
        {
            using (var meeting = MeetingArchive.Create(library, name, new[] {new MeetingTrack {Id=source, Label=source}}))
            {
                meeting.FinalizeRecording(minutes * 60000L);
                return meeting.Folder;
            }
        }

        private static async Task MeetingListChecks(string root)
        {
            string home = Path.Combine(root,"list");
            string old = Path.Combine(root,"old");
            string custom = Directory.CreateDirectory(Path.Combine(root,"new")).FullName;
            string target = Directory.CreateDirectory(Path.Combine(root,"project")).FullName;
            string external = Path.Combine(custom,"original.m4a");
            File.WriteAllText(external,"external audio");
            string a = ListSample(home,"项目讨论","mic",48);
            string b = ListSample(old,"需求评审","file",125);
            string audio = Path.Combine(b, "file-00000.wav");
            using (var pcm = new MemoryStream())
            {
                byte[] frame = Tone();
                for (int i=0; i<120; i++) pcm.Write(frame,0,frame.Length);
                File.WriteAllBytes(audio,AudioTranscription.Wave(pcm));
            }
            byte[] originalAudio = File.ReadAllBytes(audio);
            string c = ListSample(old,"项目讨论","play",53);
            Directory.CreateDirectory(Path.Combine(b,"稿件"));
            File.WriteAllText(Path.Combine(b,"稿件",MeetingMinutes.DraftName("GPT")), "notes");
            File.WriteAllText(Path.Combine(b,"transcript.json"),"untouched");
            File.WriteAllText(Path.Combine(c,"transcript.json"),"untouched");
            MeetingLibraries.Remember(home,old);
            MeetingLibraries.Remember(home,old + Path.DirectorySeparatorChar);
            var list = new MeetingList(home,b,folder=>{});
            var window = list.Window;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = window.Top = -15000;
            window.ShowActivated = false;
            window.Show();
            try
            {
                for (int i=0; i<200 && list.Busy; i++) await Task.Delay(20);
                var grid = (DataGrid)window.FindName("Records");
                var search = (TextBox)window.FindName("Query");
                var filter = (ComboBox)window.FindName("Filter");
                var status = (TextBlock)window.FindName("Status");
                Must(!list.Busy && grid.Items.Count==3 && grid.SelectedItem!=null, "List load or duplicate library: " + status.Text);
                var chosen = (MeetingEntry)grid.SelectedItem;
                Must(chosen.Folder==b && chosen.Stage=="已生成纪要" && chosen.Bytes>0 && chosen.Duration=="02:05:00" &&
                    chosen.Source=="导入录音" && File.ReadAllText(Path.Combine(b,"transcript.json"))=="untouched",
                    "List metadata missing or opening the list changed a draft.");
                Snap(window, Path.Combine(root,"meeting-list.png"));
                search.Text = "项目";
                Must(grid.Items.Count==2, "Search merged distinct meetings with the same title.");
                filter.SelectedIndex = 2;
                Must(grid.Items.Count==0, "Search and source filters did not combine.");
                search.Clear();
                Must(grid.Items.Count==1, "Import filter did not match phone audio.");
                filter.SelectedIndex = 0;
                grid.SelectAll();
                Must(!((Button)window.FindName("Delete")).IsEnabled && ((Button)window.FindName("Move")).IsEnabled,
                    "Batch move must not enable batch deletion.");
                window.Width = 720; window.Height = 484;
                await Task.Delay(120);
                Snap(window, Path.Combine(root,"meeting-list-small.png"));
                grid.UnselectAll();
                grid.SelectedItem=chosen;
                Press((Button)window.FindName("Rename"));
                ((TextBox)window.FindName("NewName")).Text = "年度评审";
                Press((Button)window.FindName("SaveName"));
                for (int i=0; i<200 && list.Busy; i++) await Task.Delay(20);
                Must(MeetingArchive.ReadManifest(b).Title=="年度评审", "Inline rename failed. " + status.Text);
                await list.SetDefault(custom);
                Must(MeetingLibraries.ForWriting(home)==custom && Directory.Exists(a) && Directory.Exists(b), "Default change moved old records.");
                string added = ListSample(MeetingLibraries.ForWriting(home),"导入样本","file",15);
                await list.SetDefault(home);
                Must(MeetingLibraries.ForWriting(home)==home && grid.Items.Count==4, "Reset lost a former default location.");
                await list.AddFolder(b);
                Must(grid.Items.Count==4, "Adding a single existing meeting duplicated the library.");
                string extra = ListSample(Path.Combine(root,"extra"),"旧版会议","mic",12);
                await list.AddFolder(Path.GetDirectoryName(extra));
                Must(grid.Items.Count==5, "Adding an existing library did not discover meetings.");
                var batch = grid.Items.Cast<MeetingEntry>().Where(e=>e.Folder==b || e.Folder==c).ToList();
                await list.MoveSelected(batch,target);
                string moved = Path.Combine(target,Path.GetFileName(b));
                Must(!Directory.Exists(b) && !Directory.Exists(c) && Directory.Exists(moved) && list.Active==moved &&
                    MeetingLibraries.List(home).Count==5 && grid.Items.Count==5, "Batch move or selection lost. " + status.Text);
                var item = MeetingLibraries.List(home).Single(e=>e.Folder==moved);
                ExpectMeetingError(()=>MeetingLibraries.SetDefault(home,Path.Combine(moved,"稿件")), "Nested library accepted.");
                ExpectMeetingError(()=>MeetingStorage.Move(item,moved), "Self-move accepted.");
                string media = Path.Combine(moved,"file-00000.wav");
                using (File.Open(media, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    try
                    {
                        MeetingStorage.Move(item,custom,true);
                        throw new Exception("An exclusively locked audio file was moved.");
                    }
                    catch (IOException) { }
                }
                Must(File.ReadAllBytes(media).SequenceEqual(originalAudio) && Directory.Exists(moved) &&
                    !Directory.Exists(Path.Combine(custom,Path.GetFileName(moved))) && Directory.GetDirectories(custom,".move-*").Length==0,
                    "Failed cross-volume copy altered source files, exposed a partial record or leaked staging data.");
                string testDrive = Environment.GetEnvironmentVariable("HUIYI_TEST_TRANSFER_DIR");
                string copy;
                if (!String.IsNullOrWhiteSpace(testDrive) && !MeetingLibraries.Same(Path.GetPathRoot(testDrive),Path.GetPathRoot(home)))
                {
                    var other = Directory.CreateDirectory(Path.Combine(testDrive,"transfer-check-"+Guid.NewGuid().ToString("N")));
                    var transferred = MeetingStorage.Move(item, other.FullName);
                    Must(!Directory.Exists(moved) && Directory.Exists(transferred), "Cross-volume publication failed.");
                    copy = MeetingStorage.Move(MeetingArchive.List(other.FullName).Single(),custom);
                    other.Delete();
                    Console.WriteLine("PASS  verified meeting round trip between " + Path.GetPathRoot(testDrive) + " and " + Path.GetPathRoot(home));
                }
                else copy = MeetingStorage.Move(item,custom,true);
                Must(!Directory.Exists(moved) && File.ReadAllBytes(Path.Combine(copy,"file-00000.wav")).SequenceEqual(originalAudio) &&
                    File.ReadAllText(Path.Combine(copy,"稿件",MeetingMinutes.DraftName("GPT")))=="notes" &&
                    File.ReadAllText(Path.Combine(copy,"transcript.json"))=="untouched", "Verified transfer lost a file.");
                Directory.CreateDirectory(moved);
                item=MeetingLibraries.List(home).Single(e=>e.Folder==copy);
                ExpectMeetingError(()=>MeetingStorage.Move(item,target), "Move overwrote a collision.");
                using (MeetingArchive.LockFolder(copy))
                {
                    ExpectMeetingError(()=>MeetingStorage.Rename(item,"overwritten"), "Locked meeting renamed.");
                    ExpectMeetingError(()=>MeetingStorage.Move(item,home), "Locked meeting moved.");
                    ExpectMeetingError(()=>MeetingStorage.Recycle(item,f=>{throw new Exception("Locked meeting recycled.");}), "Missing archive lock.");
                }
                var stale=MeetingLibraries.List(home).Single(e=>e.Folder==copy);
                MeetingStorage.Rename(item,"校对会议");
                ExpectMeetingError(()=>MeetingStorage.Recycle(stale,f=>{throw new Exception("Stale selection recycled.");}), "Stale selection accepted.");
                // Use a private test destination instead of changing the user's Windows recycle bin.
                string bin = Path.Combine(root,"simulated-bin");
                MeetingStorage.Recycle(item, folder=>Directory.Move(folder,bin));
                Must(!Directory.Exists(copy) && Directory.Exists(added) && Directory.Exists(a) && File.ReadAllText(external)=="external audio"
                    && MeetingLibraries.List(home).Count==4, "Recycle touched a sibling or original recording.");
                var offline = Directory.CreateDirectory(Path.Combine(root,"offline")).FullName;
                MeetingLibraries.SetDefault(home,offline);
                Directory.Move(offline,offline+"-removed");
                ExpectMeetingError(()=>MeetingLibraries.ForWriting(home), "Unavailable storage silently redirected recordings.");
                MeetingLibraries.SetDefault(home,home);
            }
            finally { window.Close(); }
            Console.WriteLine("PASS  meeting list, storage settings, filters, rename, batch/verified moves, collision, locking and isolated recycle");
        }
    }
}
