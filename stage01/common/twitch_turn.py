"""One tool run against Twitch at a time, with a pause between runs (video frame 5, chat frame 2)."""
import os
import sys
import time
from contextlib import contextmanager

from common.paths import DATA

PAUSE = 30  # seconds between the end of one run and the start of the next
LOCK = DATA / "twitch.lock"
LAST = DATA / "twitch.last"


@contextmanager
def twitch_turn():
    DATA.mkdir(parents=True, exist_ok=True)
    try:
        fd = os.open(LOCK, os.O_CREAT | os.O_EXCL | os.O_WRONLY)
    except FileExistsError:
        # shortcut: a killed run leaves the lock behind, delete it by hand after checking no run is alive
        sys.exit(f"another run against Twitch is in progress ({LOCK.name} exists)")
    os.close(fd)
    try:
        if LAST.exists():
            time.sleep(max(0.0, PAUSE - (time.time() - LAST.stat().st_mtime)))
        yield
    finally:
        LAST.touch()
        LOCK.unlink()
