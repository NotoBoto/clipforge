"""An imitation of a step for the tests of the engine and of the worker: python -m tests.fake_worker fake <job.json>.

job["do"] says what happens; job["out"] is a file to write.
"""

import os
import subprocess
import sys
import time
from pathlib import Path

from clipforge_worker.runner import main

SLEEP = "import time; time.sleep(600)"
# Windows needs a while to take its memory back: the process is closed, but not at once.
HEAVY = "import time; held = b'x' * (400 << 20); print(flush=True); time.sleep(600)"
# Starts a process, prints its id and ends.
MIDDLE = f"import subprocess, sys; print(subprocess.Popen([sys.executable, '-c', {SLEEP!r}]).pid)"


def run(job: dict, progress) -> None:
    out = Path(job["out"])
    match job["do"]:
        case "work":
            print("not a progress line", flush=True)
            for n in range(3):
                progress(n + 1, 3)
            out.write_text("готово", encoding="utf-8")
        case "fail":
            raise ValueError("a secret text")
        case "hang":
            time.sleep(600)
        case "talk":  # lines, but no progress: a hung step for Python, a live program for ffmpeg
            for n in range(job["seconds"] * 5):
                print(f"line {n}", file=sys.stderr, flush=True)
                time.sleep(0.2)
        case "slow":
            for n in range(job["seconds"] * 5):
                progress(n)
                time.sleep(0.2)
        case "grow":
            with out.open("wb", buffering=0) as file:
                for _ in range(job["seconds"] * 5):
                    file.write(b"x" * 1000)
                    time.sleep(0.2)
        case "half":
            out.write_text("half", encoding="utf-8")
            os._exit(3)
        case "flood":
            line = "x" * 999
            for _ in range(10_000):
                print(line, file=sys.stderr)
        case "tree" | "orphan" as do:
            child = subprocess.Popen([sys.executable, "-c", SLEEP])
            out.with_suffix(".tmp").write_text(f"{os.getpid()} {child.pid}", encoding="utf-8")
            out.with_suffix(".tmp").replace(out)
            if do == "tree":
                time.sleep(600)
        case "heavy":
            child = subprocess.Popen([sys.executable, "-c", HEAVY], stdout=subprocess.PIPE)
            child.stdout.readline()
            out.with_suffix(".tmp").write_text(f"{os.getpid()} {child.pid}", encoding="utf-8")
            out.with_suffix(".tmp").replace(out)
            time.sleep(600)
        case "grandchild":  # the grandchild holds stderr of the step and has no living parent
            with out.open("w", encoding="utf-8") as file:
                subprocess.run([sys.executable, "-c", MIDDLE], stdout=file, check=True)
            while not out.with_suffix(".end").exists():  # the test opens the grandchild meanwhile
                time.sleep(0.05)
        case "input":
            out.write_text(repr(sys.stdin.read()), encoding="utf-8")
        case other:
            raise NotImplementedError(other)


if __name__ == "__main__":
    # The step is this file itself; "tests.fake_worker" is what the module is called when it is imported.
    sys.exit(main(sys.argv[1:], {"fake": "tests.fake_worker"}))
