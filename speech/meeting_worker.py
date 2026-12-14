import argparse
import base64
import io
import json
import os
from pathlib import Path
import re
import sys
import wave


# Model paths are local, including tokenizer files and diarization weights.
os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["HF_HUB_DISABLE_TELEMETRY"] = "1"
os.environ["PYANNOTE_METRICS_ENABLED"] = "0"
SAMPLE_RATE = 16000
THREADS = min(6, os.cpu_count() or 1)


def status(text, progress):
    print(json.dumps({"message": text, "progress": progress}, ensure_ascii=False), flush=True)


def wave_parts(folder, track):
    pattern = re.compile(re.escape(track) + r"-\d{5}\.wav")
    return sorted(p for p in folder.glob(track + "-*.wav") if pattern.fullmatch(p.name))


def pcm_audio(paths, report):
    """Decode local media to mono PCM16, preserving a common playback/transcription timeline."""
    import av

    for index, path in enumerate(paths):
        with av.open(str(path), options={"protocol_whitelist": "file,pipe"}) as media:
            if not media.streams.audio:
                raise ValueError("文件没有音轨。")
            stream = media.streams.audio[0]
            resample = av.AudioResampler(format="s16", layout="mono", rate=24000)
            duration = float(stream.duration * stream.time_base) if stream.duration else 0
            seconds = 0.0
            last_report = -2.0
            for frame in media.decode(stream):
                frame.pts = None
                for converted in resample.resample(frame):
                    yield bytes(converted.planes[0])[: converted.samples * 2]
                    seconds += converted.samples / 24000
                if seconds - last_report >= 2:
                    report((index + (min(1, seconds / duration) if duration else 0)) / len(paths))
                    last_report = seconds
            for converted in resample.resample(None):
                yield bytes(converted.planes[0])[: converted.samples * 2]


def write_pcm_parts(paths, destination, track, report):
    # Ten-minute parts share the archive's existing playback and recovery format.
    part_limit = 600 * 24000 * 2
    output = None
    number = size = total = 0
    try:
        for block in pcm_audio(paths, report):
            view = memoryview(block)
            while view:
                if output is None:
                    output = wave.open(str(destination / f"{track}-{number:05d}.wav"), "wb")
                    output.setparams((1, 2, 24000, 0, "NONE", "PCM"))
                    size = 0
                    number += 1
                length = min(len(view), part_limit - size)
                output.writeframesraw(view[:length])
                total += length
                size += length
                view = view[length:]
                if size == part_limit:
                    output.close()
                    output = None
    finally:
        if output:
            output.close()
    if not total:
        raise ValueError("没有解码到音频，请检查录音文件。")


def prepare_cloud(folder, destination):
    manifest = json.loads((folder / "meeting.json").read_text(encoding="utf-8"))
    tracks = [(t, wave_parts(folder, t["Id"])) for t in manifest["Tracks"]]
    for index, (track, files) in enumerate(tracks):
        if files:
            write_pcm_parts(files, destination, track["Id"], lambda f: status(
                "正在准备" + track["Label"], (index + f) / len(tracks)))


def load_speech_model(models):
    from faster_whisper import WhisperModel

    whisper = models / "whisper-small"
    if not all((whisper / name).is_file() for name in ("config.json", "model.bin", "tokenizer.json")):
        raise RuntimeError("找不到本地 Whisper 模型。请检查会议引擎目录。")
    return WhisperModel(str(whisper), device="cpu", compute_type="int8", cpu_threads=THREADS, local_files_only=True)


