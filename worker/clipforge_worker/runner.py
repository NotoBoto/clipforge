"""Runs one step: python -m clipforge_worker <step> <job.json> (RUN-4).

stdout: progress lines only, {"done": 12, "total": 340}; stderr: the technical log.
Exit code 0: success; 1: the step failed; 2: wrong arguments.
"""

import importlib
import json
import sys
import traceback
from collections.abc import Mapping
from pathlib import Path

# The name of a step -> its module with run(job: dict, progress) -> None. A step imports heavy
# libraries inside run, so that the rest works and is tested without them.
STEPS: dict[str, str] = {
    "alerts": "clipforge_worker.alerts",
    "frame_kind": "clipforge_worker.frame_kind",
    "layout": "clipforge_worker.layout",
    "mark_seen": "clipforge_worker.mark_seen",
    "speech": "clipforge_worker.speech",
    "speech_again": "clipforge_worker.speech_again",
}


def progress(done: int, total: int | None = None) -> None:
    """Called by the work itself, not by a thread: a thread would go on when the work hangs."""
    print(json.dumps({"done": done} if total is None else {"done": done, "total": total}), flush=True)


def place(error: BaseException) -> str:
    """The type and the place of an exception without its text: the text may hold speech or chat (LOG-2)."""
    frames = traceback.extract_tb(error.__traceback__)
    return f"{type(error).__name__} at " + " > ".join(f"{Path(f.filename).name}:{f.lineno} {f.name}" for f in frames)


def main(args: list[str], steps: Mapping[str, str] = STEPS) -> int:
    if len(args) != 2 or args[0] not in steps:
        print(f"usage: <step> <job.json>; steps: {', '.join(steps)}", file=sys.stderr)
        return 2
    try:
        job = json.loads(Path(args[1]).read_text(encoding="utf-8"))
        importlib.import_module(steps[args[0]]).run(job, progress)
    except Exception as error:  # noqa: BLE001 - any failure of a step is one exit code
        cause: BaseException | None = error
        while cause:
            print(place(cause), file=sys.stderr)
            cause = cause.__cause__ or cause.__context__
        return 1
    return 0
