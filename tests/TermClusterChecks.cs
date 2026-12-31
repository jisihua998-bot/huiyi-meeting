using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;

namespace Huiyi
{
    internal static partial class Checks
    {
        private sealed class GroupFixture : HttpMessageHandler
        {
            internal int Calls;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
            {
                Calls++;
                var reply=Json.Encode(new {candidates=new[]{
                    new {id="T000001",heard="爱立新",term="爱立信",cluster="Ericsson"},
                    new {id="T000001",heard="S E P",term="SEP",cluster="SEP"},
                    new {id="T000002",heard="Erikson",term="Ericsson",cluster="Ericsson"},
                    new {id="T000002",heard="许可费",term="许可费",cluster=""},
                    new {id="T000003",heard="SEP",term="SEP",cluster="SEP"},
                    new {id="T000003",heard="艾立信",term="爱立信",cluster="Ericsson"}
                }});
                return Task.FromResult(MeetingResponse(reply));
            }
        }

        private static async Task TermClusterChecks(string root)
        {
            string dir=Path.Combine(root,"groups");
            Directory.CreateDirectory(dir);
            var fixture=new GroupFixture();
            var prefs=new Preferences(Path.Combine(dir,"prefs.json"));
            prefs.Save(new ApiProfile(Provider.OpenAI,"fixture"));
            using (var http=new HttpClient(fixture))
            using (var archive=MeetingArchive.Create(dir,"标准许可讨论",new[]{new MeetingTrack {Id="mic",Label="麦克风"}}))
            {
                var client=new TerminologyClient(new Translator(http,new Uri("https://fixture/open"),new Uri("https://fixture/deep")));
                archive.FinalizeRecording(120000);
                var draft=ExampleTranscript(3);
                draft.Turns[0].Text="爱立新提到 S E P 的许可范围。";
                draft.Turns[1].Text="Erikson 对许可费有什么意见？";
                draft.Turns[2].Text="关于 SEP，爱立新和艾立信的两处翻译要核对一下。";
                for (int i=0;i<draft.Turns.Count;i++)
                {
                    draft.Turns[i].StartMs=14000+i*39000;
                    draft.Turns[i].EndMs=draft.Turns[i].StartMs+5400;
                }
                archive.ReplaceTranscript(draft);
                var window=new TermSheet(archive,client,prefs,(w,s)=>false).Window;
                window.Height=880;
                KnowledgeWindow(window);
                var save=(Button)window.FindName("Save");
                try
                {
                    var list=(ListBox)window.FindName("Terms");
                    var search=(TextBox)window.FindName("Search");
                    var toggle=(Button)window.FindName("Separate");
                    var unify=(Button)window.FindName("Unify");
                    Press((Button)window.FindName("Extract"));
                    for (int i=0;i<200 && !save.IsEnabled;i++) await Task.Delay(20);
                    var rows=list.Items.Cast<TermRow>().ToList();
                    Must(rows.Count==6 && rows.Last().Heard=="许可费" && rows.Select(r=>r.Cluster).Distinct().Count()==3,
                        "Extraction did not put grouped variants first.");
                    var name=rows.Single(r=>r.Heard=="爱立新");
                    var english=rows.Single(r=>r.Heard=="Erikson");
                    var other=rows.Single(r=>r.Heard=="艾立信");
                    var positions=rows.Select((r,i)=>new {r,i}).Where(x=>x.r.Cluster==name.Cluster).Select(x=>x.i).ToArray();
                    Must(positions.Length==3 && positions.Last()-positions.First()==2 && name.Cluster==english.Cluster &&
                        english.Correction=="Ericsson" && name.Correction=="爱立信","Inferred group changed a translation or split its members.");
                    list.SelectedItem=name;
                    var contexts=(ListBox)window.FindName("Contexts");
                    window.UpdateLayout();
                    Descendants<CheckBox>(contexts).Single(x=>x.DataContext==name.Hits.Last()).IsChecked=false;
                    Must(!name.Hits.Last().Use,"Could not exclude just one occurrence.");
                    Press(save);
                    Must(list.SelectedItem==name && archive.Transcript==draft && fixture.Calls==1,"Saving changed selection, transcript or sent a request.");
                    await Task.Delay(80);
                    Snap(window,Path.Combine(dir,"grouped.png"));
                    var reopened=new TermTable(archive);
                    Must(reopened.HasSaved && reopened.Rows.Single(r=>r.Heard=="Erikson").Cluster.Members.Count==3,"Lost bilingual cluster on reopen.");
                    search.Text="爱立新";
                    Must(list.Items.Count==3 && list.SelectedItem==name && unify.IsVisible && toggle.IsVisible,"Search must include the entire cluster.");
                    Press(toggle);
                    Press(save);
                    reopened=new TermTable(archive);
                    reopened.Regroup();
                    Must(reopened.Rows.Single(r=>r.Heard=="爱立新").Separate && list.Items.Count==1 &&
                        !name.Hits.Last().Use && search.Text=="爱立新","Manual split, search, or checked offsets lost.");
                    Press(toggle);
                    Must(list.Items.Count==3 && name.Grouped,"Restore grouping failed.");
                    search.Clear();
                    var prior=list.Items.Cast<TermRow>().ToArray();
                    other.Correction="爱立信公司";
                    Must(prior.SequenceEqual(list.Items.Cast<TermRow>()),"Reordered rows during typing.");
                    list.SelectedItem=english;
                    Press(unify);
                    Must(other.Correction=="爱立信公司" && name.Correction=="Ericsson" && !name.Hits.Last().Use,"Batch edit overwrote a manual field or an exclusion.");
                    Press(save);
                    Must(list.SelectedItem==english && english.Cluster.Members.Count==2 && !other.Grouped && fixture.Calls==1 &&
                        archive.Transcript==draft,"Regrouping on save lost focus or modified original data.");
                    window.Width=660; window.Height=520;
                    await Task.Delay(80);
                    Snap(window,Path.Combine(dir,"compact.png"));
                    Press((Button)window.FindName("Update"));
                    Must(archive.Transcript.Turns[0].Text=="Ericsson提到 SEP 的许可范围。" &&
                        archive.Transcript.Turns[2].Text.Contains("爱立新和爱立信公司") && fixture.Calls==1,
                        "Grouped changes escaped the checked locations.");
                }
                finally { if (save.IsEnabled) Press(save); window.Close(); }
            }

            var samples=new[]{"5G","6G","S E P","ＳＥＰ","S.E.P.","SEP","Ericsson","Ericson","C#","C++","标准必要专利","申报","申请"};
            var groups=samples.Select(w=>new TermRow{Heard=w,Hits=new List<TermHit>()}).ToList();
            foreach (var row in groups) row.Prefill(row.Heard);
            var vocabulary=new[]{new BankTerm {Word="SEP",Meaning="标准必要专利"}};
            TermCluster.Arrange(groups,vocabulary);
            Must(groups.Take(7).All(r=>r.Grouped) && groups.Skip(7).All(r=>!r.Grouped) &&
                groups.Single(r=>r.Heard=="SEP").Cluster.Members.Count==5 && groups.All(r=>r.Heard==r.Correction && r.Automatic),
                "Formatting, bilingual glossary, near-spelling or numeric boundaries failed.");
            var sorted=groups.ToArray();
            groups.Reverse();
            TermCluster.Arrange(groups,vocabulary);
            Must(groups.SequenceEqual(sorted),"Cluster ordering depends on occurrence order.");
            Console.WriteLine("PASS  stable terminology clusters, aliases, full-group search, manual split, group fill, protected edits and selected occurrences");
        }
    }
}
