"""Check 18: pyannote community-1 on one wav file -> RTTM. Runs in its own environment (tools\\pyannote-venv);
started by "run.py pyannote", which watches the video memory and the temperature.

  python pyannote_run.py <model folder> <wav> <rttm> [--batch N] [--exclusive]
  python pyannote_run.py <model folder> <wav> <folder> --size 300 --starts 0 180 ...   pieces, <folder>/<start>.rttm each
  python pyannote_run.py <model folder> <wav> <json> --prints <jobs.json>              voice prints: a job is a list of
                                                                                       [start, end], glued into one sound

Telemetry is off, the hub is offline; plain Python connections are refused on top of that (not a full isolation:
native code and DNS are not covered).
"""
import argparse
import json
import os
import socket
import sys
import time
import wave
from pathlib import Path

HOME = Path(sys.prefix).parent / "pyannote-home"  # caches: not in the user's profile
os.environ.update({"PYANNOTE_METRICS_ENABLED": "false", "HF_HUB_OFFLINE": "1", "HF_HUB_DISABLE_TELEMETRY": "1", "HF_HOME": str(HOME / "hf"),
                   "TORCH_HOME": str(HOME / "torch"), "MPLCONFIGDIR": str(HOME / "matplotlib")})


def refuse(*_a, **_k):
    raise OSError("this script must not use the network")


socket.socket.connect = socket.socket.connect_ex = refuse

import numpy as np  # noqa: E402
import torch  # noqa: E402
from pyannote.audio import Pipeline  # noqa: E402
from pyannote.audio.telemetry.metrics import is_metrics_enabled  # noqa: E402


def main() -> None:
    p = argparse.ArgumentParser()
    for name in ("folder", "wav", "out"):
        p.add_argument(name, type=Path)
    p.add_argument("--batch", type=int)
    p.add_argument("--exclusive", action="store_true", help="one voice at every moment")
    p.add_argument("--size", type=int)
    p.add_argument("--starts", type=int, nargs="+")
    p.add_argument("--prints", type=Path)
    a = p.parse_args()
    folder, wav = a.folder, a.wav
    assert not is_metrics_enabled(), "telemetry must be off"
    assert (folder / "config.yaml").is_file(), f"no model in {folder}"  # another path would be looked for on the hub
    pipeline = Pipeline.from_pretrained(folder)
    if a.batch:
        pipeline.segmentation_batch_size = pipeline.embedding_batch_size = a.batch
    pipeline.to(torch.device("cuda"))
    with wave.open(str(wav)) as w:
        assert (w.getnchannels(), w.getsampwidth()) == (1, 2), "mono, 16 bits"
        rate, sound = w.getframerate(), np.frombuffer(w.readframes(w.getnframes()), np.int16)
    sound = torch.from_numpy(sound.astype(np.float32) / 32768)[None]
    t = time.time()
    cut = lambda s, e: sound[:, int(s * rate):int(e * rate)]  # noqa: E731

    def diarize(what, rttm: Path) -> None:
        out = pipeline({"waveform": what, "sample_rate": rate, "uri": "rec"})
        part = rttm.with_suffix(".part")  # a run stopped halfway must not pass for a finished one
        with open(part, "w", encoding="utf-8") as f:
            (out.exclusive_speaker_diarization if a.exclusive else out.speaker_diarization).write_rttm(f)
        part.replace(rttm)

    if a.prints:
        jobs = json.loads(a.prints.read_text(encoding="utf-8"))
        # the model of the pipeline itself: WeSpeaker, the same loudness and features as inside it
        got = [pipeline._embedding(torch.cat([cut(s, e) for s, e in job], dim=1)[None])[0].tolist() for job in jobs]
        a.out.write_text(json.dumps(got), encoding="utf-8")
    elif a.starts:
        for s in a.starts:
            diarize(cut(s, s + a.size), a.out / f"{s:06}.rttm")
    else:
        diarize(sound, a.out)
    print(f"{time.time() - t:.1f} s without the model load; torch: peak {torch.cuda.max_memory_allocated() >> 20} MiB in tensors, "
          f"{torch.cuda.max_memory_reserved() >> 20} MiB reserved")


if __name__ == "__main__":
    main()
