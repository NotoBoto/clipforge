"""Check 7, the end of a clip by sound, picture and chat: do four signals around the rated ends, joined into one
score with equal weights, tell a cut end from a right one. No language model, no video card, no network. A measurement
on rated clips; run.py does not call it.

  python end_signals.py selftest              no data needed
  python end_signals.py power                 the chance to pass the bar and how many new ends a confirmation needs
  python end_signals.py measure [--only REC]  short pieces around the ends through ffmpeg; prints nothing by groups;
                                              a rerun continues where it stopped
  python end_signals.py score                 the signals against the user's marks

Every signal is larger when the clip looks complete. The windows, the signs and the bar were set before the first count.
"""
import argparse
import importlib.util
import json
import math
import re
import subprocess
import sys
import time
import zlib
from itertools import groupby
from pathlib import Path
from statistics import NormalDist, mean, median, quantiles

import clip_end as ce
import run as r

_spec = importlib.util.spec_from_file_location("wordless", Path(__file__).resolve().parents[1] / "check12_wordless" / "run.py")
wl = importlib.util.module_from_spec(_spec)  # by path: its name is "run", as that of our own run.py
_spec.loader.exec_module(wl)

OUT = r.DATA / "check07" / "end_signals_2412"
JOURNAL = OUT / "signals.jsonl"
STOP = 20 * 60  # seconds of ffmpeg in all the runs together
# seconds, all counted from the end of the clip; set by meaning, before any count
AROUND, BLOCK = 15, 0.25  # sound is read this far on both sides, in blocks of this length
DROP = 5    # sound: the last seconds of the clip against as many after it
MUTED = 10  # so long a digital silence is a part muted by Twitch (60 s and more); a shorter one is a real pause
BREAK = 3   # a break: the seconds right after the end
CHAT = 15   # chat: messages about the last seconds of the clip against messages about as many after it
SCENE, FPS, LEAD = 4, 10, 1  # picture: seconds on each side, frames a second, seconds read before and not counted
SIGNALS = ("drop", "break", "chat", "scene")
SCORE = re.compile(r"pts_time:(\S+)\s+(?:lavfi\.\S+\s+)*?lavfi\.scd\.score=(\S+)")


def sound_cmd(rec: str, e: float) -> list[str]:
    return ["ffmpeg", "-v", "error", "-threads", "2", "-ss", f"{e - AROUND:.2f}", "-t", str(2 * AROUND), "-i", str(wl.recording(rec)),
            "-vn", "-af", f"aresample=8000,aformat=channel_layouts=mono,asetnsamples=n={int(8000 * BLOCK)}:p=0,"
            "astats=metadata=1:reset=1,ametadata=print:key=lavfi.astats.Overall.RMS_level:file=-", "-f", "null", "-"]


def picture_cmd(rec: str, e: float) -> list[str]:
    return ["ffmpeg", "-v", "error", "-threads", "2", "-ss", f"{e - SCENE - LEAD:.2f}", "-t", str(2 * SCENE + LEAD), "-i", str(wl.recording(rec)),
            "-an", "-filter_threads", "1", "-vf", f"fps={FPS},scale=320:-2,scdet=threshold=100,metadata=print:file=-", "-f", "null", "-"]


def read_sound(text: str) -> list[float]:
    """Block levels, dB; digital silence is MUTED_DB."""
    return [max(float(v), wl.MUTED_DB) if v not in ("-inf", "nan") else wl.MUTED_DB for v in wl.RMS.findall(text)]


def read_picture(text: str) -> list[list[float]]:
    """[seconds from the end, how sharply the picture changed (scdet, 0-100)] for every frame."""
    return [[round(float(t) - SCENE - LEAD, 2), float(v)] for t, v in SCORE.findall(text)]


# ── the signals ──────────────────────────────────────────────────────────────

