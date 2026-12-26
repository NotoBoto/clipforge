import contextlib
import io
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from clipforge_worker.runner import main

# The engine reads the same file in TranscriptTests.
EXAMPLE = Path(__file__).resolve().parents[2] / "tests/ClipForge.Engine.Tests/Fixtures/transcript_example.jsonl"

SEGMENTS = [
    SimpleNamespace(
        start=0.5,
        end=1.904,
        text=" Привет, чат.",
        words=[
            SimpleNamespace(start=0.5, end=1.1, word=" Привет,", probability=0.98765),
            SimpleNamespace(start=1.25, end=1.904, word=" чат.", probability=0.5),
        ],
    ),
    SimpleNamespace(start=2.0, end=2.4, text=" ...", words=None),
]


class SpeechTest(unittest.TestCase):
    """The whole step with the real ffmpeg; only the model is an imitation."""

    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.folder = Path(folder.name)
        self.job = {
            "video": str(self.folder / "video.mkv"),
            "audio": str(self.folder / "speech.pcm"),
            "out": str(self.folder / "transcript.part.jsonl"),
            "ffmpeg": "ffmpeg",
            "model": "folder of the model",
            "compute": "float16",
            "batch": 8,
            "language": "ru",
        }
        tone = ["-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=3", "-ac", "2"]
        subprocess.run(["ffmpeg", "-v", "error", *tone, self.job["video"]], check=True)
        self.library = mock.Mock()
        self.transcribe = self.library.BatchedInferencePipeline.return_value.transcribe

    def step(self, segments: list) -> tuple[int, list[str]]:
        self.transcribe.return_value = (iter(segments), None)
        file = self.folder / "job.json"
        file.write_text(json.dumps(self.job), encoding="utf-8")
        out = io.StringIO()
        with mock.patch.dict(sys.modules, faster_whisper=self.library), contextlib.redirect_stdout(out):
            code = main(["speech", str(file)])
        return code, out.getvalue().splitlines()

    def test_ASR_1_sound_and_settings(self):
        self.assertEqual(self.step(SEGMENTS)[0], 0)
        self.library.WhisperModel.assert_called_once_with(
            "folder of the model", device="cuda", compute_type="float16", local_files_only=True
        )
        (audio,), settings = self.transcribe.call_args
        self.assertEqual(settings, {"batch_size": 8, "language": "ru", "word_timestamps": True})
        self.assertEqual(audio.dtype, np.float32)
        self.assertAlmostEqual(len(audio) / 16000, 3, delta=0.05)
        # The tone is still 440 Hz and no louder than 1: the rate and the scale are right.
        self.assertAlmostEqual(np.abs(np.fft.rfft(audio)).argmax() * 16000 / len(audio), 440, delta=1)
        self.assertTrue(0.01 < np.abs(audio).max() <= 1)
        self.assertFalse(Path(self.job["audio"]).exists())  # FILE-1

    def test_ASR_2_transcript(self):
        self.step(SEGMENTS)
        self.assertEqual(Path(self.job["out"]).read_text(encoding="utf-8"), EXAMPLE.read_text(encoding="utf-8"))

    def test_ASR_3_progress_on_every_segment(self):
        self.assertEqual(self.step(SEGMENTS)[1], ['{"done": 1, "total": 3}', '{"done": 2, "total": 3}'])

    def test_ASR_4_no_speech_is_an_empty_transcript(self):
        self.assertEqual(self.step([]), (0, []))
        self.assertEqual(Path(self.job["out"]).read_bytes(), b"")

    def test_ffmpeg_failure_is_a_failure_of_the_step(self):
        Path(self.job["video"]).write_bytes(b"not a video")
        self.assertEqual(self.step(SEGMENTS), (1, []))
        self.assertFalse(Path(self.job["out"]).exists())


if __name__ == "__main__":
    unittest.main()