def load_diarizer(models):
    community = models / "community-1"
    if (community / "config.yaml").is_file():
        import torch
        from pyannote.audio import Pipeline

        torch.set_num_threads(THREADS)
        pipeline = Pipeline.from_pretrained(str(community))

        def diarize(samples, progress):
            result = pipeline({"waveform": torch.from_numpy(samples).unsqueeze(0), "sample_rate": SAMPLE_RATE})
            progress(1, 1)
            return sorted((segment.start, segment.end, str(speaker)) for segment, speaker in result.speaker_diarization)

        return diarize, "pyannote Community-1"

    import sherpa_onnx

    segment = models / "speaker-segmentation.onnx"
    embedding = models / "speaker-embedding.onnx"
    if not segment.is_file() or not embedding.is_file():
        raise RuntimeError("找不到本地说话人分离模型。请检查会议引擎目录。")
    config = sherpa_onnx.OfflineSpeakerDiarizationConfig(
        segmentation=sherpa_onnx.OfflineSpeakerSegmentationModelConfig(
            pyannote=sherpa_onnx.OfflineSpeakerSegmentationPyannoteModelConfig(model=str(segment)),
            num_threads=THREADS,
        ),
        embedding=sherpa_onnx.SpeakerEmbeddingExtractorConfig(
            model=str(embedding), num_threads=THREADS
        ),
        clustering=sherpa_onnx.FastClusteringConfig(num_clusters=-1, threshold=0.5),
        min_duration_on=0.2,
        min_duration_off=0.35,
    )
    if not config.validate():
        raise RuntimeError("本地说话人模型设置无效。")
    pipeline = sherpa_onnx.OfflineSpeakerDiarization(config)

    def diarize(samples, progress):
        def callback(done, total):
            progress(done, total)
            return 0

        result = pipeline.process(samples, callback=callback).sort_by_start_time()
        return [(part.start, part.end, str(part.speaker)) for part in result]

    return diarize, "sherpa-onnx / pyannote segmentation 3.0"


class SpeakerTiming:
    def __init__(self, regions):
        self.regions = iter(regions)
        self.next_region = next(self.regions, None)
        self.active = []
        self.prior = None

    def identify(self, start, end):
        while self.next_region and self.next_region[0] < end:
            self.active.append(self.next_region)
            self.next_region = next(self.regions, None)

        remaining = []
        for region in self.active:
            if region[1] > start:
                remaining.append(region)
            elif self.prior is None or region[1] > self.prior[1]:
                self.prior = region
        self.active = remaining
        if not self.active:
            nearby = []
            if self.prior:
                nearby.append((start - self.prior[1], self.prior[2]))
            if self.next_region:
                nearby.append((self.next_region[0] - end, self.next_region[2]))
            speakers = {speaker for gap, speaker in nearby if gap < 0.5}
            return (next(iter(speakers)) if len(speakers) == 1 else "unknown"), False
        winner = max(self.active, key=lambda region: min(end, region[1]) - max(start, region[0]))
        overlap = any(
            other[2] != winner[2] and min(end, other[1], winner[1]) > max(start, other[0], winner[0])
            for other in self.active
        )
        return winner[2], overlap


def split_segment(segment, timing, track, duration):
    words = [(word.start, word.end, word.word) for word in segment.words or []]
    if not words:
        words = [(segment.start, segment.end, segment.text)]
    aligned = []
    for start, end, text in words:
        if not text.strip():
            continue
        start = min(duration, max(0.0, start))
        end = min(duration, max(start + 0.002, end))
        if end <= start:
            continue
        if track["Personal"]:
            speaker, overlap = "self", False
        else:
            speaker, overlap = timing.identify(start, end)
        first, last = int(1000 * start), max(int(1000 * end), int(1000 * start) + 1)
        aligned.append((first, last, speaker, overlap, text))

    current = None
    for i, (first, last, speaker, overlap, text) in enumerate(aligned):
        if speaker == "unknown" and last - first <= 1000:
            # Keep a short boundary word with its utterance when its nearby words agree.
            neighbors = set()
            if i > 0 and first - aligned[i - 1][1] <= 250:
                neighbors.add(aligned[i - 1][2])
            if i + 1 < len(aligned) and aligned[i + 1][0] - last <= 250:
                neighbors.add(aligned[i + 1][2])
            neighbors.discard("unknown")
            if len(neighbors) == 1:
                speaker = next(iter(neighbors))
        speaker_id = track["Id"] + ":" + speaker
        if current and current["Speaker"] == speaker_id and last - current["StartMs"] <= 25000:
            current["Text"] += text
            current["EndMs"] = max(last, current["EndMs"])
            current["Overlap"] = current["Overlap"] or overlap
        else:
            if current:
                yield current
            current = {
                "Track": track["Id"], "StartMs": first, "EndMs": last,
                "Speaker": speaker_id, "Text": text, "Overlap": overlap,
            }
    if current:
        yield current


