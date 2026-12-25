"""Check 7, steps 7.2 and 7.6: the selection against the clips of viewers, and the reference set. Saved files only:
no model, no network; the ratings and the runs are read, never written.

  python viewer_clips.py selftest   no data needed
  python viewer_clips.py data       how many clips and places of viewers there are; nothing about matches
  python viewer_clips.py chance     how often the bar of question "a" is passed, by the real difference; does not look at matches
  python viewer_clips.py count      questions a, b, c -> result.json
  python viewer_clips.py save       the reference set and the most viewed places the selection has missed

The rules, the bar and the reasons: docs/stage01/07_viewer_clips.md.
"""
import argparse
import hashlib
import json
import math
import random
import re
import tempfile
from collections import Counter
from pathlib import Path
from statistics import mean
from unittest import mock

import chat_text as ct
import clip_end as ce
import end_check as ec
import run as r
import tune
from common.paths import labels
from common.swipe import write_json
from end_signals import wl  # check12_wordless/run.py

DATA7 = r.DATA / "check07"
OUT = DATA7 / "viewer_clips_2512"
RECS = [f"К1-З{n}" for n in range(1, 6)]
FOUR = RECS[:4]
SEEN = {"К1-З5": 10800}  # the selection has read only the first three hours of it
SHEETS = [DATA7 / d for d in ("", "trial_2312_marked", "chat_2412", "fresh_2412", "merged_2412", "voices_sheet_2412", "end_check_2412")]  # in the order of rating
QWEN = "qwen3.5-9b"
# name -> the file of a recording; the recordings it exists for
LISTS = {**{f"A {m}": (f"{{}}/A__{m}.json", FOUR) for m in ("gemma4-12b", QWEN, "t-lite-2.1")},
         "A2d": (f"trial_2312_marked/{{}}/A2d__{QWEN}.json", FOUR), "B2d": (f"{{dir}}/{{}}/B2d__{QWEN}.json", RECS),
         "B2d joined": (f"voices_sheet_2412/{{}}/B2d__{QWEN}.json", ["К1-З3", "К1-З5"]),
         "B2d joined, voices": (f"voices_sheet_2412/{{}}/B2dv__{QWEN}.json", ["К1-З3", "К1-З5"])}
SIMPLE = ("chat", "loudness")
# the rules, set before the count (a proposal of the author, not words of the user)
HEART = 30       # the last seconds of a viewer's clip: people press the button after the moment
RULES = {"main": (HEART, None), "last 15 s": (15, None), "any second": (10 ** 6, 1)}  # the part of the clip; the overlap, None: half of the shorter
VIEWS = 10       # a "noticed" place: two clips of viewers or this many views
MIN_DIFF = 0.15  # question "a": good clips over bad ones, both over chance
DRAWS = 4000


# ── counting: pure functions, covered by selftest ────────────────────────────

def heart(c: dict, last: float = HEART) -> tuple[float, float]:
    return max(c["s"], c["e"] - last), c["e"]


def starts(length: float, part: tuple[float, float], need: float | None) -> tuple[float, float]:
    """The first and the last start of a piece of this length that matches the part."""
    k = min(length, part[1] - part[0]) / 2 if need is None else need
    return part[0] + k - length, part[1] - k


def places(clips: list[dict]) -> list[dict]:
    """Clips of viewers -> events: the most viewed clip and those that match it. Not a chain: neighbours of neighbours stay apart."""
    out = []
    for c in sorted(clips, key=lambda c: (-c["views"], c["s"])):
        s, e = heart(c)
        for x in out:
            lo, hi = starts(e - s, heart(x), None)
            if lo <= s <= hi:
                x["clips"] += 1
                x["views"] += c["views"]
                break
        else:
            out.append({**c, "clips": 1})
    return out


def noticed(e: dict) -> bool:
    return e["clips"] > 1 or e["views"] >= VIEWS


def masks(events: list[dict], total: int, length: int, rule: str = "main") -> list[int]:
    """For every second a piece may start at: the events it matches, as bits."""
    last, need = RULES[rule]
    out = [0] * max(1, total - length + 1)
    for n, e in enumerate(events):
        lo, hi = starts(length, heart(e, last), need)
        for s in range(max(0, math.ceil(lo)), min(len(out) - 1, math.floor(hi)) + 1):
            out[s] |= 1 << n
    return out