def sound(db: list[float]) -> tuple[float | None, float | None]:
    """How much quieter it gets after the end, dB; the share of quiet blocks right after it. None: the piece is not
    whole or a part of it is muted by Twitch. Quiet: below the middle between the quiet and the loud blocks around."""
    n = round(AROUND / BLOCK)
    silent = max((len(list(g)) for k, g in groupby(db, key=lambda x: x <= wl.MUTED_DB) if k), default=0) * BLOCK
    if len(db) < 2 * n - 1 or silent >= MUTED:
        return None, None
    k, b, fifths = round(DROP / BLOCK), round(BREAK / BLOCK), quantiles(db, n=5)
    return (median(db[n - k:n]) - median(db[n:n + k]),
            sum(x < (fifths[0] + fifths[3]) / 2 for x in db[n:n + b]) / b)


def chat(series: list[int], e: float) -> float | None:
    """The log ratio of the messages about the last seconds of the clip to those about the seconds after it; the
    messages come CHAT_LAG later than what they are about (an assumption of check 12, not a measurement)."""
    m = round(e) + wl.CHAT_LAG
    if m - CHAT < 0 or m + CHAT > len(series):
        return None
    return math.log((sum(series[m - CHAT:m]) + 1) / (sum(series[m:m + CHAT]) + 1))


def scene(frames: list[list[float]]) -> float | None:
    """The sharpest change of the picture after the end minus the sharpest one before it."""
    before, after = ([v for t, v in frames if lo <= t < lo + SCENE] for lo in (-SCENE, 0))
    return max(after) - max(before) if min(len(before), len(after)) >= SCENE * FPS - 1 else None


def ranks(xs: list[float | None]) -> list[float | None]:
    """Values -> places from 0 to 1, equal values share a place; None stays None."""
    have = [x for x in xs if x is not None]
    return [None if x is None else (sum(y < x for y in have) + have.count(x) / 2) / len(have) for x in xs]


def joined(rows: list[dict], names=SIGNALS) -> list[float]:
    """The one score: the mean place over the signals an end has. The groups are not read."""
    places = [ranks([x[k] for x in rows]) for k in names]
    return [mean(p for p in ps if p is not None) for ps in zip(*places)]


# ── steps ────────────────────────────────────────────────────────────────────

def questions(only: str | None = None) -> dict:
    """Name of an end -> (recording, end); no groups."""
    return {ce.name(c, c["e"]): (c["rec"], c["e"]) for c in ce.main_ends() if only in (None, c["rec"])}


def journal(qs: dict) -> tuple[dict, list[str]]:
    """The measured ends and those still to measure; a journal made by other ffmpeg commands is refused."""
    rows = r.read_journal(JOURNAL)
    key = {i: zlib.crc32(repr((sound_cmd(*q), picture_cmd(*q))).encode()) for i, q in qs.items()}
    return {x["id"]: x for x in rows}, [(i, key[i]) for i in ce.cp.left(rows, key)]


def signals(row: dict, series: list[int], e: float) -> dict:
    drop, quiet = sound(row["db"])
    return {"drop": drop, "break": quiet, "chat": chat(series, e), "scene": scene(row["frames"])}


def measure(a) -> None:
    OUT.mkdir(parents=True, exist_ok=True)
    qs, sums, t0 = questions(a.only), ce.sheet_sums(), time.time()
    done, todo = journal(qs)
    spent = sum(x["sec"] for x in done.values())
    for i, key in todo:
        if spent > STOP:
            sys.exit(f"stopped: {spent:.0f} s of work with the video, the limit is {STOP}")
        t, texts = time.time(), [subprocess.run(cmd(*qs[i]), capture_output=True, text=True, check=True, timeout=120).stdout
                                 for cmd in (sound_cmd, picture_cmd)]
        sec = round(time.time() - t, 2)
        spent += sec
        with open(JOURNAL, "a", encoding="utf-8") as f:
            f.write(json.dumps({"id": i, "key": key, "db": read_sound(texts[0]), "frames": read_picture(texts[1]), "sec": sec},
                               ensure_ascii=False) + "\n")
    stats = {"when": time.strftime("%Y-%m-%d %H:%M:%S"), "only": a.only, "measured": len(todo), "sec": round(time.time() - t0, 1),
             "sheets_before": sums, "sheets_after": ce.sheet_sums()}
    with open(OUT / "runs.jsonl", "a", encoding="utf-8") as f:
        f.write(json.dumps(stats, ensure_ascii=False) + "\n")
    print(stats)
    done, _ = journal(qs)
    got = [signals(done[i], wl.chat_series(rec), e) for i, (rec, e) in qs.items()]
    for k in SIGNALS:
        have = sorted(x[k] for x in got if x[k] is not None)
        print(k, "missing", len(got) - len(have), "| least, middle, largest:", *(round(f(have), 2) for f in (min, median, max) if have))
    if stats["sheets_after"] != sums:
        sys.exit("the sheets or the ratings changed during the run")


