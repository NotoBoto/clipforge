"""Check 3: chat of a recording with TwitchDownloader, inside the chat frames of
docs/stage01/03_chat_client_id.md (one thread, .txt, no -E). Chat with nicknames stays in the data folder.

  python run.py download К1-З3 --tag d1      download (after the recording itself, never in parallel)
  python run.py stats    К1-З3 --tag d1      counts and the busiest minutes
  python run.py compare  К1-З3 d1 d2         two downloads of one chat: counts only
"""
import argparse
import re
import subprocess
import sys
import time
from collections import Counter
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "check05_video"))
from common.paths import DATA, labels  # noqa: E402
from common.twitch_turn import twitch_turn  # noqa: E402
from run import CLI, check_frames  # noqa: E402  (check05: the recording must be inside the frames)

OUT = DATA / "check03"
STAMP = re.compile(r"^\[(\d+):(\d\d):(\d\d)\]")
CHAT_TIMEOUT = 3600  # seconds; a hang is a failure (chat frame 3): stop and report


def chat_file(label: str, tag: str) -> Path:
    return OUT / label / f"{label}_chat_{tag}.txt"


def messages(label: str, tag: str) -> list:
    return [x for x in chat_file(label, tag).read_text(encoding="utf-8").splitlines() if x.strip()]


def download(label: str, tag: str):
    check_frames(label)
    target = chat_file(label, tag)
    target.parent.mkdir(parents=True, exist_ok=True)
    if target.exists():
        sys.exit(f"{target.name} already exists")
    log = target.with_suffix(".log")
    cmd = [str(CLI), "chatdownload", "-u", labels()[label], "-o", str(target), "-t", "1",
           "--timestamp-format", "Relative", "--collision", "Exit", "--banner", "false",
           "--temp-path", str(DATA / "tmp"), "--log-level", "Status,Info,Warning,Error,Verbose"]
    started = time.time()
    with open(log, "wb") as f:
        try:
            code = subprocess.run(cmd, stdout=f, stderr=subprocess.STDOUT, timeout=CHAT_TIMEOUT).returncode
        except subprocess.TimeoutExpired:
            code = -1
    print(f"{label} chat {tag}: exit {code}, {time.time() - started:.0f} s")
    if code != 0:  # frame 3 of the chat frames: stop and report, change nothing
        sys.exit(f"{label}: chat download FAILED - see {log.name}; stop and tell the user")
    stats(label, tag)


def stats(label: str, tag: str):
    rows = messages(label, tag)
    minutes = Counter()
    unstamped = 0
    for x in rows:
        m = STAMP.match(x)
        if m:
            minutes[int(m.group(1)) * 60 + int(m.group(2))] += 1
        else:
            unstamped += 1  # a line break inside a message
    last = max(minutes) if minutes else 0
    print(f"{label} chat {tag}: {len(rows) - unstamped} messages, {unstamped} lines without a stamp, "
          f"last stamp at minute {last}, {len(set(rows))} distinct lines")
    counts = sorted(minutes.values())
    if counts:
        print(f"  per minute: median {counts[len(counts) // 2]}, max {counts[-1]}, "
              f"minutes without messages {last + 1 - len(minutes)}")
        print("  busiest minutes (h:mm x count):",
              ", ".join(f"{m // 60}:{m % 60:02d} x{n}" for m, n in minutes.most_common(5)))


def compare(label: str, a: str, b: str):
    ca, cb = Counter(messages(label, a)), Counter(messages(label, b))
    print(f"{label}: {a} {sum(ca.values())} lines, {b} {sum(cb.values())} lines, "
          f"only in {a}: {sum((ca - cb).values())}, only in {b}: {sum((cb - ca).values())}")


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("mode", choices=["download", "stats", "compare"])
    ap.add_argument("label")
    ap.add_argument("tags", nargs="*")
    ap.add_argument("--tag", default="d1")
    a = ap.parse_args()
    if a.mode == "download":
        with twitch_turn():
            download(a.label, a.tag)
    elif a.mode == "stats":
        stats(a.label, a.tag)
    else:
        compare(a.label, *a.tags)