class Field:
    """A recording: its events and where a random piece may lie (its middle in a window with speech)."""
    def __init__(self, events: list[dict], total: int, speech: list[tuple[float, float]], rule: str = "main"):
        self.events, self.total, self.rule, self.cache = events, total, rule, {}
        self.spoken = {t for s, e in speech for t in range(int(s), int(e))}

    def at(self, length: int) -> tuple[list[int], list[int]]:
        if length not in self.cache:
            m = masks(self.events, self.total, length, self.rule)
            self.cache[length] = m, [s for s in range(len(m)) if s + length // 2 in self.spoken]
        return self.cache[length]

    def found(self, c: dict) -> int:
        m = self.at(round(c["e"] - c["s"]))[0]
        return m[min(max(0, round(c["s"])), len(m) - 1)]

    def chance(self, c: dict) -> float:
        m, free = self.at(round(c["e"] - c["s"]))
        return sum(m[s] > 0 for s in free) / len(free)

    def over(self, c: dict) -> float:
        """1 for a match, 0 for none, less what a random piece of the same length gets."""
        return (self.found(c) > 0) - self.chance(c)

    def random_list(self, lengths: list[int], rng) -> int:
        """Events found by random pieces that do not overlap, like the clips of a list."""
        taken, got = [], 0
        for n in sorted(lengths, reverse=True):
            m, free = self.at(n)
            for _ in range(1000):
                s = rng.choice(free)
                if all(s + n <= a or s >= b for a, b in taken):
                    break
            else:
                raise ValueError("no room for a random list")
            taken.append((s, s + n))
            got |= m[s]
        return got.bit_count()


def difference(rows: list[dict], n: int = DRAWS) -> dict:
    """Rows with rec, s, e, yes, over -> the mean "over" of yes less that of no inside the recordings (weights: the pairs),
    and its 95 % interval over moments."""
    at, recs = [], {}
    for k, m in enumerate(ce.moments(rows)):
        at += [(k, c) for c in m]
        recs.setdefault(m[0]["rec"], []).append(k)

    def value(w) -> float | None:
        top = pairs = 0
        for rec in recs:
            mine = [(w[k], c) for k, c in at if c["rec"] == rec]
            ny, nn = (sum(x for x, c in mine if c["yes"] is y) for y in (True, False))
            y, no = (sum(x * c["over"] for x, c in mine if c["yes"] is yes) for yes in (True, False))
            top, pairs = top + nn * y - ny * no, pairs + ny * nn
        return top / pairs if pairs else None
    got = [v for w in ct.draws(list(recs.values()), n) if (v := value(w)) is not None]
    return {"diff": value(Counter({k: 1 for k, _ in at})), "interval": tune.quantiles(got)}


def bar(d: dict) -> str:
    if d["interval"][0] > 0 and d["diff"] >= MIN_DIFF:
        return "fits"
    return "does not fit" if d["interval"][1] < MIN_DIFF else "not known"


def answer(a: dict, b2d_less_a2d: float) -> str:
    """The bar of "a"; the user has put B2d above A2d, a yardstick that says the opposite does not fit without question."""
    got = bar(a)
    return "not known" if got == "fits" and b2d_less_a2d < 0 else got


def best(clips: list[dict], n: int | None = 10) -> list[dict]:
    return sorted(clips, key=lambda c: -c["score"])[:n]


def alike(simple: list[dict], pattern: list[dict]) -> list[dict]:
    """Places of a simple method with the lengths of the clips they are compared with; the end stays, the start moves."""
    return [{**c, "s": max(0, c["e"] - (p["e"] - p["s"]))} for c, p in zip(simple, pattern)]


def against_chance(fields: dict, lists: dict, n: int = DRAWS) -> dict:
    """Recording -> clips: events found, and what random lists of the same lengths find (mean, 95 %, how often as many)."""
    rng, by, drawn = random.Random(1), {}, [0] * n
    for rec, clips in lists.items():
        f, bits = fields[rec], 0
        for c in clips:
            bits |= f.found(c)
        mine = [f.random_list([round(c["e"] - c["s"]) for c in clips], rng) for _ in range(n)]
        drawn = [a + b for a, b in zip(drawn, mine)]
        by[rec] = {"clips": len(clips), "matched": sum(f.found(c) > 0 for c in clips), "found": bits.bit_count(), "of": len(f.events), "random": mean(mine)}
    found = sum(x["found"] for x in by.values())
    return {**{k: sum(x[k] for x in by.values()) for k in ("clips", "matched", "found", "of", "random")}, "random_95": tune.quantiles(drawn),
            "p": (sum(x >= found for x in drawn) + 1) / (n + 1), "recordings": by}


# ── the data ─────────────────────────────────────────────────────────────────

def load(path: Path):
    return json.loads(path.read_text(encoding="utf-8"))


def key(c: dict) -> tuple:
    return c["rec"], c["s"], c["e"]


def rated(sheets=None) -> list[dict]:
    """Every clip the user has rated once, by its borders, with the last answer; other answers of former sheets are in "earlier"."""
    by = {}
    for d in sheets or SHEETS:
        marks = load(d / "ratings.json")
        for c in load(d / "sheet.json"):
            if "ok" in (m := marks.get(c["id"], {})):
                old = by.pop(key(c), {"how": [], "sheets": 0, "changed": False, "earlier": []})
                how = old["how"] + [h for x in c["sources"] if (h := f"{x['run']} {x['model']}") not in old["how"]]
                said = {"good": m["ok"], "sheet": d.name, **{k: m[k] for k in ("bounds", "tags", "captions", "why") if k in m},
                        "captions_shown": {str(n): x["caption"] for n, x in enumerate(c["sources"])}}
                was = {k: old[k] for k in ("good", "sheet", "bounds", "tags", "captions", "why", "captions_shown") if k in old}
                differs = was and {**was, "sheet": ""} != {**said, "sheet": ""}  # a copy of a mark in another sheet is not an answer
                by[key(c)] = {"rec": c["rec"], "s": c["s"], "e": c["e"], "kind": "moment", "how": how, **said,
                              "sheets": old["sheets"] + 1, "changed": old["changed"] or m["ok"] != old.get("good", m["ok"]),
                              "earlier": old["earlier"] + ([was] if differs else [])}
    return list(by.values())


def wordless() -> list[dict]:
    out = []
    for rec in FOUR:
        marks = {x[0]: x for x in wl.sheet_rows(r.DATA / "check12" / "blind" / rec / "sheet.csv")}
        for c in load(r.DATA / "check12" / "blind" / f"key_{rec}.json"):
            row = marks[c["clip"]]
            out.append({"rec": rec, "s": c["start"], "e": c["end"], "good": {"1": True, "0": False}[row[1].strip()], "kind": "wordless",
                        "how": c["methods"], "sheet": "check12", "sheets": 1, "changed": False, "note": row[2] if len(row) > 2 else ""})
    return out


def viewers() -> dict:
    """Recording -> its length and the clips of viewers in it, as seconds of the recording."""
    data, names, out = load(r.DATA / "check04" / "К1.json"), labels(), {}
    for rec in RECS:
        vid = re.search(r"(\d{6,})", names[rec]).group(1)
        total = min(int(next(v for v in data["videos"] if v["id"] == vid)["length"]), SEEN.get(rec, 10 ** 9))
        mine = [{"rec": rec, "s": c["offset"], "e": c["offset"] + c["length"], "views": c["views"]}
                for c in data["clips"] if c["video"] == vid and c["offset"] is not None]
        out[rec] = {"total": total, "all": len(mine), "clips": [c for c in mine if c["e"] <= total]}
    return out


def run_file(name: str, rec: str) -> Path:
    return DATA7 / LISTS[name][0].format(rec, dir=ec.RUNS[rec])


def chosen(name: str, n: int | None = 10) -> dict:
    return {rec: [{**c, "rec": rec} for c in best(load(run_file(name, rec))["clips"], n)] for rec in LISTS[name][1]}


def simple(method: str, pattern: dict) -> dict:
    out = {}
    for rec in FOUR:
        got = [{"rec": rec, "s": c["start"], "e": c["end"], "score": c["score"]} for c in load(r.DATA / "check12" / rec / f"candidates_{method}.json")["candidates"]]
        out[rec] = alike(best(got, len(pattern[rec])), pattern[rec])
    return out


def fields(rule: str = "main", only=lambda e: True) -> dict:
    out = {}
    for rec, v in viewers().items():
        speech = [(w["s"], w["e"]) for w in load(run_file("B2d", rec))["windows"]]
        out[rec] = Field([e for e in places(v["clips"]) if only(e)], v["total"], speech, rule)
    return out


def rows(clips: list[dict], fs: dict) -> list[dict]:
    return [{**c, "yes": c["good"], "over": fs[c["rec"]].over(c), "hit": fs[c["rec"]].found(c) > 0, "luck": fs[c["rec"]].chance(c)} for c in clips]


# ── steps ────────────────────────────────────────────────────────────────────

def data(_a) -> None:
    marks = rated()
    for rec, v in viewers().items():
        ev, mine = places(v["clips"]), [c for c in marks if c["rec"] == rec]
        print(f"{rec}: {v['total'] / 3600:.2f} h, clips {v['all']}, used {len(v['clips'])}, events {len(ev)}, noticed {sum(map(noticed, ev))}; "
              f"rated {len(mine)}, good {sum(c['good'] for c in mine)}, moments {len(ce.moments(mine))}")
    print(f"rated {len(marks)}, good {sum(c['good'] for c in marks)}, in several sheets {sum(c['sheets'] > 1 for c in marks)}, changed {sum(c['changed'] for c in marks)}")


def chance(_a, n: int = 300) -> None:
    """The real clips, their chance to match by luck and their moments; the matches are drawn. Clips of one moment are drawn alike."""
    fs, clips, rng = fields(), rated(), random.Random(2)
    luck = {key(c): fs[c["rec"]].chance(c) for c in clips}
    for real in (0, 0.1, 0.15, 0.2, 0.25, 0.3):
        got = Counter()
        for _ in range(n):
            drawn = []
            for m in ce.moments(clips):
                u = rng.random()
                drawn += [{**c, "yes": c["good"], "over": (u < luck[key(c)] + real * c["good"]) - luck[key(c)]} for c in m]
            got[bar(difference(drawn, 400))] += 1
        print(f"real difference {real}:", {k: round(v / n, 2) for k, v in sorted(got.items())}, flush=True)


def question_a(fs: dict) -> dict:
    out = {}
    for name, clips in (("moments", rated()), ("wordless", wordless())):
        rs = rows(clips, fs)
        side = lambda xs: {"clips": len(xs), "matched": sum(x["hit"] for x in xs), "by luck": sum(x["luck"] for x in xs)}  # noqa: E731
        d = difference(rs)
        out[name] = {**d, "good": side([x for x in rs if x["yes"]]), "bad": side([x for x in rs if not x["yes"]]),
                     "recordings": {rec: {k: side([x for x in rs if x["rec"] == rec and x["yes"] is y]) for k, y in (("good", True), ("bad", False))}
                                    for rec in RECS if any(x["rec"] == rec for x in rs)}}
    return out


def versus(fs: dict, one: dict, two: dict) -> dict:
    """The clips of two lists on the recordings both have."""
    return difference([{**c, "yes": yes, "over": fs[rec].over(c)} for yes, l in ((True, one), (False, two)) for rec in one if rec in two for c in l[rec]])


def question_c(fs: dict) -> dict:
    """Lists of ten with an answer of the user about every clip: his count beside that of the viewers; do they agree about pairs."""
    marks = {key(c): c["good"] for c in rated()}
    out, agree = {}, Counter()
    for rec in RECS:
        mine = {}
        for name in LISTS:
            if rec in LISTS[name][1] and all(key(c) in marks for c in chosen(name)[rec]):
                cs = chosen(name)[rec]
                mine[name] = {"clips": len(cs), "good": sum(marks[key(c)] for c in cs), "over": sum(fs[rec].over(c) for c in cs)}
        out[rec] = mine
        xs = list(mine.values())
        for i, a in enumerate(xs):
            for b in xs[:i]:
                user, their = (a["good"] / a["clips"] - b["good"] / b["clips"]), (a["over"] / a["clips"] - b["over"] / b["clips"])
                agree["user sees none" if not user else "same" if user * their > 0 else "opposite"] += 1
    return {"lists": out, "pairs of lists": dict(agree)}


def answers(fs: dict, wide: bool = True) -> dict:
    tops = {name: chosen(name) for name in LISTS}
    plain = {f"{m}, {w}": simple(m, {rec: chosen("B2d", n)[rec] for rec in FOUR}) for m in SIMPLE for w, n in (("ten", 10), ("wide", None))}
    b4 = {n: {rec: chosen("B2d", n)[rec] for rec in FOUR} for n in (10, None)}
    lists = {**tops, "B2d, four recordings": b4[10], "chat": plain["chat, ten"], "loudness": plain["loudness, ten"]}
    out = {"a": question_a(fs), "b": {k: against_chance(fs, v) for k, v in lists.items()},
           "less the simple ones": {m: versus(fs, b4[10], plain[f"{m}, ten"]) for m in SIMPLE},
           "c": {**question_c(fs), "B2d less A2d": versus(fs, tops["B2d"], tops["A2d"]),
                 **{f"A: {a} less {b}": versus(fs, tops[f"A {a}"], tops[f"A {b}"]) for a, b in ((QWEN, "gemma4-12b"), (QWEN, "t-lite-2.1"), ("gemma4-12b", "t-lite-2.1"))}}}
    if wide:
        more = {**{f"{k}, wide": chosen(k, None) for k in ("A2d", "B2d")}, "B2d, wide, four recordings": b4[None], **{f"{m}, wide": plain[f"{m}, wide"] for m in SIMPLE}}
        out["b"] |= {k: against_chance(fs, v) for k, v in more.items()}
        out["less the simple ones"] |= {f"{m}, wide": versus(fs, b4[None], plain[f"{m}, wide"]) for m in SIMPLE}
    return out


def sums() -> dict:
    files = [r.DATA / "check04" / "К1.json", *(d / f for d in SHEETS for f in ("sheet.json", "ratings.json")), *(run_file(k, rec) for k in LISTS for rec in LISTS[k][1]),
             *(r.DATA / "check12" / "blind" / rec / "sheet.csv" for rec in FOUR), *(r.DATA / "check12" / rec / f"candidates_{m}.json" for rec in FOUR for m in SIMPLE)]
    return {str(f.relative_to(r.DATA)): hashlib.sha256(f.read_bytes()).hexdigest() for f in files}


def short(x):
    if isinstance(x, dict):
        return {k: short(v) for k, v in x.items()}
    return [short(v) for v in x] if isinstance(x, list) else round(x, 3) if isinstance(x, float) else x


def count(_a) -> None:
    result = answers(fields())
    result = {"answer a": answer(result["a"]["moments"], result["c"]["B2d less A2d"]["diff"]), **result, "beside the bar": {
        "noticed places only": answers(fields(only=noticed)), **{k: answers(fields(k), wide=False) for k in RULES if k != "main"}}, "files": sums()}
    OUT.mkdir(parents=True, exist_ok=True)
    write_json(OUT / "result.json", short(result))
    print(json.dumps(short({k: v for k, v in result.items() if k != "files"}), ensure_ascii=False, indent=1))


def hms(t: float) -> str:
    return f"{int(t) // 3600}:{int(t) // 60 % 60:02}:{int(t) % 60:02}"


def missed(events: list[dict], clips: list[dict]) -> list[dict]:
    """Events no clip shares a second with, the most viewed first."""
    return sorted((e for e in events if all(c["e"] <= e["s"] or c["s"] >= e["e"] for c in clips)), key=lambda e: -e["views"])


def save(_a) -> None:
    views, events, gone = viewers(), [], []
    every = {rec: [c for k in LISTS if k != "B2d" and rec in LISTS[k][1] for c in chosen(k, None)[rec]] for rec in RECS}
    for rec, v in views.items():
        ev = [{**e, "noticed": noticed(e)} for e in places(v["clips"])]
        events += sorted(ev, key=lambda e: e["s"])
        got = load(run_file("B2d", rec))
        for e in missed(ev, got["clips"]):
            near = [w["score"] for w in got["windows"] if w["s"] < e["e"] and w["e"] > e["s"]]
            gone.append({**e, "from": hms(e["s"]), "to": hms(e["e"]), "window score": max(near, default=None), "speech": bool(near),
                         "in another run": not missed([e], every[rec])})
    gone.sort(key=lambda e: -e["views"])
    before = sums()
    OUT.mkdir(parents=True, exist_ok=True)
    write_json(OUT / "reference.json", {"recordings": {rec: {"seconds": v["total"]} for rec, v in views.items()}, "clips": rated() + wordless(), "events": events})
    write_json(OUT / "missed.json", gone)
    lines = ["# Места зрителей, которые отбор B2d пропустил", "", "Нет ни одной общей секунды ни с одним клипом широкого списка. По убыванию просмотров, первые 20; все — missed.json.", "",
             "| № | Запись | С | До | Просмотров | Клипов зрителей | Балл окна у модели (0–100) | Есть в других прогонах |", "|---|---|---|---|---|---|---|---|"]
    lines += [f"| {n} | {e['rec']} | {e['from']} | {e['to']} | {e['views']} | {e['clips']} | {'нет речи' if not e['speech'] else e['window score']} | {'да' if e['in another run'] else 'нет'} |"
              for n, e in enumerate(gone[:20], 1)]
    (OUT / "missed.md").write_text("\n".join(lines) + "\n", encoding="utf-8")
    if sums() != before:
        raise SystemExit("a source file has changed")
    print(f"clips {len(rated())} + {len(wordless())}, events {len(events)}, missed {len(gone)}, of them noticed {sum(e['noticed'] for e in gone)}, "
          f"no speech {sum(not e['speech'] for e in gone)} -> {OUT}")


# ── selftest ─────────────────────────────────────────────────────────────────

def selftest(_a) -> None:
    clip = lambda s, e, views=1, **k: {"rec": "x", "s": s, "e": e, "views": views, **k}  # noqa: E731
    assert heart(clip(0, 60)) == (30, 60) and heart(clip(0, 10)) == (0, 10)
    ev = places([clip(100, 160, 5), clip(110, 170, 1), clip(115, 175, 1), clip(300, 330, 3), clip(140, 200, 2)])
    assert [(e["s"], e["clips"], e["views"]) for e in ev] == [(100, 3, 7), (300, 1, 3), (140, 1, 2)]  # 140 matches 115, not the first: no chain
    assert len(places([clip(100, 160, 5), clip(116, 176)])) == 2  # 14 seconds of 30 in common: two places
    e = [clip(100, 160, 1, clips=1)]  # its last half a minute: 130-160
    f = Field(e, 1000, [(0, 1000)])
    for s, end, ok in ((85, 145, True), (84, 144, False), (145, 205, True), (146, 206, False), (100, 130, False), (135, 145, True), (125, 135, True), (124, 134, False)):
        assert bool(f.found(clip(s, end))) is ok, (s, end)
    assert Field(e, 1000, [], "any second").found(clip(41, 101)) and not Field(e, 1000, [], "any second").found(clip(40, 100))
    assert not Field(e, 1000, [], "last 15 s").found(clip(90, 150)) and Field(e, 1000, [], "last 15 s").found(clip(93, 153))
    assert abs(f.chance(clip(0, 60)) - 61 / 941) < 0.001  # starts 85..145; the middle must be in speech
    assert Field(e, 1000, [(500, 900)]).chance(clip(0, 60)) == 0 and abs(f.over(clip(85, 145)) - (1 - 61 / 941)) < 0.001
    many = {"x": Field([clip(s, s + 30, clips=1) for s in range(0, 10000, 500)], 10000, [(0, 10000)])}
    good = against_chance(many, {"x": [clip(s, s + 30) for s in range(0, 5000, 500)]}, 300)
    bad = against_chance(many, {"x": [clip(s, s + 30) for s in range(200, 5000, 500)]}, 300)
    assert good["found"] == 10 and good["p"] < 0.01 and bad["found"] == 0 and bad["p"] == 1 and 0.2 < bad["random"] < 1.2 and good["of"] == 20
    assert against_chance(many, {"x": [clip(0, 30), clip(5, 35)]}, 10)["found"] == 1  # one place found twice
    try:
        f.random_list([600, 600], random.Random(1))
        raise AssertionError("pieces of a random list overlap")
    except ValueError:
        pass
    assert not any(Field(e, 1000, [(500, 900)]).random_list([60], random.Random(n)) for n in range(300))  # only where there is speech
    assert versus({"x": f}, {"x": [clip(100, 160)]}, {"x": [clip(500, 560)]})["diff"] == 1
    row = lambda rec, s, yes, over: {"rec": rec, "s": s, "e": s + 30, "yes": yes, "over": over}  # noqa: E731
    clear = difference([row(rec, 100 * i, i % 2 == 0, float(i % 2 == 0)) for rec in "xy" for i in range(20)], 200)
    assert clear == {"diff": 1.0, "interval": [1.0, 1.0]} and bar(clear) == "fits"
    # one pair with a difference of 1 against nine pairs with none: the weights are the pairs
    assert abs(difference([row("x", 0, True, 1.0), row("x", 50, False, 0.0), *(row("y", 50 * i, i < 3, 0.5) for i in range(6))], 50)["diff"] - 0.1) < 1e-9
    noisy = [row("x", 100 * i, i % 2 == 0, float(i % 3 == 0)) for i in range(20)]
    lo, hi = difference(noisy, 300)["interval"]  # the same clips three times are the same moments: nothing new is known
    assert hi - lo > 0.3 and max(abs(a - b) for a, b in zip((lo, hi), difference(noisy * 3, 300)["interval"])) < 1e-9
    # recordings differ, the clips inside them do not: no difference
    assert abs(difference([row(rec, 100 * i, i < n, v) for rec, n, v in (("x", 9, 0.9), ("y", 1, 0.1)) for i in range(10)], 200)["diff"]) < 1e-9
    assert [bar({"diff": d, "interval": [lo, hi]}) for d, lo, hi in ((0.2, 0.01, 0.4), (0.2, -0.01, 0.4), (0.1, 0.01, 0.2), (0.0, -0.1, 0.14))] == ["fits", "not known", "not known", "does not fit"]
    fine = {"diff": 0.2, "interval": [0.01, 0.4]}
    assert (answer(fine, 0.1), answer(fine, -0.1), answer({"diff": 0, "interval": [-0.1, 0.1]}, -0.1)) == ("fits", "not known", "does not fit")
    assert alike([clip(70, 100)], [clip(0, 50)]) == [clip(50, 100)] and [c["score"] for c in best([{"score": x} for x in (1, 3, 2)], 2)] == [3, 2]
    assert [e["views"] for e in missed([clip(0, 10, 1), clip(20, 30, 5), clip(40, 50, 9)], [clip(45, 60)])] == [5, 1]
    assert noticed({"clips": 1, "views": 10}) and noticed({"clips": 2, "views": 2}) and not noticed({"clips": 1, "views": 9}) and hms(3725) == "1:02:05"
    with tempfile.TemporaryDirectory() as d:
        dirs = [Path(d) / "one", Path(d) / "two"]
        src = [{"run": "A", "model": "m", "caption": "к"}]
        for p, ok in zip(dirs, (True, False)):
            p.mkdir()
            write_json(p / "sheet.json", [{"id": "1", "rec": "x", "s": 1, "e": 2, "sources": src}, {"id": "2", "rec": "x", "s": 5, "e": 6, "sources": src}])
            write_json(p / "ratings.json", {"1": {"ok": ok, "tags": ["funny"]}, "2": {"bounds": ["ok"]}})
        (one,) = rated(dirs)  # the last answer; a clip without a verdict is not rated
        assert one["good"] is False and one["sheets"] == 2 and one["changed"] and one["how"] == ["A m"] and one["sheet"] == "two" and [x["good"] for x in one["earlier"]] == [True]
        assert rated([dirs[0], dirs[0]])[0]["earlier"] == []  # a copied mark
        # the whole way over a small recording: the files are read, the results land in one folder, the sources stay
        base = Path(d) / "data"
        run = {"windows": [{"s": 0, "e": 5000, "score": 50}], "clips": [{"s": 100 * i, "e": 100 * i + 40, "score": 90 - i} for i in range(12)]}
        with mock.patch.multiple(r, DATA=base), mock.patch.dict(globals(), DATA7=base / "check07", OUT=base / "out", SHEETS=[base / "check07" / "s"],
                                                               labels=lambda: {rec: f"v/{100000 + n}" for n, rec in enumerate(RECS)}):
            def put(path, x):
                path.parent.mkdir(parents=True, exist_ok=True)
                write_json(path, x)
            put(base / "check04" / "К1.json", {"videos": [{"id": str(100000 + n), "length": 12000 if n == 4 else 5000} for n in range(5)], "clips": [
                {"video": str(100000 + n), "offset": s, "length": 30, "views": s} for n in range(5) for s in (110, 210, 1010, 4000)] + [{"video": "100004", "offset": 11000, "length": 30, "views": 1}, {"video": "100000", "offset": None, "length": 30, "views": 1}]})
            for k in LISTS:
                for rec in LISTS[k][1]:
                    put(run_file(k, rec), run)
            put(base / "check07" / "s" / "sheet.json", [{"id": f"{rec}{i}", "rec": rec, "s": 100 * i, "e": 100 * i + 40, "sources": src} for rec in RECS for i in range(10)])
            put(base / "check07" / "s" / "ratings.json", {f"{rec}{i}": {"ok": i in (1, 2, 5)} for rec in RECS for i in range(10)})
            for rec in FOUR:
                for m in SIMPLE:
                    put(base / "check12" / rec / f"candidates_{m}.json", {"candidates": [{"start": 300 * i, "end": 300 * i + 30, "score": i} for i in range(1, 13)]})
                put(base / "check12" / "blind" / f"key_{rec}.json", [{"clip": f"0{i}.mp4", "start": 100 * i, "end": 100 * i + 20, "methods": ["chat"]} for i in (1, 7)])
                (base / "check12" / "blind" / rec).mkdir()
                (base / "check12" / "blind" / rec / "sheet.csv").write_text("clip;good;note\n01.mp4;1;\n07.mp4;0;boring | \n", encoding="utf-8-sig")
            before = sums()
            with mock.patch("builtins.print"), mock.patch.dict(globals(), DRAWS=50), mock.patch.object(difference, "__defaults__", (50,)), mock.patch.object(against_chance, "__defaults__", (50,)):
                data(None)
                count(None)
                save(None)
            got, ref, gone = (load(base / "out" / f"{x}.json") for x in ("result", "reference", "missed"))
            assert sums() == before == got["files"] and got["answer a"] == "fits" and got["b"]["B2d"]["found"] == 10 and got["b"]["B2d"]["of"] == 20
            assert got["b"]["B2d, wide"]["found"] == 15 and ref["recordings"]["К1-З5"] == {"seconds": 10800}  # the 11th clip; the end the selection has not read
            assert got["a"]["moments"]["good"] == {"clips": 15, "matched": 10, "by luck": got["a"]["moments"]["good"]["by luck"]} and got["a"]["moments"]["bad"]["matched"] == 0
            assert got["c"]["B2d less A2d"]["diff"] == 0 and got["b"]["chat"]["found"] == 0
            assert len(ref["clips"]) == 58 and len(ref["events"]) == 20 and [e["s"] for e in gone] == [4000] * 5 and gone[0]["from"] == "1:06:40"
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=(steps := {f.__name__: f for f in (selftest, data, chance, count, save)}))
    r.low_priority()
    steps[(args := ap.parse_args()).cmd](args)
