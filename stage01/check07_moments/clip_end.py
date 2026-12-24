"""Check 7, the end of a clip as a separate question: a local model sees the lines from the start of a clip to 90 s
past its end, is not told where the end is, and names the first line where the thought and the reaction to it are
complete. The code moves the end only later and only within MAX_LEN. A measurement on rated clips; run.py does not
call it.

  python clip_end.py selftest      no model needed
  python clip_end.py ends          the groups of rated ends, no model needed
  python clip_end.py run           Qwen3.5 9B under a guard; a rerun continues where it stopped
  python clip_end.py score         the answers against the user's marks

The ratings choose which clips to ask about and count the answers; nothing of them, nor the present end, is in a prompt.
"""
import argparse
import json
import subprocess
import sys
import time
import zlib
from pathlib import Path
from statistics import median

import check_pass as cp
import run as r

SHEETS = [r.DATA / "check07" / d for d in ("chat_2412", "fresh_2412", "merged_2412")]
OUT = r.DATA / "check07" / "end_2412"
JOURNAL = OUT / "end__qwen3.5-9b.calls.jsonl"
MODEL = "qwen3.5-9b"
AFTER = 90  # seconds shown past the present end
START_MIB, MAX_MIB, MAX_C = 4300, 11900, 83  # not started above the first; the server is stopped at the other two
MIN_CUT, MAX_OK = 8, 11  # the bar, set before the run: of 14 cut ends at least, of 47 right ones at most

SYSTEM = """Ты монтируешь короткие вертикальные клипы из записи стрима.
Тебе дают расшифровку отрывка. В начале каждой строки — её номер и [начало–конец] в секундах. Расшифровка сделана \
автоматически и может содержать ошибки, особенно в именах.
Клип начинается с первой строки. Реши, где он должен закончиться: найди первую строку, на которой завершены и мысль, \
история или шутка, с которой клип начался, и реакция на неё — ответ, итог, смех или вывод. Отрывок взят с запасом: \
в нём может быть и то, что к этой мысли уже не относится. Клип длится от 20 секунд до 3 минут.
Ответь только JSON: {"reason": "одно короткое предложение: что завершилось", "last": номер строки}""" + r.DONATION
SCHEMA = {"type": "object", "required": ["reason", "last"], "properties": {"reason": r._STR, "last": {"type": "integer"}}}


def show(segs: list[dict], clip: dict) -> tuple[str, list[dict]]:
    """The numbered lines from the start of a clip to AFTER seconds past its end, and the same lines as data."""
    lo, hi = clip["s"] - 0.02, clip["e"] + AFTER
    shown = [g for g in segs if lo <= g["s"] < hi]
    if not shown or abs(shown[0]["s"] - clip["s"]) > 0.02 or all(abs(g["e"] - clip["e"]) > 0.02 for g in shown):
        raise ValueError("the borders of the clip are not borders of transcript lines")
    return "\n".join(f"{n}. {t}" for n, t in enumerate(r.lines(shown, lo, hi, True).split("\n"), 1)), shown


def new_end(reply: str, clip: dict, shown: list[dict]) -> tuple[float, str]:
    """The end after the answer and what happened: "moved", or the old end with "kept" (the same or an earlier line),
    "too long" (past MAX_LEN: an end cut to fit would not be the end of the thought) or "bad" (no such line)."""
    n = (r.parse_json(reply) or {}).get("last")
    if type(n) is not int or not 1 <= n <= len(shown):
        return clip["e"], "bad"
    e = round(shown[n - 1]["e"], 2)
    if e - clip["e"] <= cp.MOVED:
        return clip["e"], "kept"
    return (clip["e"], "too long") if e - clip["s"] > r.MAX_LEN else (e, "moved")


def group(bounds: list) -> str | None:
    """The marks of all clips with one end -> its group; None: no answer, or the answers contradict each other."""
    kinds = {None if b is None else ("cut" if "end" in b else "") + ("late" if "end_late" in b else "") or "ok" for b in bounds}
    kind = kinds.pop()
    return None if kinds or kind == "cutlate" else kind


def rated() -> list[dict]:
    """Every rated clip: its borders and the user's answer."""
    out = []
    for d in SHEETS:
        marks = json.loads((d / "ratings.json").read_text(encoding="utf-8"))
        out += [{**{k: c[k] for k in ("id", "rec", "s", "e")}, "bounds": marks[c["id"]].get("bounds"), "good": marks[c["id"]]["ok"]}
                for c in json.loads((d / "sheet.json").read_text(encoding="utf-8")) if c["id"] in marks]
    return out


