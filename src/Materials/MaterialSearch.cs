using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Huiyi
{
    internal sealed class MaterialHit
    {
        internal string Source;
        internal List<Passage> Parts;
        internal int Index, Score, Offset, Length;
        public string Heading { get { return Source + "  ·  " + Parts[Index].Location; } }
        private string Line { get { return Parts[Index].Text.Replace('\n', ' ').Replace('\r', ' '); } }
        public string Before { get { return (Offset > 20 ? "…" : "") + Line.Substring(Math.Max(0, Offset - 20), Math.Min(20, Offset)); } }
        public string Keyword { get { return Line.Substring(Offset, Length); } }
        public string After { get { return Line.Substring(Offset + Length); } }
    }

    internal sealed class MaterialResults
    {
        internal readonly List<MaterialHit> Hits = new List<MaterialHit>();
        internal readonly List<string> Errors = new List<string>();
        internal int Matches;
    }

    internal static class MaterialSearch
    {
        private static readonly Regex tokens = new Regex(@"[\u3400-\u9fff]+|[a-z0-9]+(?:[.\-/_][a-z0-9]+)*");
        private static readonly HashSet<string> skip = new HashSet<string>(
            ("the and are how what why when who where which would could should about have has for you your this that " +
            "our can please tell explain give there any with from will these those was were does did into more " +
            "这个 我们 什么 怎么 为什么 能否 可以 请问 你们 哪里 如何 是否 一个 需要 一下").Split(' '));

        private static string Normal(string text)
        {
            return (text ?? "").Normalize(NormalizationForm.FormKC).Trim().ToLowerInvariant();
        }
        private static bool Latin(char c) { return (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'); }
        private static int Position(string text, string key)
        {
            int start = 0;
            while (start < text.Length)
            {
                int i = text.IndexOf(key, start, StringComparison.Ordinal);
                if (i < 0) return -1;
                int end = i + key.Length;
                if ((i == 0 || !Latin(key[0]) || !Latin(text[i - 1])) &&
                    (end == text.Length || !Latin(key[key.Length - 1]) || !Latin(text[end]))) return i;
                start = i + 1;
            }
            return -1;
        }

        private static Dictionary<string,int> Keywords(string query, string terms)
        {
            var keys = new Dictionary<string,int>();
            Action<string,int> add = (key, weight) => {
                int old;
                if (key.Length > 0 && key.Length <= 100 && (!keys.TryGetValue(key, out old) || old < weight)) keys[key] = weight;
            };
            if (query.Length <= 90) add(query, 40);
            // Explicit bilingual pairs take priority over common words in a spoken question.
            foreach (string line in Normal(terms).Split('\n'))
            {
                string[] pair = line.Split(new[] { '=', '\t' }, 2).Select(x => x.Trim()).ToArray();
                if (pair.Length == 2 && pair.All(x => x.Length > 0 && x.Length <= 100) && pair.Any(x => Position(query, x) >= 0))
                {
                    foreach (string key in pair) add(key, 19);
                    if (keys.Count >= 24) break;
                }
            }
            foreach (Match match in tokens.Matches(query))
            {
                string key = match.Value;
                if (skip.Contains(key) || (key.Length == 1 && !Char.IsDigit(key[0]))) continue;
                if (Latin(key[0]))
                {
                    add(key, key.Any(Char.IsDigit) ? 13 : 8);
                    if (key.Length > 4 && key.EndsWith("s", StringComparison.Ordinal)) add(key.TrimEnd('s'), 5);
                }
                else
                {
                    add(key, 12);
                    for (int i = 0; i + 1 < key.Length && keys.Count < 60; i++)
                    {
                        string word = key.Substring(i, 2);
                        if (!skip.Contains(word)) add(word, 3);
                    }
                }
                if (keys.Count >= 60) break;
            }
            return keys;
        }

        internal static MaterialResults Find(MaterialLibrary library, MaterialProject project, string question, CancellationToken cancel, Regex locations=null)
        {
            var result = new MaterialResults();
            var keys = Keywords(Normal(question), project.Terms);
            if (keys.Count == 0 && locations==null) return result;
            var background = new MaterialReader(cancel);
            background.Add("项目背景", project.Background);
            background.Add("答复边界", project.Limits);
            background.Add("中英术语", project.Terms);
            Rank(result, keys, "项目资料", background.Parts, cancel);
            foreach (var file in project.Files.Where(x => !x.Excluded))
            {
                cancel.ThrowIfCancellationRequested();
                try { Rank(result, keys, file.Name, library.Read(project, file), cancel, locations); }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { result.Errors.Add(file.Name); }
            }
            Trim(result);
            return result;
        }

        private static void Rank(MaterialResults result, Dictionary<string,int> keys, string source, List<Passage> parts, CancellationToken cancel, Regex locations=null)
        {
            for (int i = 0; i < parts.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var text = Normal(parts[i].Text);
                int score = 0, offset = 0, highest = 0, length = 0;
                foreach (var pair in keys)
                {
                    int position = Position(text, pair.Key);
                    if (position < 0) continue;
                    score += pair.Value;
                    if (pair.Value > highest) { highest = pair.Value; offset = position; length = pair.Key.Length; }
                }
                if (locations!=null && locations.IsMatch(parts[i].Location)) score+=1000;
                if (score == 0) continue;
                result.Matches++;
                if (parts[i].Location == "中英术语") score = Math.Max(1, score / 5);
                result.Hits.Add(new MaterialHit { Source = source, Parts = parts, Index = i, Score = score,
                    Offset = Math.Min(offset, parts[i].Text.Length), Length = text.Length == parts[i].Text.Length ? length : 0 });
                if (result.Hits.Count >= 250) Trim(result);
            }
        }
        private static void Trim(MaterialResults result)
        {
            var best = result.Hits.OrderByDescending(x => x.Score).Take(60).ToList();
            result.Hits.Clear();
            result.Hits.AddRange(best);
        }
    }
}
