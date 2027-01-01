"""The step "speech": the transcript of a recording with the time of every word (ASR-1...ASR-3).

job: video; audio - a temporary file for the sound; out - the transcript, a line per segment; ffmpeg - the program;
model - the folder of a faster-whisper model; compute, batch - how it runs (float16, 8); language - "ru".
"""

import json
import os
import subprocess
import sys
from pathlib import Path

RATE = 16000


def sound(ffmpeg: str, video: str, audio: Path):
    """16 kHz mono as floats. ffmpeg decodes it: the decoder of the library failed with the installed PyAV."""
    import numpy as np

    try:
        subprocess.run(
            [ffmpeg, "-nostdin", "-v", "error", "-y", "-i", video, "-vn"]
            + ["-ac", "1", "-ar", str(RATE), "-f", "s16le", str(audio)],
            check=True,
            stdout=subprocess.DEVNULL,  # ours is for progress only
        )
        return np.fromfile(audio, np.int16).astype(np.float32) / 32768
    finally:
        audio.unlink(missing_ok=True)  # FILE-1


def prepare() -> None:
    """Before faster_whisper is imported."""
    # ctranslate2 looks for the CUDA libraries of the nvidia-* packages on PATH
    for folder in Path(sys.prefix, "Lib", "site-packages", "nvidia").glob("*/bin"):
        os.environ["PATH"] = f"{folder};{os.environ['PATH']}"
    # Never the network: without tokenizer.json in the folder of the model the library would download one
    os.environ["HF_HUB_OFFLINE"] = "1"


def run(job: dict, progress) -> None:
    prepare()
    from faster_whisper import BatchedInferencePipeline, WhisperModel

    audio = sound(job["ffmpeg"], job["video"], Path(job["audio"]))
    total = len(audio) // RATE
    model = WhisperModel(job["model"], device="cuda", compute_type=job["compute"], local_files_only=True)
    segments, _ = BatchedInferencePipeline(model).transcribe(
        audio, batch_size=job["batch"], language=job["language"], word_timestamps=True
    )
    with Path(job["out"]).open("w", encoding="utf-8", newline="\n") as out:
        for segment in segments:  # a generator: the recognition happens here
            words = [
                {"s": round(w.start, 2), "e": round(w.end, 2), "w": w.word.strip(), "p": round(w.probability, 3)}
                for w in segment.words or []
            ]
            line = {"s": round(segment.start, 2), "e": round(segment.end, 2), "text": segment.text.strip()}
            out.write(json.dumps({**line, "words": words}, ensure_ascii=False) + "\n")
            progress(int(segment.end), total)
