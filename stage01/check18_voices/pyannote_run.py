"""Check 18: pyannote community-1 on one wav file -> RTTM. Runs in its own environment (tools\\pyannote-venv);
started by "run.py pyannote", which watches the video memory and the temperature.

  python pyannote_run.py <model folder> <wav> <rttm> [batch]

Telemetry is off, the hub is offline; plain Python connections are refused on top of that (not a full isolation:
native code and DNS are not covered).
"""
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
    folder, wav, rttm = map(Path, sys.argv[1:4])
    assert not is_metrics_enabled(), "telemetry must be off"
    assert (folder / "config.yaml").is_file(), f"no model in {folder}"  # another path would be looked for on the hub
    pipeline = Pipeline.from_pretrained(folder)
    if len(sys.argv) > 4:
        pipeline.segmentation_batch_size = pipeline.embedding_batch_size = int(sys.argv[4])
    pipeline.to(torch.device("cuda"))
    with wave.open(str(wav)) as w:
        assert (w.getnchannels(), w.getsampwidth()) == (1, 2), "mono, 16 bits"
        rate, sound = w.getframerate(), np.frombuffer(w.readframes(w.getnframes()), np.int16)
    sound = torch.from_numpy(sound.astype(np.float32) / 32768)[None]
    t = time.time()
    out = pipeline({"waveform": sound, "sample_rate": rate, "uri": "rec"})
    part = rttm.with_suffix(".part")  # a run stopped halfway must not pass for a finished one
    with open(part, "w", encoding="utf-8") as f:
        out.speaker_diarization.write_rttm(f)
    part.replace(rttm)
    print(f"{time.time() - t:.1f} s without the model load; torch: peak {torch.cuda.max_memory_allocated() >> 20} MiB in tensors, "
          f"{torch.cuda.max_memory_reserved() >> 20} MiB reserved")


if __name__ == "__main__":
    main()
