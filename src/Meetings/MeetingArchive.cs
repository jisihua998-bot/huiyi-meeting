using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Huiyi
{
    internal sealed class MeetingArchive : IDisposable
    {
        internal readonly string Folder;

        internal readonly MeetingManifest Manifest;

        private readonly FileStream fileLock;

        private readonly Dictionary<string, List<MeetingAudioPart>> trackParts = new Dictionary<string, List<MeetingAudioPart>>();

        internal MeetingTranscript Transcript { get; private set; }
        internal MeetingKnowledge Knowledge;
        internal const string RawDraft = "01-原始逐字稿.txt", ReviewedDraft = "02-校对逐字稿.txt", ProofNotes = "术语校对记录.txt";
        internal string Drafts { get { return Path.Combine(Folder, "稿件"); } }
        internal string GlossaryFile { get { return Path.Combine(Folder, "术语参考.txt"); } }

        internal string ReadGlossary()
        {
            if (!File.Exists(GlossaryFile)) return "";
            return String.Join("\n", File.ReadAllLines(GlossaryFile).Select(line => line.Trim())
                .Where(line => line.Length > 0).Distinct(StringComparer.Ordinal).OrderBy(line => line, StringComparer.Ordinal));
        }

        internal bool HasAudio
        {
            get
            {
                if (Manifest.Finalized)
                {
                    return Manifest.Tracks.Any((MeetingTrack track) => Parts(track.Id).Count > 0);
                }
                return false;
            }
        }

        private MeetingArchive(string folder, MeetingManifest manifest, FileStream fileLock)
        {
            Folder = folder;
            Manifest = manifest;
            this.fileLock = fileLock;
        }

        internal static MeetingArchive Create(string library, string title, IEnumerable<MeetingTrack> inputs)
        {
            DateTimeOffset now = DateTimeOffset.Now;
            var invalid = new HashSet<char>(Path.GetInvalidFileNameChars());
            string label = new string((title ?? "").Select(c => invalid.Contains(c) || Char.IsControl(c) ? ' ' : c).ToArray());
            label = Regex.Replace(label, @"\s+", " ").Trim(' ', '.');
            if (label.Length > 32) label = label.Substring(0, Char.IsHighSurrogate(label[31]) ? 31 : 32).TrimEnd(' ', '.');
            string path = now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "_" + (label.Length > 0 ? label : "会议")
                + "_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            string text = Path.Combine(library, path);
            Directory.CreateDirectory(text);
            MeetingManifest meetingManifest = new MeetingManifest();
            meetingManifest.Version = 1;
            meetingManifest.Title = title;
            meetingManifest.Started = now.ToString("o");
            meetingManifest.Tracks = inputs.ToList();
            MeetingManifest manifest = meetingManifest;
            MeetingArchive meetingArchive = new MeetingArchive(text, manifest, LockFolder(text));
            try
            {
                meetingArchive.SaveManifest();
                return meetingArchive;
            }
            catch
            {
                meetingArchive.Dispose();
                throw;
            }
        }

        internal static MeetingArchive Open(string folder)
        {
            FileStream fileStream = LockFolder(folder);
            try
            {
                MeetingManifest meetingManifest = ReadManifest(folder);
                MeetingArchive meetingArchive = new MeetingArchive(folder, meetingManifest, fileStream);
                if (!meetingManifest.Finalized)
                {
                    meetingArchive.RefreshAudio(true);
                    meetingManifest.Recovered = true;
                    meetingArchive.FinalizeRecording(0L);
                }
                string path = Path.Combine(folder, "transcript.json");
                if (File.Exists(path))
                {
                    MeetingTranscript meetingTranscript = MeetingFiles.Read<MeetingTranscript>(path);
                    if (meetingTranscript == null)
                    {
                        throw new InvalidDataException("逐字稿文件为空。");
                    }
                    meetingTranscript.Validate(meetingManifest);
                    meetingArchive.Transcript = meetingTranscript;
                    bool hasStages = meetingTranscript.Turns.All(t => t.RawText != null);
                    meetingTranscript.CaptureSource(true);
                    if (hasStages) meetingArchive.SyncDrafts();
                }
                return meetingArchive;
            }
            catch
            {
                fileStream.Dispose();
                throw;
            }
        }

        internal static FileStream LockFolder(string folder)
        {
            return new FileStream(Path.Combine(folder, "meeting.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        internal static MeetingManifest ReadManifest(string folder)
        {
            MeetingManifest meetingManifest = MeetingFiles.Read<MeetingManifest>(Path.Combine(folder, "meeting.json"));
            if (meetingManifest == null || meetingManifest.Version != 1 || meetingManifest.Tracks == null || meetingManifest.Tracks.Count == 0 || meetingManifest.Tracks.Count > 2 || meetingManifest.Tracks.Any(track => track == null || (track.Id != "mic" && track.Id != "play" && track.Id != "file")) || meetingManifest.Tracks.Select(track => track.Id).Distinct().Count() != meetingManifest.Tracks.Count)
            {
                throw new InvalidDataException("无法识别此会议记录的文件格式。");
            }
            return meetingManifest;
        }

        internal static List<MeetingEntry> List(string library)
        {
            List<MeetingEntry> list = new List<MeetingEntry>();
            if (!Directory.Exists(library))
            {
                return list;
            }
            foreach (string item in from path in Directory.EnumerateDirectories(library)
                orderby path descending
                select path)
            {
                if (File.Exists(Path.Combine(item, "meeting.json")))
                {
                    try
                    {
                        list.Add(new MeetingEntry
                        {
                            Folder = item,
                            Manifest = ReadManifest(item)
                        });
                    }
                    catch (IOException)
                    {
                    }
                    catch (ArgumentException)
                    {
                    }
                    catch (InvalidOperationException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }
            }
            return list;
        }

        private void SaveManifest()
        {
            MeetingFiles.WriteText(Path.Combine(Folder, "meeting.json"), MeetingFiles.Encode(Manifest));
        }

        internal void FinalizeRecording(long actualMs)
        {
            if (trackParts.Count == 0)
            {
                RefreshAudio(false);
            }
            double a = (from part in trackParts.Values.SelectMany((List<MeetingAudioPart> parts) => parts)
                select part.EndMs).DefaultIfEmpty(0.0).Max();
            Manifest.DurationMs = Math.Max(actualMs, (long)Math.Ceiling(a));
            Manifest.Finalized = true;
            SaveManifest();
        }

        private void RefreshAudio(bool repair)
        {
            trackParts.Clear();
            foreach (MeetingTrack track in Manifest.Tracks)
            {
                List<MeetingAudioPart> list = new List<MeetingAudioPart>();
                Regex regex = new Regex("^" + track.Id + "-\\d{5}\\.wav$", RegexOptions.CultureInvariant);
                double num = 0.0;
                foreach (string item in Directory.EnumerateFiles(Folder, track.Id + "-*.wav").OrderBy((string path) => path, StringComparer.Ordinal))
                {
                    if (!regex.IsMatch(Path.GetFileName(item)))
                    {
                        continue;
                    }
                    try
                    {
                        double num2 = WavePart.Duration(item, repair);
                        if (!(num2 <= 0.0))
                        {
                            list.Add(new MeetingAudioPart
                            {
                                Path = item,
                                StartMs = num,
                                EndMs = num + num2
                            });
                            num += num2;
                        }
                    }
                    catch (InvalidDataException)
                    {
                        track.Error = track.Label + "中有一段录音文件不完整。";
                        break;
                    }
                }
                trackParts.Add(track.Id, list);
            }
        }

        internal List<MeetingAudioPart> Parts(string track)
        {
            if (trackParts.Count == 0)
            {
                RefreshAudio(false);
            }
            return trackParts[track];
        }

        internal void SaveTranscript(MeetingTranscript transcript)
        {
            transcript.Validate(Manifest);
            transcript.CaptureSource(false);
            MeetingFiles.WriteText(Path.Combine(Folder, "transcript.json"), MeetingFiles.Encode(transcript));
            Transcript = transcript;
            SyncDrafts();
            if (Knowledge != null) Knowledge.Remember();
        }

        internal void SaveRawDraft()
        {
            var title = Manifest.Title + (Transcript.LegacySource ? " · 旧版留存逐字稿" : " · 原始逐字稿");
            PublishDraft(RawDraft, Transcript.PlainText(title, true));
        }

        private void SyncDrafts()
        {
            SaveRawDraft();
            var proof = Transcript.Proof;
            SyncProofDrafts();
            // Keep a pre-existing 1.3/1.4 export usable in its original location.
            string legacy = Path.Combine(Folder, "逐字稿.txt");
            if (File.Exists(legacy)) WriteChanged(legacy, Transcript.PlainText(Manifest.Title));
            foreach (string provider in new[] {"DeepSeek", "GPT"})
            {
                var minutes = proof == null ? null : MeetingMinutes.Load(this, provider);
                if (minutes != null && minutes.FromReviewedDraft && minutes.TranscriptRevision == Transcript.Revision)
                    minutes.Publish(this);
                else RetireDraft(MeetingMinutes.DraftName(provider));
            }
        }

        internal void SyncProofDrafts()
        {
            var proof = Transcript.Proof;
            if (proof == null)
            {
                RetireDraft(ReviewedDraft);
                RetireDraft(ProofNotes);
            }
            else
            {
                PublishDraft(ReviewedDraft, Transcript.PlainText(Manifest.Title + " · 专业用词校对稿"));
                PublishDraft(ProofNotes, proof.Report(Transcript, Manifest.Title));
            }
        }

        private string EarlierDraft(string path, string previous)
        {
            string name = Path.GetFileName(path);
            string history = Path.Combine(Folder, "历次稿件");
            Directory.CreateDirectory(history);
            // Preserve the Markdown verbatim, including hand edits, and keep its relative excerpt links working.
            if (name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            {
                foreach (Match match in Regex.Matches(previous, @"\]\(\./((?:稿件/)?资料引用/([0-9A-F]{24})\.txt)\)"))
                {
                    string relative = match.Groups[1].Value;
                    string original = Path.Combine(Path.GetDirectoryName(path), relative);
                    string destination = Path.Combine(history, relative);
                    if (!File.Exists(original) || File.Exists(destination)) continue;
                    string body = File.ReadAllText(original);
                    if (!MeetingFiles.Digest(body).StartsWith(match.Groups[2].Value, StringComparison.Ordinal)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(destination));
                    MeetingFiles.WriteText(destination, body);
                }
            }
            return Path.Combine(history, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N").Substring(0, 8) + "-" + name);
        }

        internal void WriteChanged(string path, string content)
        {
            string previous = File.Exists(path) ? File.ReadAllText(path) : null;
            if (previous == content) return;
            MeetingFiles.WriteText(path, content, previous == null ? null : EarlierDraft(path, previous));
        }

        internal void PublishDraft(string name, string content)
        {
            Directory.CreateDirectory(Drafts);
            WriteChanged(Path.Combine(Drafts, name), content);
        }

        private void RetireDraft(string name)
        {
            string path = Path.Combine(Drafts, name);
            if (File.Exists(path)) File.Move(path, EarlierDraft(path, File.ReadAllText(path)));
        }

        internal void ReplaceTranscript(MeetingTranscript fresh)
        {
            fresh.Validate(Manifest);
            if (Transcript != null)
            {
                fresh.Revision = checked(Transcript.Revision + 1);
                fresh.ReferencePrevious(Transcript);
                var snapshot = Path.Combine(Folder, "历次转写", "rev-" + Transcript.Revision + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                Directory.CreateDirectory(snapshot);
                foreach (var name in new[] { "transcript.json", "逐字稿.txt", "minutes-DeepSeek.json", "minutes-GPT.json", "会议纪要-DeepSeek.md", "会议纪要-GPT.md" })
                    if (File.Exists(Path.Combine(Folder, name))) File.Copy(Path.Combine(Folder, name), Path.Combine(snapshot, name));
            }
            if (Knowledge != null) Knowledge.FirstPass(fresh);
            SaveTranscript(fresh);
        }

        public void Dispose()
        {
            fileLock.Dispose();
        }
    }
}