def bar(rows: list[dict], n: int = 4000) -> dict:
    """The bar of step 1 of "clip_end.py" with a 95 % interval: there is one score, not two variants."""
    out = ce.step1(rows, intervals=False)
    out["interval"] = ce.interval(rows, n=n, level=0.95)
    out["passed"] = out["passed"] and out["interval"][0] > 0.5
    return out


def result(rows: list[dict]) -> dict:
    """Rows of "main_ends" with the signals -> all the numbers; only "main" is held against the bar."""
    main, more = joined(rows), joined(rows, (*SIGNALS, "next"))
    rows = [{**x, "score": m, "more": n} for x, m, n in zip(rows, main, more)]
    lim = ce.limits(rows)
    out = {"main": bar(rows), "signals": {}, "recordings": {}}
    for k in SIGNALS:
        ok, cut = ce.split([x for x in rows if x[k] is not None], k)
        out["signals"][k] = {"auc": round(ce.auc(ok, cut), 3), "ok": len(ok), "cut": len(cut)}
    with_next = ce.step1([{**x, "score": x["more"]} for x in rows], intervals=False)
    out["with next"] = {k: with_next[k] for k in ("auc", "called_cut")}
    for rec in sorted(lim):
        mine = [x for x in rows if x["rec"] == rec]
        ok, cut = ce.split(mine)
        out["recordings"][rec] = {"auc": round(ce.auc(ok, cut), 2) if ok and cut else None, "limit": round(lim[rec], 3),
                                  **{g: [sum(x["group"] == g and x["score"] < lim[rec] for x in mine), sum(x["group"] == g for x in mine)]
                                     for g in ("cut", "ok", "late")}}
    return out


def score(_a) -> None:
    rows = ce.main_ends()
    done, todo = journal(questions())
    if todo:
        sys.exit("the run is not finished: measure again")
    rows = [{**x, **signals(done[ce.name(x, x["e"])], wl.chat_series(x["rec"]), x["e"])} for x in rows]
    text = json.dumps(result(rows), ensure_ascii=False, indent=1)
    (OUT / "score.json").write_text(text, encoding="utf-8")
    print(text)


def needed(true: float, share: float, power: float = 0.8) -> int:
    """How many new independent ends, "share" of them cut, put the lower edge of a 95 % interval above 0.5 with this
    probability when the real AUC is "true" (the error of an AUC by Hanley and McNeil)."""
    def error(a: float, cut: float, ok: float) -> float:
        q1, q2 = a / (2 - a), 2 * a * a / (1 + a)
        return math.sqrt((a * (1 - a) + (cut - 1) * (q1 - a * a) + (ok - 1) * (q2 - a * a)) / (cut * ok))
    z, n = NormalDist().inv_cdf, 10
    while true - (z(0.975) + z(power)) * error(true, n * share, n * (1 - share)) < 0.5:
        n += 1
    return n