def join_local_turns(turns):
    """Group consecutive fragments for reading, keeping source, speaker and real time boundaries."""
    current = None
    for turn in turns:
        if not turn["Text"].strip():
            continue
        if (current is not None and current["Track"] == turn["Track"]
                and current["Speaker"] == turn["Speaker"] and current["Overlap"] == turn["Overlap"]
                and 0 <= turn["StartMs"] - current["EndMs"] <= 1200
                and turn["EndMs"] - current["StartMs"] <= 25000
                and len(current["Text"]) + len(turn["Text"]) <= 220):
            left, right = current["Text"].rstrip(), turn["Text"].strip()
            space = (left[-1].isascii() and (left[-1].isalnum() or left[-1] in ".,!?;:")
                     and right[0].isascii() and right[0].isalnum())
            current["Text"] = left + (" " if space else "") + right
            current["EndMs"] = turn["EndMs"]
        else:
            if current is not None:
                yield current
            current = dict(turn, Text=turn["Text"].strip())
    if current is not None:
        yield current


def build_transcript(turns, engine):
    turns.sort(key=lambda turn: (turn["StartMs"], turn["Track"], turn["EndMs"]))
    turns = list(join_local_turns(turns))
    speakers = {}
    active = []
    numbered = 0
    for index, turn in enumerate(turns, 1):
        turn["Id"] = "T{:06d}".format(index)
        turn["Text"] = turn["Text"].strip()
        active = [prior for prior in active if prior["EndMs"] > turn["StartMs"]]
        for prior in active:
            if prior["Track"] != turn["Track"] and min(prior["EndMs"], turn["EndMs"]) - turn["StartMs"] > 120:
                turn["Overlap"] = prior["Overlap"] = True
        active.append(turn)
        speaker = turn["Speaker"]
        if speaker in speakers:
            continue
        suffix = speaker.rsplit(":", 1)[-1]
        if suffix == "self":
            name = "我"
        elif suffix == "unknown":
            name = "待确认发言人"
        else:
            numbered += 1
            name = "发言人 {}".format(numbered)
        speakers[speaker] = {"Id": speaker, "Name": name, "Role": ""}
    return {"Revision": 1, "Engine": engine, "Turns": turns, "Speakers": list(speakers.values())}


def recognize(asr, samples, word_timestamps=False):
    segments, _ = asr.transcribe(
        samples, task="transcribe", word_timestamps=word_timestamps,
        vad_filter=True, multilingual=True, beam_size=3, condition_on_previous_text=False,
        vad_parameters={"min_silence_duration_ms": 450, "speech_pad_ms": 200},
    )
    return segments


def listen(models):
    from faster_whisper.audio import decode_audio

    model = load_speech_model(models)
    print(json.dumps({"type": "ready"}), flush=True)
    for line in sys.stdin:
        request = json.loads(line)
        pcm = base64.b64decode(request["pcm"], validate=True)
        with io.BytesIO() as buffer:
            with wave.open(buffer, "wb") as wav:
                wav.setparams((1, 2, 24000, 0, "NONE", "PCM"))
                wav.writeframes(pcm)
            buffer.seek(0)
            samples = decode_audio(buffer, sampling_rate=SAMPLE_RATE)
        parts = [segment.text.strip() for segment in recognize(model, samples) if segment.text.strip()]
        print(json.dumps({"type": "transcript", "id": request["id"], "text": " ".join(parts)},
                         ensure_ascii=False), flush=True)


