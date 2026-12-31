using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Huiyi
{
    // Group only for presentation. A spelling and its checked offsets always belong to one original row.
    internal sealed class TermCluster
    {
        internal readonly List<TermRow> Members=new List<TermRow>();
        private static readonly StringComparer order=StringComparer.Create(CultureInfo.GetCultureInfo("zh-CN"),true);
        private static readonly Regex acronym=new Regex(@"^(?:[A-Z0-9][ .-]+){1,14}[A-Z0-9]\.?$");
        private static readonly Regex plainName=new Regex("^[A-Z]{6,48}$");

        private static string Key(string value)
        {
            string key=(value ?? "").Normalize(NormalizationForm.FormKC).Trim().ToUpperInvariant();
            if (acronym.IsMatch(key)) return Regex.Replace(key,@"[ .-]","");
            // Keep decimal points, operators and revision numbers distinct.
            return Regex.Replace(Regex.Replace(key,@"(?<=[A-Z])[-‐‑](?=[A-Z])",""),@"\s+"," ");
        }

        private static Dictionary<string,string> Aliases(IEnumerable<BankTerm> terms)
        {
            var aliases=new Dictionary<string,string>();
            foreach (var term in terms.Where(t=>t.Active))
            {
                string canonical=Key(term.Word);
                foreach (var word in term.Patterns)
                {
                    string key=Key(word);
                    string previous;
                    if (key.Length<2 || key==canonical) continue;
                    aliases[key]=aliases.TryGetValue(key,out previous) && previous!=canonical ? "" : canonical;
                }
            }
            return aliases;
        }

        private static string Writing(TermRow row)
        {
            return String.IsNullOrWhiteSpace(row.Correction) ? row.Heard : row.Correction.Trim();
        }

        // A single missing, extra or mistyped letter is a useful clue for a long name.
        // Never follow a chain of approximate matches, or guess between two equally close names.
        private static bool Close(string left,string right)
        {
            if (Math.Abs(left.Length-right.Length)>1) return false;
            if (left.Length<right.Length) return Close(right,left);
            int i=0;
            while (i<right.Length && left[i]==right[i]) i++;
            if (i==right.Length) return true;
            return left.Substring(i+1)==right.Substring(i+(left.Length==right.Length ? 1 : 0));
        }

        private static void NearNames(Dictionary<string,TermCluster> groups)
        {
            var anchors=new List<string>();
            foreach (var key in groups.Keys.Where(k=>plainName.IsMatch(k))
                .OrderByDescending(k=>groups[k].Members.Count).ThenByDescending(k=>k.Length)
                .ThenBy(k=>k,StringComparer.Ordinal).ToList())
            {
                var cluster=groups[key];
                if (cluster.Members.Count==1 && cluster.Members[0].Automatic &&
                    String.IsNullOrEmpty(cluster.Members[0].ClusterHint) && Writing(cluster.Members[0])==cluster.Members[0].Heard)
                {
                    var matches=anchors.Where(k=>Close(k,key)).Take(2).ToList();
                    if (matches.Count==1)
                    {
                        groups[matches[0]].Members.AddRange(cluster.Members);
                        groups.Remove(key);
                        continue;
                    }
                }
                anchors.Add(key);
            }
        }

        internal static void Arrange(List<TermRow> rows,IEnumerable<BankTerm> terms)
        {
            var aliases=Aliases(terms);
            Func<string,string> canonical=word=>{
                string key=Key(word), alias;
                return aliases.TryGetValue(key,out alias) && alias.Length>0 ? alias : key;
            };
            var grouped=new Dictionary<string,TermCluster>();
            var clusters=new List<TermCluster>();
            foreach (var row in rows.Where(r=>r.Separate || String.IsNullOrWhiteSpace(r.Correction)))
            {
                var single=new TermCluster();
                single.Members.Add(row);
                clusters.Add(single);
            }
            // First keep identical recommendations together. Only reconcile bilingual names when
            // their independent AI labels agree. A label never becomes replacement text.
            var exact=rows.Where(r=>!r.Separate && !String.IsNullOrWhiteSpace(r.Correction))
                .GroupBy(r=>canonical(Writing(r)));
            foreach (var same in exact)
            {
                string key=same.Key;
                var labels=same.Where(r=>r.Automatic && !String.IsNullOrWhiteSpace(r.ClusterHint) &&
                        TerminologyClient.SafeReplacement(Writing(r),r.ClusterHint))
                    .Select(r=>canonical(r.ClusterHint)).Distinct().Take(2).ToArray();
                if (labels.Length==1) key=labels[0];
                TermCluster group;
                if (!grouped.TryGetValue(key,out group)) grouped[key]=group=new TermCluster();
                group.Members.AddRange(same);
            }
            NearNames(grouped);
            clusters.AddRange(grouped.Values);
            foreach (var group in clusters)
            {
                group.Members.Sort((a,b)=>{
                    int compared=order.Compare(a.Heard,b.Heard);
                    return compared==0 ? String.CompareOrdinal(a.Heard,b.Heard) : compared;
                });
                foreach (var row in group.Members) row.Cluster=group;
                group.Name=group.Members.GroupBy(Writing).OrderByDescending(g=>g.Count())
                    .ThenByDescending(g=>g.Any(r=>!r.Automatic)).ThenByDescending(g=>g.Any(r=>r.Correction!=r.Heard))
                    .ThenByDescending(g=>g.Key.Length).ThenBy(g=>g.Key,order).ThenBy(g=>g.Key,StringComparer.Ordinal).First().Key;
            }
            rows.Clear();
            foreach (var group in clusters.OrderByDescending(g=>g.Members.Count>1)
                .ThenBy(g=>g.Name,order).ThenBy(g=>g.Members[0].Heard,StringComparer.Ordinal))
                rows.AddRange(group.Members);
        }

        internal static void Headings(List<TermCluster> clusters)
        {
            int multi=clusters.Count(g=>g.Members.Count>1);
            bool otherHeading=multi>0;
            foreach (var group in clusters)
            {
                string title="", count="";
                if (group.Members.Count>1)
                {
                    title=group.Name;
                    count=group.Members.Count+" 种写法   ·   "+group.Members.Sum(r=>r.Hits.Count)+" 处";
                }
                else if (otherHeading)
                {
                    otherHeading=false;
                    title="其他术语";
                    count=(clusters.Count-multi)+" 个词";
                }
                foreach (var row in group.Members)
                {
                    row.SetHeading(title,count);
                    title=count="";
                }
            }
        }
        internal string Name;
        internal bool Matches(string query)
        {
            return query.Length==0 || Members.Any(r=>r.Heard.IndexOf(query,StringComparison.OrdinalIgnoreCase)>=0 ||
                (r.Correction ?? "").IndexOf(query,StringComparison.OrdinalIgnoreCase)>=0 ||
                (r.Automatic && !r.Separate && r.ClusterHint.IndexOf(query,StringComparison.OrdinalIgnoreCase)>=0));
        }
    }
}
