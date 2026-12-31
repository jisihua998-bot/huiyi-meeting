using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Huiyi
{
    internal sealed class WordReading
    {
        internal string Ipa, Tip;
        internal bool Estimated;
        internal readonly List<string> Beats = new List<string>();
        internal readonly List<int> Stresses = new List<int>();
    }

    // Convert CMU's 39-phone inventory into broad American IPA and a Mandarin reading cue.
    internal static class AmericanSounds
    {
        private static readonly Dictionary<string, string> Ipa = new Dictionary<string, string> {
            {"AA","ɑ"}, {"AE","æ"}, {"AH","ʌ"}, {"AO","ɔ"}, {"AW","aʊ"}, {"AY","aɪ"}, {"EH","ɛ"},
            {"ER","ɝ"}, {"EY","eɪ"}, {"IH","ɪ"}, {"IY","iː"}, {"OW","oʊ"}, {"OY","ɔɪ"}, {"UH","ʊ"}, {"UW","uː"},
            {"B","b"}, {"CH","tʃ"}, {"D","d"}, {"DH","ð"}, {"F","f"}, {"G","ɡ"}, {"HH","h"}, {"JH","dʒ"},
            {"K","k"}, {"L","l"}, {"M","m"}, {"N","n"}, {"NG","ŋ"}, {"P","p"}, {"R","ɹ"}, {"S","s"},
            {"SH","ʃ"}, {"T","t"}, {"TH","θ"}, {"V","v"}, {"W","w"}, {"Y","j"}, {"Z","z"}, {"ZH","ʒ"}
        };
        private static readonly Dictionary<string, string> Initial = new Dictionary<string, string> {
            {"B","b"}, {"CH","ch"}, {"D","d"}, {"DH","s"}, {"F","f"}, {"G","g"}, {"HH","h"}, {"JH","zh"},
            {"K","k"}, {"L","l"}, {"M","m"}, {"N","n"}, {"NG","ng"}, {"P","p"}, {"R","r"}, {"S","s"},
            {"SH","sh"}, {"T","t"}, {"TH","s"}, {"V","f"}, {"W","w"}, {"Y","y"}, {"Z","s"}, {"ZH","sh"}
        };
        private static readonly Dictionary<string, string> Vowel = new Dictionary<string, string> {
            {"AA","a"}, {"AE","a"}, {"AH","a"}, {"AO","o"}, {"AW","ao"}, {"AY","ai"}, {"EH","ei"},
            {"ER","er"}, {"EY","ei"}, {"IH","i"}, {"IY","i"}, {"OW","ou"}, {"OY","o→yi"}, {"UH","u"}, {"UW","u"}
        };
        // Only join an initial and a final when the result can actually be read as Mandarin pinyin.
        private static readonly HashSet<string> Pinyin = new HashSet<string>((
            "ba bo bai bei bao ban bang ben beng bi bin bing bu pa po pai pei pao pou pan pang pen peng pi pin ping pu " +
            "ma mo me mai mei mao mou man mang men meng mi min ming mu fa fo fei fou fan fang fen feng fu " +
            "da de dai dei dao dou dan dang den deng di ding du ta te tai tao tou tan tang teng ti ting tu " +
            "na ne nai nei nao nou nan nang nen neng ni nin ning nu la lo le lai lei lao lou lan lang leng li lin ling lu " +
            "ga ge gai gei gao gou gan gang gen geng gu ka ke kai kao kou kan kang ken keng ku ha he hai hei hao hou han hang hen heng hu " +
            "zha zhe zhai zhei zhao zhou zhan zhang zhen zheng zhu cha che chai chao chou chan chang chen cheng chu " +
            "sha she shai shei shao shou shan shang shen sheng shu re rao rou ran rang ren reng ru " +
            "sa se sai sao sou san sang sen seng su ji jin jing qi qin qing xi xin xing " +
            "ya ye yo yao you yan yang yi yin ying wa wo wai wei wan wang wen weng wu").Split(' '));
        private static readonly HashSet<string> Onsets = new HashSet<string>(
            ("P L|B L|K L|G L|F L|S L|P R|B R|T R|D R|K R|G R|F R|TH R|SH R|S P|S T|S K|S M|S N|S W|" +
             "T W|D W|K W|G W|TH W|S F|S P L|S P R|S T R|S K R|S K L|S K W|S K Y|S P Y|" +
             "B Y|P Y|F Y|V Y|M Y|K Y|G Y|HH Y|N Y|L Y|T Y|D Y|S Y|Z Y|TH Y").Split('|'));

        private static string Symbol(string phone) { return phone.TrimEnd('0', '1', '2'); }
        private static string IpaSound(string phone)
        {
            if (phone == "AH0") return "ə";
            if (phone == "ER0") return "ɚ";
            if (phone == "IY0") return "i";
            return Ipa[Symbol(phone)];
        }
        private static int SyllableStart(string[] phones, int previousVowel, int vowel)
        {
            for (int i = previousVowel + 1; i < vowel - 1; i++)
                if (Onsets.Contains(String.Join(" ", phones, i, vowel - i))) return i;
            return vowel > previousVowel + 1 && phones[vowel - 1] != "NG" ? vowel - 1 : vowel;
        }
        private static string JoinInitial(string consonant, string vowel)
        {
            bool front = vowel == "i" || vowel == "in" || vowel == "ing";
            string alone = front ? "y" + vowel : vowel == "u" ? "wu" : vowel;
            if (consonant == "") return alone;
            if (front && consonant == "zh") consonant = "j";
            if (front && consonant == "ch") consonant = "q";
            if (front && consonant == "sh") consonant = "x";
            string joined = consonant + vowel;
            return Pinyin.Contains(joined) ? joined : consonant + "＋" + alone;
        }
        private static string Hint(string[] phones, int start, int vowel, int end)
        {
            string nucleus = phones[vowel] == "AH0" ? "e" : Vowel[Symbol(phones[vowel])];
            var onset = phones.Skip(start).Take(vowel - start).Select(p => Initial[p]).ToArray();
            int i = vowel + 1;
            if (i < end && (phones[i] == "N" || phones[i] == "NG") && (nucleus == "i" || nucleus == "e" || nucleus == "a"))
            {
                // Mandarin already has the endings in/ing, en/eng, an/ang.
                nucleus += phones[i] == "N" ? "n" : "ng";
                i++;
            }
            string syllable = JoinInitial(onset.LastOrDefault() ?? "", nucleus);
            if (onset.Length > 1) syllable = String.Join("＋", onset.Take(onset.Length - 1)) + "＋" + syllable;
            if (i < end) syllable += "[" + String.Join("＋", phones.Skip(i).Take(end - i).Select(p => Initial[p])) + "]";
            return syllable;
        }
        private static string MouthTip(string[] phones, string hint)
        {
            var tips = new List<string>();
            if (phones.Contains("TH") || phones.Contains("DH"))
                tips.Add(phones.Contains("DH") && !phones.Contains("TH") ? "/ð/ 的舌尖轻放齿间，送气时让声带振动。" : "th 的舌尖轻放上下齿之间，让气从小缝里通过。");
            else if (phones.Contains("V")) tips.Add("/v/ 用上齿轻碰下唇，让声带振动。");
            else if (phones.Any(p => Symbol(p) == "EH")) tips.Add("/ɛ/ 借 ei 的起音，嘴微张就收住。");
            else if (phones.Any(p => Symbol(p) == "AE")) tips.Add("/æ/ 借 a 的音，嘴角展开，舌位靠前。");
            if (hint.Contains("[m]")) tips.Add("[m] 合拢双唇收尾。");
            else if (hint.Contains("[")) tips.Add("方括号里的音直接收尾，和前面的音连成一拍。");
            if (tips.Count < 2 && hint.Contains("＋")) tips.Add("＋两边紧接着念，中间一口气带过。");
            return String.Join(" ", tips);
        }
        internal static WordReading Decode(string sequence)
        {
            if (String.IsNullOrWhiteSpace(sequence) || sequence.Length > 420) return null;
            var phones = sequence.ToUpperInvariant().Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            var vowels = new List<int>();
            for (int i = 0; i < phones.Length; i++)
            {
                string symbol = Symbol(phones[i]);
                if (!Ipa.ContainsKey(symbol)) return null;
                if (Vowel.ContainsKey(symbol))
                {
                    if (phones[i].Length != symbol.Length + 1) return null;
                    vowels.Add(i);
                }
                else if (phones[i] != symbol) return null;
            }
            if (vowels.Count == 0)
            {
                if (phones.Length == 0 || phones.Length > 3) return null;
                var shortSound = new WordReading { Ipa = "/" + String.Concat(phones.Select(IpaSound)) + "/" };
                shortSound.Beats.Add(String.Join("＋", phones.Select(p => Initial[p])));
                shortSound.Stresses.Add(0);
                shortSound.Tip = phones.Last() == "M" ? "合拢双唇，轻轻哼一声。" :
                    phones.Length == 1 && phones[0] == "SH" ? "像说「嘘」时那样，轻轻送气。" : "这几个辅音紧接着念。";
                return shortSound;
            }
            var starts = new List<int> { 0 };
            for (int i = 1; i < vowels.Count; i++) starts.Add(SyllableStart(phones, vowels[i - 1], vowels[i]));
            starts.Add(phones.Length);
            var result = new WordReading();
            var ipa = new StringBuilder();
            for (int i = 0; i < vowels.Count; i++)
            {
                string nucleus = phones[vowels[i]];
                int stress = nucleus[nucleus.Length - 1] - '0';
                result.Stresses.Add(stress);
                if (vowels.Count > 1) ipa.Append(stress == 1 ? "ˈ" : stress == 2 ? "ˌ" : "");
                for (int j = starts[i]; j < starts[i+1]; j++) ipa.Append(IpaSound(phones[j]));
                result.Beats.Add(Hint(phones, starts[i], vowels[i], starts[i+1]));
            }
            result.Ipa = "/" + ipa + "/";
            result.Tip = MouthTip(phones, String.Join(" ", result.Beats));
            return result;
        }
    }

    internal sealed class PronouncingDictionary
    {
        private readonly Dictionary<string, string> entries = new Dictionary<string, string>(137000, StringComparer.Ordinal);
        private static readonly Lazy<Task<PronouncingDictionary>> load = new Lazy<Task<PronouncingDictionary>>(
            () => Task.Run(() => new PronouncingDictionary()));
        public static Task<PronouncingDictionary> Load() { return load.Value; }
        private static readonly string[] Letters = {
            "EY1", "B IY1", "S IY1", "D IY1", "IY1", "EH1 F", "JH IY1", "EY1 CH", "AY1", "JH EY1", "K EY1",
            "EH1 L", "EH1 M", "EH1 N", "OW1", "P IY1", "K Y UW1", "AA1 R", "EH1 S", "T IY1", "Y UW1",
            "V IY1", "D AH1 B AH0 L Y UW0", "EH1 K S", "W AY1", "Z IY1"
        };
        private static readonly HashSet<string> CommonInitialisms = new HashSet<string>(
            "AI API ASR CPU DPI EU FAQ FBI GDP GPS GPU HR HTML HTTP HTTPS IP IPA IT LLM NLP OCR OEM PDF PPT QA RFP ROI SSL TCP TTS UI UK URL US USA USB UV UX VPN VR XML".Split(' '));
        private PronouncingDictionary()
        {
            using (var source = typeof(PronouncingDictionary).Assembly.GetManifestResourceStream("cmudict.dict.gz"))
            using (var gzip = new GZipStream(source, CompressionMode.Decompress))
            using (var reader = new StreamReader(gzip, Encoding.UTF8))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    int split = line.IndexOf(' ');
                    if (split <= 0) continue;
                    string word = line.Substring(0,split);
                    int variant = word.LastIndexOf('(');
                    if (variant > 0 && word.EndsWith(")", StringComparison.Ordinal)) word = word.Substring(0,variant);
                    int note = line.IndexOf(" #", split, StringComparison.Ordinal);
                    string phones = line.Substring(split+1, (note < 0 ? line.Length : note) - split-1).Trim();
                    string earlier;
                    entries[word] = entries.TryGetValue(word, out earlier) ? earlier + "|" + phones : phones;
                }
            }
        }
        internal string[] Find(string raw)
        {
            string word = raw.Normalize().Replace('’','\'').Replace('‑','-').Replace('‐','-');
            string letters = word.Replace(".", "");
            bool capitals = letters.Length >= 2 && letters.Length <= 12 && letters.All(c => c >= 'A' && c <= 'Z');
            string spelled = capitals ? String.Join(" ",letters.Select((c,i) => i == letters.Length - 1 ? Letters[c-'A'] : Letters[c-'A'].Replace('1','2'))) : "";
            if (capitals && (CommonInitialisms.Contains(letters) || word.Contains("."))) return new[]{spelled};
            string stored;
            if (!entries.TryGetValue(word.ToLowerInvariant(), out stored)) return new string[0];
            var options = stored.Split('|').Distinct().ToList();
            if (capitals && !options.Contains(spelled)) options.Add(spelled);
            return options.ToArray();
        }
    }
}
