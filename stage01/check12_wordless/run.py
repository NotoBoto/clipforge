"""Check 12: moments without words. Candidates by loudness bursts (ffmpeg) and by chat bursts
(chat of check 3). Results stay in the data folder; nicknames and chat text are never written out.

  python run.py loudness К1-З3      per-second loudness of the recording -> candidates_loudness.json
  python run.py chat     К1-З3      chat messages per second             -> candidates_chat.json
  python run.py overlap  К1-З3      how many candidates the two methods share
  python run.py selftest            asserts on the burst picking, no data needed
"""
import argparse
import json
import re
import subprocess
import sys
from pathlib import Path
from statistics import median

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from common.paths import DATA  # noqa: E402

OUT = DATA / "check12"
STAMP = re.compile(r"^\[(\d+):(\d\d):(\d\d)\]")
RMS = re.compile(r"RMS_level=(\S+)")
MUTED_DB = -80.0  # a muted block is digital silence; a quiet scene of a stream stays far above this
TOP = 30          # candidates kept per method per recording (the blind viewing takes up to 10 of them)
GAP = 90          # seconds between two candidates of one method
CLIP = (20, 10)   # candidate window: seconds before and after the burst
# shortcut: chat lag is assumed, not measured; measure it on user-rated moments before the product uses it
CHAT_LAG = 10
METHODS = {  # smoothing window and background window (seconds each side of the second)
    "loudness": {"smooth": 3, "background": 300},
    "chat": {"smooth": 20, "background": 600},
}


def hms(t: int) -> str:
    return f"{t // 3600}:{t % 3600 // 60:02d}:{t % 60:02d}"


def recording(label: str) -> Path:
    return DATA / "check05" / label / f"{label}_full.mp4"


def loudness_series(label: str) -> list:
    """RMS level in dB for every second of the recording; None where the sound is muted."""
    cache = OUT / label / "loudness_1s.json"
    if cache.exists():
        return json.loads(cache.read_text())
    cmd = ["ffmpeg", "-v", "error", "-i", str(recording(label)), "-vn", "-af",
           "aresample=8000,aformat=channel_layouts=mono,asetnsamples=n=8000:p=0,"
           "astats=metadata=1:reset=1,ametadata=print:key=lavfi.astats.Overall.RMS_level:file=-",
           "-f", "null", "-"]
    out = subprocess.run(cmd, capture_output=True, text=True, check=True).stdout
    series = []
    for v in RMS.findall(out):
        db = float(v) if v not in ("-inf", "nan") else -200.0
        series.append(None if db < MUTED_DB else round(db, 1))
    if not series:
        sys.exit(f"{label}: ffmpeg returned no loudness values")
    cache.parent.mkdir(parents=True, exist_ok=True)
    cache.write_text(json.dumps(series))
    return series


def chat_series(label: str) -> list:
    """Messages per second of the recording; a line without a stamp continues the previous message."""
    path = DATA / "check03" / label / f"{label}_chat_d1.txt"
    stamps = []
    for line in path.read_text(encoding="utf-8").splitlines():
        m = STAMP.match(line)
        if m:
            stamps.append(int(m.group(1)) * 3600 + int(m.group(2)) * 60 + int(m.group(3)))
    series = [0] * (max(stamps) + 1)
    for t in stamps:
        series[t] += 1
    return series


def smooth_mean(series: list, w: int) -> list:
    """Mean of the last w seconds; None while any of them is muted."""
    out = []
    for i in range(len(series)):
        win = series[max(0, i - w + 1):i + 1]
        out.append(None if None in win else sum(win) / len(win))
    return out


def burst_scores(series: list, smooth: int, background: int, poisson: bool) -> list:
    """How far each second stands above its own surroundings (the local median), None where muted.
    loudness: dB above the background; chat (poisson): deviations of a count from the background rate."""
    s = smooth_mean(series, smooth)
    scores = []
    for i, v in enumerate(s):
        if v is None:
            scores.append(None)
            continue
        around = [x for x in s[max(0, i - background):i + background + 1] if x is not None]
        base = median(around)
        scores.append((v - base) / ((base + 1.0 / smooth) ** 0.5) if poisson else v - base)
    return scores


