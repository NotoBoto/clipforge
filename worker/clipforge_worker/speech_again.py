"""The speech of finished clips once more, each piece in the language it was said in (SAFE-4).

The way is the one measured by QP-1 (stage01/check13_safety/language.py, `auto`); a test compares the two.
job: clips - a list of {video, out}; audio - a temporary file for the sound; ffmpeg - the program; model - the folder of a
faster-whisper model; compute, batch, language, multilingual, vad - how it runs.
"""

import json
from pathlib import Path

from .speech import RATE, prepare, sound


def heard(pipe, audio, job: dict, find_speech) -> list[dict]:
    """The pieces between pauses go to the library as they are: by itself it glues them together and gives up to 30 s one
    language. The word times are not asked for: the measured run had none."""
    pieces = [{k: p[k] / RATE for k in ("start", "end")} for p in find_speech(audio)]
    if not pieces:
        return []
    settings = {k: job[k] for k in ("language", "multilingual")}
    segments, _ = pipe.transcribe(audio, batch_size=job["batch"], clip_timestamps=pieces, **settings)
    return [{"s": round(x.start, 2), "e": round(x.end, 2), "text": x.text.strip()} for x in segments if x.text.strip()]


def run(job: dict, progress) -> None:
    prepare()
    from faster_whisper import BatchedInferencePipeline, WhisperModel
    from faster_whisper.vad import VadOptions, get_speech_timestamps

    model = WhisperModel(job["model"], device="cuda", compute_type=job["compute"], local_files_only=True)
    pipe = BatchedInferencePipeline(model)
    for n, clip in enumerate(job["clips"], 1):
        audio = sound(job["ffmpeg"], clip["video"], Path(job["audio"]))
        segments = heard(pipe, audio, job, lambda x: get_speech_timestamps(x, VadOptions(**job["vad"])))
        Path(clip["out"]).write_text(json.dumps({"segments": segments}, ensure_ascii=False), encoding="utf-8")
        progress(n, len(job["clips"]))