def ends(clips: list[dict]) -> list[dict]:
    """One clip per distinct end (the first in the order of the sheets), with its group; group None is out of the count."""
    by = {}
    for c in clips:
        by.setdefault((c["rec"], c["e"]), []).append(c)
    return [{**same[0], "group": group([c["bounds"] for c in same])} for same in by.values()]


def longer(clip: dict, clips: list[dict]) -> float | None:
    """The end of an accepted clip with right borders that covers this one and ends later; the nearest of them."""
    return min((c["e"] for c in clips if c["rec"] == clip["rec"] and c["good"] and c["bounds"] == ["ok"]
                and c["s"] <= clip["s"] + 0.02 and c["e"] > clip["e"] + cp.MOVED and c["s"] < clip["e"]), default=None)


def known_better(c: dict, clips: list[dict]) -> bool:
    """Marked "cut", and an accepted longer clip shows where the end could be."""
    return "end" in (c["bounds"] or []) and longer(c, clips) is not None


def count(rows: list[dict]) -> dict:
    """Rows with "group", "s", "e", "new", "what" -> numbers by group."""
    out = {}
    for g in ("cut", "ok", "late"):
        mine = [x for x in rows if x["group"] == g]
        d = sorted(round(x["new"] - x["e"], 1) for x in mine if x["what"] == "moved")
        out[g] = {"of": len(mine), **{w: sum(x["what"] == w for x in mine) for w in ("moved", "kept", "too long", "bad")},
                  "median": round(median(d), 1) if d else None, "shifts": d}
    return out


def passed(n: dict) -> bool:
    return n["cut"]["moved"] >= MIN_CUT and n["ok"]["moved"] <= MAX_OK


# ── steps ────────────────────────────────────────────────────────────────────

def questions() -> dict:
    """Clip id -> (clip, the lines as text, the lines as data): every end with a group and every "known better"."""
    every = rated()
    clips = [c for c in ends(every) if c["group"] or known_better(c, every)]
    segs = {rec: cp.load(rec) for rec in {c["rec"] for c in clips}}
    return {c["id"]: (c, *show(segs[c["rec"]], c)) for c in clips}


def show_ends(_a) -> None:
    clips, qs = rated(), questions()
    every = ends(clips)
    print(f"{len(clips)} rated clips, {len(every)} distinct ends, {sum(c['group'] is None for c in every)} left out")
    print({g: sum(c["group"] == g for c, *_ in qs.values()) for g in ("cut", "ok", "late")},
          "cut with an accepted longer clip:", [c["group"] for c, *_ in qs.values() if known_better(c, clips)],
          "| longest question, characters:", max(len(t) for _, t, _ in qs.values()))


def ask(_a) -> None:
    """The calls; started by "run", which watches the video card."""
    qs = questions()
    key = {i: zlib.crc32((SYSTEM + text).encode()) for i, (_, text, _) in qs.items()}
    todo = cp.left(r.read_journal(JOURNAL), key)
    if not todo:
        return print("done before, nothing to ask")
    r.OUT, r.PARALLEL = OUT, 1  # the server log goes to our folder; one slot: less memory
    server, _ = r.start_server(MODEL, 99)
    try:
        for i in todo:
            t = time.time()
            reply, use = r.ask(SYSTEM, qs[i][1], SCHEMA, 300)
            with open(JOURNAL, "a", encoding="utf-8") as f:
                f.write(json.dumps({"id": i, "key": key[i], "reply": reply, "in": use.get("prompt_tokens", 0),
                                    "sec": round(time.time() - t, 2)}, ensure_ascii=False) + "\n")
    finally:
        server.terminate()
        server.wait()
    print(len(todo), "asked")


def gpu() -> tuple[int, int]:
    """Video memory in use, MiB, and the temperature; a failure of nvidia-smi stops the run: no work without the guard."""
    out = subprocess.run(["nvidia-smi", "--query-gpu=memory.used,temperature.gpu", "--format=csv,noheader,nounits"],
                         capture_output=True, text=True, check=True).stdout
    mib, c = out.splitlines()[0].split(",")
    return int(mib), int(c)