def power(_a) -> None:
    rows = ce.main_ends()
    print("the bar without its interval is passed by chance:", {t: ce.chance(rows, t) for t in (0.5, 0.6, 0.7, 0.75, 0.8, 0.85)})
    two = [x for x in rows if x["group"] != "late"]
    share, wide = sum(x["group"] == "cut" for x in two) / len(two), len(two) / len(ce.moments(two))
    clips = len(ce.rated(ce.ALL)) / len(two)
    print(f"cut {share:.2f} of the ends, {wide:.2f} ends a moment, {clips:.2f} rated clips an end")
    for t in (0.65, 0.7, 0.75, 0.8, 0.85):
        n = math.ceil(needed(t, share) * wide)
        print(f"real AUC {t}: {n} new ends, {round(n * share)} of them cut, about {round(n * clips)} rated clips")
    flat = [{**x, **dict.fromkeys(ce.SIMPLE, 0)} for x in rows]  # a rule without a model has no head start on new ends
    print("the bar without its interval and the simple ways, by times the present number of ends:",
          {t: {k: ce.chance(flat * k, t, 200) for k in (1, 2, 3, 4)} for t in (0.7, 0.75, 0.8)})


def selftest(_a) -> None:
    n = round(AROUND / BLOCK)
    loud, quiet = [-20.0], [-50.0]
    drop, still = sound(loud * n + quiet * n)
    assert drop == 30 and still == 1
    drop, still = sound(quiet * 40 + loud * (2 * n - 80) + quiet * 40)  # the speech goes on over the end
    assert drop == 0 and still == 0
    zero, m = [wl.MUTED_DB], round(MUTED / BLOCK)
    assert sound(loud * n + zero * m + quiet * (n - m)) == (None, None) == sound(loud * n)
    assert sound(loud * n + zero * (m - 1) + quiet * (n - m + 1)) == (60, 1)  # a real pause can be digital silence
    lag = wl.CHAT_LAG
    burst = [0] * 200
    burst[100 + lag - 5] = 20  # about the last seconds of a clip that ends at 100
    assert chat(burst, 100) > 0 > chat(burst, 90) and chat([1] * 200, 100) == 0
    assert chat(burst, 200 - lag) is None is chat(burst, 2)
    frames = lambda at: [[t / FPS, 30.0 if t == at else 1.0] for t in range(-(SCENE + LEAD) * FPS, SCENE * FPS)]  # noqa: E731
    assert scene(frames(5)) == 29 and scene(frames(-5)) == -29 and scene(frames(-SCENE * FPS - 5)) == 0 and scene(frames(0)[:-9]) is None
    assert ranks([3, None, 1, 3]) == [4 / 6, None, 1 / 6, 4 / 6]
    assert read_sound("x RMS_level=-inf\nRMS_level=-31.5\n") == [wl.MUTED_DB, -31.5]
    assert read_picture("frame:0 pts:0 pts_time:0\nlavfi.scd.mafd=1.0\nlavfi.scd.score=0.5\nframe:1 pts:1 pts_time:5.1\n"
                        "lavfi.scd.mafd=2.0\nlavfi.scd.score=1.5\n") == [[-5.0, 0.5], [0.1, 1.5]]
    rows = [{"rec": rec, "s": 100 * i, "e": 100 * i + 30, "group": "cut" if i < 3 else "ok", "gap": 0, "len": 30, "next": 0,
             "drop": i, "break": i, "chat": None if rec == "x" else i, "scene": i} for rec in "xyz" for i in range(12)]
    got = result(rows)
    assert got["main"]["passed"] and got["main"]["auc"] == 1 and got["signals"]["chat"] == {"auc": 1, "ok": 18, "cut": 6}, got
    assert joined(rows) == joined([{**x, "group": "ok"} for x in rows])
    back = [{**x, **{k: None if x[k] is None else -x[k] for k in SIGNALS}} for x in rows]
    assert result(back)["main"]["auc"] == 0 and not result(back)["main"]["passed"]  # the signs are fixed
    assert needed(0.8, 0.25) < needed(0.7, 0.25) < needed(0.6, 0.25)
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=(steps := {"selftest": selftest, "power": power, "measure": measure, "score": score}))
    ap.add_argument("--only", help="one recording: to try the commands before the run")
    args = ap.parse_args()
    r.low_priority()
    steps[args.cmd](args)