def transcribe(folder, models):
    import numpy as np
    from faster_whisper.audio import decode_audio

    manifest = json.loads((folder / "meeting.json").read_text(encoding="utf-8"))
    tracks = [(track, wave_parts(folder, track["Id"])) for track in manifest["Tracks"]]
    tracks = [(track, files) for track, files in tracks if files]
    if not tracks:
        raise RuntimeError("该会议没有可转写的录音。")
    status("正在加载本地语音模型", 0.01)
    asr = load_speech_model(models)
    diarize = None
    diarization_name = "按音轨区分"
    turns = []
    for index, (track, files) in enumerate(tracks):
        def progress(message, amount):
            status(message, (index + amount) / len(tracks))

        progress("正在读取" + track["Label"], 0.04)
        pieces = []
        for part in files:
            with part.open("rb") as audio:
                pieces.append(decode_audio(audio, sampling_rate=SAMPLE_RATE))
        samples = pieces[0] if len(pieces) == 1 else np.concatenate(pieces)
        del pieces
        duration = len(samples) / SAMPLE_RATE
        if duration < 0.1 or not np.any(samples):
            continue

        progress("正在转写" + track["Label"], 0.10)
        segments = recognize(asr, samples, word_timestamps=True)
        recognized = []
        last_status = 0.0
        for segment in segments:
            if segment.text.strip():
                recognized.append(segment)
            if segment.end - last_status >= 5:
                progress("正在转写" + track["Label"], 0.10 + 0.50 * min(1, segment.end / duration))
                last_status = segment.end
        if not recognized:
            continue

        regions = []
        if not track["Personal"]:
            progress("正在区分" + track["Label"] + "的发言人", 0.62)
            if diarize is None:
                diarize, diarization_name = load_diarizer(models)

            last_step = [-1]

            def report(done, total):
                step = int(10 * done / max(1, total))
                if step != last_step[0]:
                    last_step[0] = step
                    progress("正在区分" + track["Label"] + "的发言人", 0.62 + 0.34 * step / 10)

            regions = diarize(samples, report)
        timing = SpeakerTiming(regions)
        for segment in recognized:
            turns.extend(split_segment(segment, timing, track, duration))

    if not turns:
        raise RuntimeError("录音里没有识别到发言。")
    status("正在保存逐字稿", 0.99)
    return build_transcript(turns, "faster-whisper small + " + diarization_name)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--meeting", type=Path)
    parser.add_argument("--models", type=Path)
    parser.add_argument("--output", type=Path)
    parser.add_argument("--live", action="store_true")
    parser.add_argument("--import-audio", type=Path)
    parser.add_argument("--prepare-cloud", action="store_true")
    args = parser.parse_args()
    if args.import_audio and args.output:
        write_pcm_parts([args.import_audio], args.output, "file", lambda f: status("正在导入手机录音", f))
        return
    if args.prepare_cloud and args.meeting and args.output:
        prepare_cloud(args.meeting, args.output)
        return
    if args.live:
        os.chdir(args.models)
        listen(Path("."))
        return
    if not args.meeting or not args.output:
        parser.error("--meeting and --output are required for recorded meetings")
    meeting, output, models = args.meeting.resolve(), args.output.resolve(), args.models.resolve()
    os.chdir(models)
    document = transcribe(meeting, Path("."))
    output.write_text(json.dumps(document, ensure_ascii=False), encoding="utf-8")


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        if "--live" in sys.argv:
            print(json.dumps({"type": "error", "message": str(error)}, ensure_ascii=False), flush=True)
        else:
            print(str(error), file=sys.stderr)
        sys.exit(1)
