using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace Huiyi
{
    internal sealed partial class MeetingDesk
    {
        private string nextProject="", nextName="";
        private void RefreshLink()
        {
            var k=archive==null ? null : archive.Knowledge;
            string message=k==null ? "未打开会议" : k.Problem.Length>0 ? k.Problem : "本场  ·  "+(k.Linked ? k.Project.Name : "通用词");
            if (nextProject.Length>0) message+="      下场  ·  "+nextName;
            var label=Get<TextBlock>("ProjectLink");
            label.Text=message;
            label.ToolTip=message+"。仅本地保存关联。使用云端校对与纪要会发送匹配词和已关联的资料片段。";
        }
        private void ManageBank()
        {
            if (Busy) return;
            var desk=new BankDesk(settings,archive);
            desk.Window.Owner=Window;
            desk.Window.ShowDialog();
            if (archive!=null && desk.Changed)
            {
                archive.Knowledge.Refresh();
                RefreshLink();
                ShowMinutes();
                SetStatus("术语库已更新。可点「校对专业用词」重新校对当前会议。");
            }
        }
        private void PickProject()
        {
            if (Busy) return;
            var window=Assets.Read<Window>("LinkProject.xaml");
            window.Owner=Window;
            window.Icon=Window.Icon;
            var current=(RadioButton)window.FindName("This");
            var next=(RadioButton)window.FindName("Next");
            var picker=(ComboBox)window.FindName("Projects");
            var summary=(TextBlock)window.FindName("Summary");
            var save=(Button)window.FindName("Apply");
            var materials=new MaterialLibrary(settings.MaterialsRoot);
            int failed;
            var projects=materials.List(out failed);
            picker.ItemsSource=new object[]{"不关联项目 · 仅使用通用词"}.Concat(projects).ToList();
            current.IsEnabled=archive!=null;
            ((TextBlock)window.FindName("Title")).Text=archive==null ? "当前没有打开的会议" : "本场  ·  "+archive.Manifest.Title;
            Action select=delegate {
                string chosen=current.IsChecked==true && archive!=null ? archive.Knowledge.ProjectId : nextProject;
                if (chosen=="") chosen=materials.ActiveId();
                picker.SelectedItem=(object)projects.FirstOrDefault(p=>p.Id==chosen) ?? picker.Items[0];
            };
            picker.SelectionChanged+=delegate {
                var project=picker.SelectedItem as MaterialProject;
                summary.Text=projects.Count==0 ? "请先在主窗口的「会议资料」中新建并保存项目。" :
                    project==null ? "不发送项目资料。通用词仍会用于翻译与校对。" :
                    "启用资料 "+project.Files.Count(f=>!f.Excluded)+" 份   ·   "+settings.Selected+"   ·   "+settings.Active.MeetingModel;
                save.Content=project==null ? "不关联" : "保存关联";
            };
            current.Checked+=delegate { select(); };
            next.Checked+=delegate { select(); };
            if (archive==null) next.IsChecked=true; else current.IsChecked=true;
            save.Click+=delegate { window.DialogResult=true; };
            if (window.ShowDialog()!=true) return;
            var selected=picker.SelectedItem as MaterialProject;
            string id=selected==null ? "" : selected.Id;
            if (current.IsChecked==true)
            {
                archive.Knowledge.Bind(id);
                ShowMinutes();
                SetStatus("已保存本场设置。已有稿件保持不变，再次校对或生成纪要时生效。");
            }
            else
            {
                nextProject=id;
                nextName=selected==null ? "" : selected.Name;
                SetStatus("已设置下一次录音或导入的参考项目，使用后自动清空。");
            }
            RefreshLink();
        }
    }
}
