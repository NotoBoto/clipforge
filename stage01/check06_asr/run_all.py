"""Check 6: every model variant over every recording, one process per run, fast variants first.

    Start-Process -WindowStyle Hidden <asr-venv>\\Scripts\\python.exe stage01\\check06_asr\\run_all.py

Started detached so that it outlives the session. Safe to start again after a break: run.py skips
transcripts that already exist. Writes check06/run_all.log and, at the end, check06/run_all.done.
"""
import subprocess
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from common.paths import DATA, labels  # noqa: E402

OUT = DATA / "check06"
FAST = [("large-v3-turbo", 0), ("large-v3-turbo", 8), ("large-v3", 8)]
SLOW = [("large-v3", 0), ("medium", 0)]

recs = sorted(k for k in labels() if "-" in k)  # recordings are "<channel>-<n>", channels have no dash
first, longest = recs[1:], recs[:1]  # the longest recording came last and goes last
plan = [(r, v) for vs in (FAST, SLOW) for r in first for v in vs] + [(r, v) for r in longest for v in FAST + SLOW]

done = OUT / "run_all.done"
done.unlink(missing_ok=True)
failed = 0
with (OUT / "run_all.log").open("a", encoding="utf-8") as log:
    for rec, (model, batch) in plan:
        code = subprocess.run([sys.executable, str(Path(__file__).with_name("run.py")), "--rec", rec,
                               "--model", model, "--batch", str(batch)], stdout=log, stderr=log,
                              # GPU runs go at lowered priority so the PC stays usable (user rule of 22.12.2026)
                              creationflags=subprocess.BELOW_NORMAL_PRIORITY_CLASS).returncode
        if code:
            failed += 1
            log.write(f"FAILED {rec} {model} {batch}: exit {code}\n")
        log.flush()
done.write_text(f"failed: {failed}\n")
