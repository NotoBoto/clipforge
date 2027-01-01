import contextlib
import importlib
import io
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

import numpy as np

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "worker"))
from clipforge_worker.runner import main

SEGMENTS = [
    SimpleNamespace(start=0.5, end=1.904, text=" Раз два."),
    SimpleNamespace(start=2, end=3, text=" "),
    SimpleNamespace(start=5, end=6, text=" three"),
]


class SpeechAgainTest(unittest.TestCase):
    """The whole step; the library and ffmpeg are imitations."""

    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.folder = Path(folder.name)
        self.job = {
            "clips": [{"video": f"{n}.mp4", "out": str(self.folder / f"{n}.part.json")} for n in "ab"],
            "audio": str(self.folder / "speech.pcm"),
            "ffmpeg": "ffmpeg",
            "model": "folder of the model",
            "compute": "float16",
            "batch": 8,
            "language": "ru",
            "multilingual": True,
            "vad": {"max_speech_duration_s": 30, "min_silence_duration_ms": 160},
        }
        self.audio = np.zeros(16000 * 8, np.float32)
        self.pieces = [{"start": 8000, "end": 32000}, {"start": 80000, "end": 96000}]
        self.library = mock.MagicMock()
        self.transcribe = self.library.BatchedInferencePipeline.return_value.transcribe

    def step(self, segments: list) -> tuple[int, list[str]]:
        self.transcribe.side_effect = lambda *_a, **_k: (iter(segments), None)
        self.library.vad.get_speech_timestamps.return_value = self.pieces
        file = self.folder / "job.json"
        file.write_text(json.dumps(self.job), encoding="utf-8")
        out = io.StringIO()
        with (
            mock.patch.dict(sys.modules, {"faster_whisper": self.library, "faster_whisper.vad": self.library.vad}),
            mock.patch.dict(os.environ),
            mock.patch("clipforge_worker.speech_again.sound", return_value=self.audio),
            contextlib.redirect_stdout(out),
        ):
            code = main(["speech_again", str(file)])
        return code, out.getvalue().splitlines()

    def read(self, clip: str) -> list:
        return json.loads((self.folder / f"{clip}.part.json").read_text(encoding="utf-8"))["segments"]

    def test_SAFE_4_every_clip_with_one_start_of_the_model(self):
        self.assertEqual(self.step(SEGMENTS), (0, ['{"done": 1, "total": 2}', '{"done": 2, "total": 2}']))
        want = [{"s": 0.5, "e": 1.9, "text": "Раз два."}, {"s": 5, "e": 6, "text": "three"}]
        self.assertEqual((self.read("a"), self.read("b")), (want, want))
        self.library.WhisperModel.assert_called_once_with(
            "folder of the model", device="cuda", compute_type="float16", local_files_only=True
        )

    def test_QP_1_the_library_is_asked_as_in_the_measured_run(self):
        self.step(SEGMENTS)
        ours = self.transcribe.call_args
        self.library.vad.VadOptions.assert_called_with(**self.job["vad"])
        with mock.patch.object(sys, "path", [str(ROOT / "stage01"), *sys.path]):
            probe = importlib.import_module("check13_safety.language")
        pipe = SimpleNamespace(transcribe=self.transcribe)
        text = probe.heard(pipe, self.audio, "auto", lambda _audio: self.pieces)["text"]
        self.assertEqual(self.transcribe.call_args, ours)
        self.assertEqual(text, " ".join(s["text"] for s in self.read("a")))
        self.assertEqual(probe.VAD, self.job["vad"])

    def test_silence_is_an_empty_transcript(self):
        self.pieces = []
        self.assertEqual(self.step(SEGMENTS)[0], 0)
        self.assertEqual(self.read("b"), [])
        self.transcribe.assert_not_called()


if __name__ == "__main__":
    unittest.main()
