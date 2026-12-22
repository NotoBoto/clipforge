"""Check 6: run one speech recognition model over one recording; time, video memory, word timestamps.

Run with the check's own environment (outside the repository):
    C:\\dev\\clipforge-data\\tools\\asr-venv\\Scripts\\python stage01/check06_asr/run.py --rec <label> --model large-v3 [--batch 8]

Output goes to the data folder only: check06/transcripts/<label>__<model>__<mode>.jsonl (one segment per line,
with words) and one line in check06/runs.jsonl. One run per process, so the video memory peak belongs to one model.
"""
import argparse
import json
import os
import subprocess
import sys
import threading
import time
import wave
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from common.paths import DATA, DEV  # noqa: E402

OUT = DATA / "check06"
MODELS = DEV / "models" / "asr"
RATE = 16000


def audio_path(rec: str) -> Path:
    """16 kHz mono wav of the recording, extracted once; the extraction time is written next to it."""
    wav = OUT / "audio" / f"{rec}.wav"
    if not wav.exists():
        src = DATA / "check05" / rec / f"{rec}_full.mp4"
        wav.parent.mkdir(parents=True, exist_ok=True)
        tmp = wav.with_suffix(".part.wav")
        t = time.perf_counter()
        subprocess.run(["ffmpeg", "-v", "error", "-y", "-i", str(src), "-vn", "-ac", "1", "-ar", str(RATE),
                        "-c:a", "pcm_s16le", str(tmp)], check=True)
        tmp.replace(wav)
        wav.with_suffix(".json").write_text(json.dumps({"extract_s": round(time.perf_counter() - t, 1)}))
    return wav


def gpu_used_mib() -> int:
    out = subprocess.run(["nvidia-smi", "--query-gpu=memory.used", "--format=csv,noheader,nounits"],
                         capture_output=True, text=True, check=True).stdout
    return int(out.split()[0])


class GpuPeak(threading.Thread):
    """Polls nvidia-smi: the card has no other heavy task during a measurement (plan, section 2.5)."""

    def __init__(self):
        super().__init__(daemon=True)
        self.peak = 0
        self.stop = threading.Event()

    def run(self):
        while not self.stop.wait(1.0):
            self.peak = max(self.peak, gpu_used_mib())


def main() -> None:
    p = argparse.ArgumentParser()
    p.add_argument("--rec", required=True, help="recording label from labels.json")
    p.add_argument("--model", required=True, help="faster-whisper model name")
    p.add_argument("--batch", type=int, default=0, help="0 = sequential decoding, N = batched pipeline")
    p.add_argument("--compute", default="float16")
    p.add_argument("--limit", type=float, default=0, help="seconds from the start (trial run); 0 = whole recording")
    a = p.parse_args()

    mode = f"b{a.batch}" if a.batch else "seq"
    name = f"{a.rec}__{a.model}__{mode}" + (f"__first{int(a.limit)}s" if a.limit else "")
    dst = OUT / "transcripts" / f"{name}.jsonl"
    if dst.exists():
        print(f"{name}: transcript exists, skipped")
        return
    dst.parent.mkdir(parents=True, exist_ok=True)

    # ctranslate2 looks for the CUDA libraries of the nvidia-* wheels on PATH
    for d in (Path(sys.prefix) / "Lib" / "site-packages" / "nvidia").glob("*/bin"):
        os.environ["PATH"] = f"{d};{os.environ['PATH']}"
    import numpy as np
    from faster_whisper import BatchedInferencePipeline, WhisperModel

    # the wav is read here, not by the library: its decoder call fails with the installed PyAV 19
    with wave.open(str(audio_path(a.rec))) as w:
        assert (w.getframerate(), w.getnchannels(), w.getsampwidth()) == (RATE, 1, 2)
        frames = w.readframes(int(a.limit * RATE) if a.limit else w.getnframes())
    audio = np.frombuffer(frames, np.int16).astype(np.float32) / 32768.0
    audio_s = len(audio) / RATE

    base = gpu_used_mib()
    peak = GpuPeak()
    peak.start()
    t = time.perf_counter()
    model = WhisperModel(a.model, device="cuda", compute_type=a.compute, download_root=str(MODELS))
    load_s = time.perf_counter() - t

    kw = dict(language="ru", word_timestamps=True)
    t = time.perf_counter()  # before transcribe(): it detects silence and computes features before returning
    if a.batch:
        segments, _ = BatchedInferencePipeline(model).transcribe(audio, batch_size=a.batch, **kw)
    else:
        segments, _ = model.transcribe(audio, vad_filter=True, **kw)

    words = 0
    tmp = dst.with_suffix(".part")
    with tmp.open("w", encoding="utf-8") as f:
        for s in segments:  # a generator: decoding happens here
            ws = [{"s": round(w.start, 2), "e": round(w.end, 2), "w": w.word.strip(), "p": round(w.probability, 3)}
                  for w in s.words or []]
            words += len(ws)
            f.write(json.dumps({"s": round(s.start, 2), "e": round(s.end, 2), "text": s.text.strip(), "words": ws},
                               ensure_ascii=False) + "\n")
    run_s = time.perf_counter() - t
    peak.stop.set()

    rec = {"rec": a.rec, "model": a.model, "mode": mode, "compute": a.compute, "limit_s": a.limit,
           "audio_s": round(audio_s, 1), "load_s": round(load_s, 1), "run_s": round(run_s, 1),
           "s_per_hour": round(run_s / audio_s * 3600, 1), "words": words,
           "gpu_base_mib": base, "gpu_peak_mib": peak.peak, "when": time.strftime("%Y-%m-%d %H:%M:%S")}
    with (OUT / "runs.jsonl").open("a", encoding="utf-8") as f:
        f.write(json.dumps(rec, ensure_ascii=False) + "\n")
    tmp.replace(dst)  # last: a transcript without its line in runs.jsonl would be skipped on the next start
    print(json.dumps(rec, ensure_ascii=False))


if __name__ == "__main__":
    main()