def run(_a) -> None:
    OUT.mkdir(parents=True, exist_ok=True)
    (before, hot), t = gpu(), time.time()
    if before > START_MIB:
        sys.exit(f"not started: {before} MiB of video memory in use, the limit is {START_MIB}")
    peak, why = before, None
    p = subprocess.Popen([sys.executable, "-X", "utf8", __file__, "ask"])
    try:
        while p.poll() is None and not why:
            mib, c = gpu()
            peak, hot = max(peak, mib), max(hot, c)
            if mib >= MAX_MIB or c >= MAX_C:
                why = f"stopped: {mib} MiB, {c} C"
            time.sleep(0.2)
    finally:
        if p.poll() is None:  # with its child, the server; the journal is closed after every answer
            subprocess.run(["taskkill", "/F", "/T", "/PID", str(p.pid)], capture_output=True)
            p.wait()
        stats = {"sec": round(time.time() - t, 1), "gpu_base_mib": before, "gpu_peak_mib": peak, "max_c": hot,
                 "code": p.returncode, "stopped": why, "when": time.strftime("%Y-%m-%d %H:%M:%S")}
        with open(OUT / "runs.jsonl", "a", encoding="utf-8") as f:
            f.write(json.dumps(stats, ensure_ascii=False) + "\n")
        print(stats)
    if p.returncode:
        sys.exit(1)


def score(_a) -> None:
    replies = {x["id"]: x["reply"] for x in r.read_journal(JOURNAL)}
    clips, rows = rated(), []
    for i, (c, _, shown) in questions().items():
        if i not in replies:
            sys.exit("the run is not finished: run it again")
        e, what = new_end(replies[i], c, shown)
        rows.append({**c, "new": e, "what": what})
    total = count(rows)
    result = {"all": total, "passed": passed(total), "К1-З5": count([x for x in rows if x["rec"] == "К1-З5"]),
              "to_the_accepted_end": [{"group": x["group"], "needed": round(longer(x, clips) - x["e"], 1), "moved": round(x["new"] - x["e"], 1), "what": x["what"]}
                                      for x in rows if known_better(x, clips)]}
    (OUT / "score.json").write_text(json.dumps(result, ensure_ascii=False, indent=1), encoding="utf-8")
    print(json.dumps(result, ensure_ascii=False, indent=1))


def selftest(_a) -> None:
    segs = [{"s": t + 0.0, "e": t + 9.004, "text": f"строка {t}", "speaker": "donation" if t == 110 else None}
            for t in range(0, 600, 10)]
    clip = {"id": "a", "rec": "x", "s": 100.0, "e": 129.0}
    text, shown = show(segs, clip)
    rows = text.split("\n")
    assert rows[:2] == ["1. [100–109] строка 100", f"2. [110–119] {r.DONATION_LABEL}строка 110"], rows[:2]
    assert len(rows) == len(shown) == 12 and shown[-1]["s"] == 210 and "КОНЕЦ" not in text
    for bad in ({"e": 125.0}, {"s": 105.0}):
        try:
            show(segs, {**clip, **bad})
            raise AssertionError("a border inside a line must not pass")
        except ValueError:
            pass
    say = lambda n, c=clip, g=shown: new_end(json.dumps({"reason": "", "last": n}), c, g)  # noqa: E731
    assert say(5) == (149.0, "moved") and say(3) == say(1) == (129.0, "kept")  # only later
    assert say(0) == say(13) == say("5") == say(True) == say(None) == (129.0, "bad")
    assert new_end("не JSON", clip, shown) == new_end("{}", clip, shown) == (129.0, "bad")
    long = {**clip, "e": 269.0}
    _, more = show(segs, long)
    assert say(18, long, more) == (279.0, "moved") and say(19, long, more) == (269.0, "too long")  # 179 s and 189 s
    assert group([["end"]]) == group([["start", "end"], ["end"]]) == "cut" and group([["end_late"]]) == "late"
    assert group([["ok"], ["start"]]) == "ok" and group([["ok"], ["end"]]) is group([None]) is group([["ok"], None]) is None
    a = {**clip, "bounds": ["end"], "good": False}
    b = {**a, "id": "b", "s": 90.0, "e": 159.0, "bounds": ["ok"], "good": True}
    assert [c["group"] for c in ends([a, {**a, "id": "c", "s": 110.0}, b])] == ["cut", "ok"]
    assert longer(a, [a, b]) == 159.0 and longer(a, [a, {**b, "good": False}]) is longer(b, [a, b]) is None
    assert known_better(a, [a, b]) and not known_better({**a, "bounds": None}, [a, b])
    n = count([{**a, "group": "cut", "new": 149.0, "what": "moved"}, {**a, "group": "cut", "new": 129.0, "what": "bad"}])
    assert (n["cut"]["of"], n["cut"]["moved"], n["cut"]["bad"], n["cut"]["median"], n["ok"]["median"]) == (2, 1, 1, 20.0, None), n
    bar = lambda x, y: passed({"cut": {"moved": x}, "ok": {"moved": y}})  # noqa: E731
    assert bar(8, 11) and not bar(7, 11) and not bar(8, 12)
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=(steps := {"selftest": selftest, "ends": show_ends, "run": run, "ask": ask, "score": score}))
    args = ap.parse_args()
    r.low_priority()
    steps[args.cmd](args)