def peaks(scores: list, gap: int = GAP, top: int = TOP) -> list:
    """Highest positive scores first, no two closer than gap seconds; returned in time order."""
    order = sorted((i for i, v in enumerate(scores) if v is not None and v > 0),
                   key=lambda i: (-scores[i], i))
    kept = []
    for i in order:
        if all(abs(i - k) >= gap for k in kept):
            kept.append(i)
            if len(kept) == top:
                break
    return sorted(kept)


def candidates(label: str, method: str):
    p = METHODS[method]
    loud = loudness_series(label)
    series = loud if method == "loudness" else chat_series(label)
    scores = burst_scores(series, p["smooth"], p["background"], poisson=method == "chat")
    lag = CHAT_LAG if method == "chat" else 0
    rows = []
    for t in peaks(scores):
        start = max(0, t - lag - CLIP[0])
        row = {"t": t, "hms": hms(t), "start": start, "end": t - lag + CLIP[1], "score": round(scores[t], 2)}
        if method == "chat":  # there the loudness method is blind
            row["muted_sound"] = t < len(loud) and loud[t] is None
        rows.append(row)
    muted = sum(v is None for v in loud) / len(loud)
    result = {"label": label, "method": method, "params": {**p, "gap": GAP, "top": TOP, "clip": CLIP, "lag": lag},
              "seconds": len(series), "muted_share": round(muted, 4), "candidates": rows}
    target = OUT / label / f"candidates_{method}.json"
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(json.dumps(result, ensure_ascii=False, indent=1), encoding="utf-8")
    top = sorted(rows, key=lambda r: -r["score"])[:5]
    print(f"{label} {method}: {len(series)} s, muted sound {muted:.1%}, {len(rows)} candidates -> {target.name}")
    print("  strongest:", ", ".join(f"{r['hms']} ({r['score']})" for r in top))
    if method == "chat":
        print(f"  on muted sound: {sum(r['muted_sound'] for r in rows)} of {len(rows)}")


def overlap(label: str):
    a, b = (json.loads((OUT / label / f"candidates_{m}.json").read_text(encoding="utf-8"))["candidates"]
            for m in ("loudness", "chat"))
    shared = sum(any(x["start"] < y["end"] and y["start"] < x["end"] for y in b) for x in a)
    print(f"{label}: loudness {len(a)}, chat {len(b)}, loudness candidates overlapping a chat one: {shared}")


def selftest():
    flat = [-30.0] * 1000
    flat[400:403] = [-10.0] * 3   # a burst
    flat[420:423] = [-12.0] * 3   # a weaker one inside the gap: dropped
    flat[700:703] = [-15.0] * 3
    flat[800:810] = [None] * 10   # muted block: never a candidate, never poisons the background
    sc = burst_scores(flat, 3, 300, poisson=False)
    assert peaks(sc, gap=90, top=5) == [402, 702], peaks(sc, gap=90, top=5)
    assert sc[805] is None and sc[402] == 20.0
    assert peaks(sc, gap=10, top=1) == [402]
    loud_scene = [-30.0] * 300 + [-10.0] * 700  # a steady loud scene is background, not a burst
    assert peaks(burst_scores(loud_scene, 3, 100, poisson=False), gap=90, top=5) == []
    chat = [0] * 2000
    for t in range(1000, 1020):
        chat[t] = 3
    got = peaks(burst_scores(chat, 20, 600, poisson=True), gap=90, top=3)
    assert got == [1019], got
    assert hms(3725) == "1:02:05"
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("mode", choices=["loudness", "chat", "overlap", "selftest"])
    ap.add_argument("label", nargs="?")
    a = ap.parse_args()
    if a.mode == "selftest":
        selftest()
    elif not a.label:
        ap.error("label is required")
    elif a.mode == "overlap":
        overlap(a.label)
    else:
        candidates(a.label, a.mode)
