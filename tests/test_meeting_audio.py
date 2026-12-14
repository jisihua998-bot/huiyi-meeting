"""Run with the bundled Python to check phone formats without a key or a microphone."""
import math
import struct
import sys
import tempfile
import unittest
import wave
from pathlib import Path

import av

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "speech"))
from meeting_worker import join_local_turns, write_pcm_parts


class PhoneAudioTest(unittest.TestCase):
    def test_fragments_keep_speaker_and_pauses(self):
        def turn(start, end, speaker, text):
            return dict(Track="mic", Speaker=speaker, StartMs=start, EndMs=end, Overlap=False, Text=text)
        old = [turn(0,900,"a","A test."), turn(1000,2000,"a","Next sentence."),
               turn(2000,2500,"b","同意"), turn(2600,3000,"b","这个时间"), turn(6000,6500,"b","另一件事")]
        merged = list(join_local_turns(old))
        self.assertEqual([(t["Text"], t["StartMs"], t["EndMs"]) for t in merged],
                         [("A test. Next sentence.",0,2000), ("同意这个时间",2000,3000), ("另一件事",6000,6500)])
        self.assertEqual(old[0]["Text"], "A test.")

    def test_formats_and_duration(self):
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            original = folder / "源录音.wav"
            with wave.open(str(original), "wb") as audio:
                audio.setparams((1, 2, 24000, 0, "NONE", "PCM"))
                audio.writeframes(b"".join(struct.pack("<h", int(6000 * math.sin(i / 12))) for i in range(24000)))
            inputs = [original]
            for ext, fmt, codec, rate in [
                ("m4a", "ipod", "aac", 44100), ("3gp", "3gp", "aac", 44100),
                ("mp3", "mp3", "libmp3lame", 24000), ("opus", "ogg", "libopus", 48000)]:
                name = folder / ("手机 样本." + ext)
                with av.open(str(original)) as src, av.open(str(name), "w", format=fmt) as dst:
                    stream = dst.add_stream(codec, rate=rate)
                    stream.layout = "mono"
                    for frame in src.decode(audio=0):
                        frame.pts = None
                        for packet in stream.encode(frame):
                            dst.mux(packet)
                    for packet in stream.encode(None):
                        dst.mux(packet)
                inputs.append(name)
            amr = folder / "test.amr"
            amr.write_bytes(b"#!AMR\n" + (b"\x3c" + bytes(31)) * 50)
            inputs.append(amr)
            for source in inputs:
                with self.subTest(source=source.suffix):
                    dest = folder / source.suffix[1:]
                    dest.mkdir()
                    write_pcm_parts([source], dest, "file", lambda _: None)
                    with wave.open(str(dest / "file-00000.wav"), "rb") as result:
                        self.assertEqual((result.getnchannels(), result.getframerate(), result.getsampwidth()), (1,24000,2))
                        self.assertLess(abs(result.getnframes()/24000 - 1), 0.15)

if __name__ == "__main__":
    unittest.main()
