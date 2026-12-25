"""Check 7, the end of a clip moved later to the nearest pause in speech: how many of the rated ends such a rule would
change at all. Counted before any clip is cut; no model, no video card, nothing is written. run.py does not call it.

  python end_extend.py selftest   no data needed
  python end_extend.py count      the rated ends by group: changed, or why not

The rule: from the end of the clip go on by words to the first pause of PAUSE seconds; the clip ends there. It stays as
it is if it ends at a pause already, if there is no pause within LIMIT, if it would get longer than r.MAX_LEN or run
into the next clip of the same run. PAUSE and LIMIT were set before the ends were looked at by group.
"""
import argparse
from collections import Counter
from statistics import median, quantiles

import check_pass as cp
import clip_end as ce
import end_check as ec
import end_signals as es
import run as r

PAUSE = cp.PAUSE     # 1 s, the pause that also ends a transcript line
LIMIT = r.JOIN_GAP   # 15 s: farther apart two clips are not joined, so it is another moment
WHAT = ("changed", "at a pause", "no pause", "too long", "next clip")


def to_pause(words: list[dict], e: float, pause: float = PAUSE) -> float:
    """The end of the last word before the first pause at or after e; the end of the recording is a pause too."""
    i = max(k for k, w in enumerate(words) if w["s"] < e - 0.02)
    while i + 1 < len(words) and words[i + 1]["s"] - words[i]["e"] < pause:
        i += 1
    return max(e, words[i]["e"])


def extend(c: dict, words: list[dict], after: float = float("inf"), pause: float = PAUSE, limit: float = LIMIT) -> tuple[float, str]:
    """The end by the rule and what happened, one of WHAT; "after" is the start of the next clip."""
    e = to_pause(words, c["e"], pause)
    if e - c["e"] < cp.MOVED:
        return c["e"], "at a pause"
    why = "no pause" if e - c["e"] > limit else "too long" if e - c["s"] > r.MAX_LEN else "next clip" if e > after else None
    return (c["e"], why) if why else (e, "changed")


def quiet_after(db: list[float], pause: float = PAUSE) -> float | None:
    """Seconds from the end to the first quiet stretch in the sound; "quiet" is that of "end_signals.sound"."""
    n, k, f = round(es.AROUND / es.BLOCK), round(pause / es.BLOCK), quantiles(db, n=5)
    low = [x < (f[0] + f[3]) / 2 for x in db[n:]]
    return next((i * es.BLOCK for i in range(len(low) - k + 1) if all(low[i:i + k])), None)


def under_words(words: list[dict], a: float, b: float) -> float:
    """The share of a stretch that the words of the transcript cover."""
    return sum(max(0, min(b, w["e"]) - max(a, w["s"])) for w in words) / (b - a)


def next_clip(c: dict, runs: list[list[dict]]) -> float:
    """The start of the next clip in the runs that have this clip."""
    has = lambda run: any(abs(x["s"] - c["s"]) < 0.02 and abs(x["e"] - c["e"]) < 0.02 for x in run)  # noqa: E731
    return min((x["s"] for run in runs if has(run) for x in run if x["s"] >= c["e"] - 0.02), default=float("inf"))


def count(_a) -> None:
    rows = ce.main_ends() + [c for c in ce.ends(ce.rated([ec.OUT])) if c["group"]]
    recs = {c["rec"] for c in rows}
    words = {rec: r.read_words(r.transcript(rec, None)) for rec in recs}
    runs = {rec: [ec.load(f)["clips"] for d in ce.ALL for f in sorted((d / rec).glob("*__*.json"))] for rec in recs}
    sound = {x["id"]: x["db"] for d in (es.OUT, ec.OUT) for x in r.read_journal(d / "signals.jsonl")}
    after = {ce.name(c, c["e"]): next_clip(c, runs[c["rec"]]) for c in rows}
    for g in ("cut", "ok", "late"):
        mine = [c for c in rows if c["group"] == g]
        got = [(c, *extend(c, words[c["rec"]], after[ce.name(c, c["e"])])) for c in mine]
        d = sorted(round(e - c["e"], 1) for c, e, w in got if w == "changed")
        n = Counter(w for *_, w in got)
        print(g, len(mine), {w: n[w] for w in WHAT}, "| seconds: median", round(median(d), 1), d)
        far = sorted(round(to_pause(words[c["rec"]], c["e"]) - c["e"]) for c, _, w in got if w == "no pause")
        print("   seconds to the pause where it is too far:", far)
        q = [quiet_after(sound[ce.name(c, c["e"])]) for c in mine]
        print("   by sound:", {"at a pause": sum(x is not None and x < cp.MOVED for x in q),
                               "changed": sum(x is not None and x >= cp.MOVED for x in q), "no pause": q.count(None)},
              "| of the changed, at least half of that quiet second is under words, so it is speech:",
              sum(x is not None and x >= cp.MOVED and under_words(words[c["rec"]], c["e"] + x, c["e"] + x + PAUSE) >= 0.5 for c, x in zip(mine, q)))
    print("for reference, chosen by nobody: changed cut / right with other numbers")
    for p in (0.5, 1, 1.5, 2):
        print(f"   pause {p}:", {lim: "/".join(str(sum(extend(c, words[c["rec"]], after[ce.name(c, c["e"])], p, lim)[1] == "changed"
                                 for c in rows if c["group"] == g)) for g in ("cut", "ok")) for lim in (10, 15, 20, 30, 45, 60)})


def selftest(_a) -> None:
    w = [{"s": s, "e": e} for s, e in ((0, 1), (1.2, 5), (5.1, 9), (9.5, 14), (15, 18), (18.1, 40), (42, 43))]
    c = lambda e, s=0: {"s": s, "e": e}  # noqa: E731
    assert extend(c(5), w) == (14, "changed")
    assert extend(c(14), w) == (14, "at a pause") and extend(c(13.7), w) == (13.7, "at a pause")  # less than half a second is not a shift
    assert extend(c(18), w) == (18, "no pause") and extend(c(18), w, limit=22) == (40, "changed")
    assert extend(c(5, 14 - r.MAX_LEN), w)[1] == "changed" and extend(c(5, 13.9 - r.MAX_LEN), w) == (5, "too long")
    assert extend(c(5), w, 14)[1] == "changed" and extend(c(5), w, 13.9) == (5, "next clip")
    assert extend(c(5), w, pause=0.5) == (9, "changed") and to_pause(w, 43) == 43
    runs = [[c(5), c(20, 8), c(30, 25)], [c(6), c(9, 6.5)]]
    assert next_clip(c(5), runs) == 8 and next_clip(c(30, 25), runs) == float("inf")
    n = round(es.AROUND / es.BLOCK)
    assert quiet_after([-20.0] * (n + 8) + [-50.0] * (n - 8)) == 2 and quiet_after([-50.0] * n + [-20.0] * n) is None
    assert under_words(w, 14, 16) == 0.5 and under_words(w, 40, 42) == 0
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=(steps := {f.__name__: f for f in (selftest, count)}))
    r.low_priority()
    steps[(args := ap.parse_args()).cmd](args)
