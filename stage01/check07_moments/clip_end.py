"""Check 7, the end of a clip as a separate question: a local model sees the lines from the start of a clip to 90 s
past its end, is not told where the end is, and names the first line where the thought and the reaction to it are
complete. The code moves the end only later and only within MAX_LEN. A measurement on rated clips; run.py does not
call it.

  python clip_end.py selftest      no model needed
  python clip_end.py ends          the groups of rated ends, no model needed
  python clip_end.py run           Qwen3.5 9B under a guard; a rerun continues where it stopped
  python clip_end.py score         the answers against the user's marks

The second probe, "prob": no line number and no yes or no, but the probability that an episode is complete at a given
end, asked in the same words about every end. Step 1: do the rated ends differ by it. Step 2, only after step 1 has
passed its bar: the same question about the ends of the lines around.

  python clip_end.py dry                    counts, tokens, time, the simple ways without a model; no model needed
  python clip_end.py prob [--step 2]        under the same guard; a rerun continues where it stopped
  python clip_end.py prob-score [--step 2]  no model needed

The ratings choose which clips to ask about and count the answers; nothing of them, nor the present end, is in a prompt.
"""
import argparse
import hashlib
import json
import math
import random
import subprocess
import sys
import tempfile
import time
import zlib
from pathlib import Path
from statistics import NormalDist, median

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


def rated(sheets=SHEETS) -> list[dict]:
    """Every rated clip: its borders and the user's answer."""
    out = []
    for d in sheets:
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
    guard(OUT, "ask")


def guard(out: Path, *cmd: str, script: str = __file__, sheet_sums=lambda: sheet_sums(), max_sec: float = float("inf")) -> None:
    """A script (this one by default) with another command, under the watch over the video card."""
    out.mkdir(parents=True, exist_ok=True)
    sums = sheet_sums()
    (before, hot), t = gpu(), time.time()
    if before > START_MIB:
        sys.exit(f"not started: {before} MiB of video memory in use, the limit is {START_MIB}: {before - START_MIB} MiB too many")
    peak, why = before, None
    p = subprocess.Popen([sys.executable, "-X", "utf8", script, *cmd])
    try:
        while p.poll() is None and not why:
            mib, c = gpu()
            peak, hot = max(peak, mib), max(hot, c)
            if mib >= MAX_MIB or c >= MAX_C:
                why = f"stopped: {mib} MiB, {c} C"
            elif time.time() - t >= max_sec:  # whatever it is doing, a hung start of the server too
                why = f"stopped: the {max_sec:.0f} s are over"
            time.sleep(0.2)
    finally:
        if p.poll() is None:  # with its child, the server; the journal is closed after every answer
            subprocess.run(["taskkill", "/F", "/T", "/PID", str(p.pid)], capture_output=True)
            p.wait()
        stats = {"sec": round(time.time() - t, 1), "gpu_base_mib": before, "gpu_peak_mib": peak, "max_c": hot,
                 "code": p.returncode, "stopped": why, "when": time.strftime("%Y-%m-%d %H:%M:%S"),
                 "cmd": cmd, "sheets_before": sums, "sheets_after": sheet_sums()}
        with open(out / "runs.jsonl", "a", encoding="utf-8") as f:
            f.write(json.dumps(stats, ensure_ascii=False) + "\n")
        print(stats)
    if stats["sheets_after"] != sums:
        sys.exit("the sheets or the ratings changed during the run")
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


# ── the second probe: the probability of a complete episode ──────────────────

ALL = SHEETS + [r.DATA / "check07" / "voices_sheet_2412"]
OLD = r.DATA / "check07"  # run A: another prompt, borders by words; counted apart, outside the bar
OUT2 = r.DATA / "check07" / "end_prob_2412"
NEXT = 5  # lines shown after any end asked about
NEAR = 12  # ends of lines tried on each side of the present one
TOP = 20  # tokens with probabilities in an answer
# the bars, set before the run (a proposal of the author, not words of the user)
MIN_AUC, MAX_ALARM, MIN_CAUGHT = 0.70, 0.25, 0.50
MIN_SIDE, MAX_LOST = 0.70, 0.10
SIMPLE = ("gap", "len", "next")  # without a model: the pause after the end, the length, a short line after it

EPISODE = """Ты монтируешь короткие вертикальные клипы из записи стрима.
Тебе дают расшифровку: клип — от первой строки до отметки «КОНЕЦ КЛИПА», а после отметки — несколько строк, которые \
идут в записи сразу за ним и в клип не входят. В начале каждой строки — [начало–конец] в секундах. Расшифровка \
сделана автоматически и может содержать ошибки, особенно в именах.
Вопрос: завершён ли эпизод к отметке «КОНЕЦ КЛИПА»?
Завершён — мысль, история или шутка доведена до конца, и реакция на неё, если она есть, уже прозвучала.
Не завершён — фраза, рассказ, ответ, шутка или реакция обрываются, а их окончание — в строках после отметки.
Стример говорит почти без остановки: то, что после отметки речь идёт дальше, само по себе не обрыв."""
WORD = "Ответь одним словом: Да — эпизод завершён, Нет — не завершён."
WHY = "Сначала напиши одно или два коротких предложения: что в клипе начато и доведено ли это до конца к отметке. \
Слов «да» и «нет» как ответа пока не пиши."
PROB = {"p1": EPISODE + "\n" + WORD + r.DONATION, "p2": EPISODE + "\n" + WHY + r.DONATION}  # p2: reasoning first


def at_end(segs: list[dict], s: float, e: float) -> str:
    """The question about one end. It gets the start and this end only, so it cannot say which end is the present one."""
    clip = [g for g in segs if s - 0.02 <= g["s"] and g["e"] <= e + 0.02]
    if not clip or abs(clip[0]["s"] - s) > 0.02 or abs(clip[-1]["e"] - e) > 0.02:
        raise ValueError("the borders of the clip are not borders of transcript lines")
    after = [g for g in segs if g["s"] >= e - 0.02 and g not in clip][:NEXT]
    text = lambda gs: r.lines(gs, float("-inf"), float("inf"), True)  # noqa: E731
    return f"{text(clip)}\n=== КОНЕЦ КЛИПА ===\n{text(after)}"


def odds(top: list[dict]) -> float | None:
    """The first token of an answer -> log(P(yes) / P(no)); a word outside the listed tokens counts as the least
    probable of them. None: neither word is there, the answer is not what was asked for."""
    p = {w: sum(math.exp(x["logprob"]) for x in top if x["token"].strip().lower() == w) for w in ("да", "нет")}
    if not any(p.values()):
        return None
    least = max(math.exp(min(x["logprob"] for x in top)), 1e-9)
    return math.log((p["да"] or least) / (p["нет"] or least))


def auc(ok: list[float], cut: list[float]) -> float:
    """How often a right end scores above a cut one; 0.5 - no difference."""
    return sum((a > b) + (a == b) / 2 for a in ok for b in cut) / (len(ok) * len(cut))


def moments(rows: list[dict]) -> list[list[dict]]:
    """Clips of one recording that overlap are one moment: they are not independent."""
    out, till = [], {}
    for x in sorted(rows, key=lambda x: (x["rec"], x["s"])):
        if x["s"] < till.get(x["rec"], float("-inf")):
            out[-1].append(x)
        else:
            out.append([x])
        till[x["rec"]] = max(till.get(x["rec"], float("-inf")), x["e"])
    return out


def split(rows: list[dict], by: str = "score") -> tuple[list[float], list[float]]:
    return [x[by] for x in rows if x["group"] == "ok"], [x[by] for x in rows if x["group"] == "cut"]


def interval(rows: list[dict], by: str = "score", n: int = 4000, level: float = 0.975) -> list[float]:
    """A bootstrap over moments; 97.5 % by default, not 95: the two variants of "prob" get their chance."""
    rng, ms, got = random.Random(1), moments([x for x in rows if x["group"] in ("ok", "cut")]), []
    while len(got) < n:
        ok, cut = split([x for m in rng.choices(ms, k=len(ms)) for x in m], by)
        if ok and cut:
            got.append(auc(ok, cut))
    got.sort()
    return [round(got[int(n * q)], 3) for q in ((1 - level) / 2, (1 + level) / 2)]


def limit(rows: list[dict]) -> float:
    """The ends below it are called cut: the largest share of cut ends minus the share of right ones, with at most
    MAX_ALARM of the right ones; at equal differences fewer alarms."""
    ok, cut = split(rows)
    share = lambda xs, t: sum(x < t for x in xs) / len(xs)  # noqa: E731
    fine = [t for t in sorted({*ok, *cut}) if share(ok, t) <= MAX_ALARM]
    return max(fine, key=lambda t: (share(cut, t) - share(ok, t), -share(ok, t)))


def limits(rows: list[dict]) -> dict:
    """Recording -> the limit found on all the other recordings."""
    return {rec: limit([x for x in rows if x["rec"] != rec]) for rec in {x["rec"] for x in rows}}


def step1(rows: list[dict], intervals: bool = True) -> dict:
    """Rows with rec, s, e, group, score and SIMPLE -> the numbers and the bar of step 1."""
    lim, (ok, cut) = limits(rows), split(rows)
    called = {g: sum(x["score"] < lim[x["rec"]] for x in rows if x["group"] == g) for g in ("cut", "ok", "late")}
    out = {"auc": round(auc(ok, cut), 3), "simple": {k: round(auc(*split(rows, k)), 3) for k in SIMPLE},
           "called_cut": called, "of": {g: sum(x["group"] == g for x in rows) for g in called}}
    out["passed"] = (auc(ok, cut) >= MIN_AUC and out["auc"] > max(out["simple"].values()) and called["cut"] >= MIN_CAUGHT * len(cut) and called["ok"] <= MAX_ALARM * len(ok))
    if intervals:
        out["interval"] = interval(rows)
        out["passed"] = out["passed"] and out["interval"][0] > 0.5
    return out


def near(segs: list[dict], c: dict) -> tuple[list[float], list[float]]:
    """The ends of lines before and after the present one, the nearest first, that leave a clip of an allowed length."""
    fits = [g["e"] for g in segs if r.MIN_LEN <= g["e"] - c["s"] <= r.MAX_LEN]
    return ([e for e in reversed(fits) if e < c["e"] - cp.MOVED][:NEAR], [e for e in fits if e > c["e"] + cp.MOVED][:NEAR])


def side(c: dict, before: list[float], after: list[float], score: dict) -> str | None:
    """Where the best of the ends around is, with as many on one side as on the other; None: nothing on one side."""
    k = min(len(before), len(after))
    if not k:
        return None
    return "late" if max(score[e] for e in after[:k]) > max(score[e] for e in before[:k]) else "early"


def choose(c: dict, before: list[float], after: list[float], score: dict, lim: float) -> tuple[float, str]:
    """The present end if it is not below the limit, else the best one around, else the clip is rejected."""
    if score[c["e"]] >= lim:
        return c["e"], "kept"
    e = max(before + after, key=lambda e: (score[e], -abs(e - c["e"])), default=c["e"])
    return (e, "moved") if score[e] >= lim else (c["e"], "rejected")


def step2(rows: list[dict]) -> dict:
    """Rows with group, e, new, what, side -> the numbers and the bar of step 2."""
    n = lambda g, **k: sum(x["group"] == g and all(x[a] == b for a, b in k.items()) for x in rows)  # noqa: E731
    of = {g: n(g) for g in ("cut", "ok", "late")}
    known = {g: n(g) - n(g, side=None) for g in ("cut", "late")}
    right = {"cut": n("cut", side="late"), "late": n("late", side="early")}
    helped = sum(x["group"] == "cut" and (x["what"] == "rejected" or x["new"] > x["e"]) for x in rows)
    out = {"of": of, **{w: {g: n(g, what=w) for g in of} for w in ("kept", "moved", "rejected")},
           "side_right": right, "side_of": known, "cut_later_or_rejected": helped}
    out["side_mean"] = round(sum(right[g] / known[g] if known[g] else 0 for g in known) / 2, 3)
    out["passed"] = (out["side_mean"] >= MIN_SIDE and helped >= MIN_CAUGHT * of["cut"]
                     and out["rejected"]["ok"] <= MAX_LOST * of["ok"]
                     and out["moved"]["ok"] + out["rejected"]["ok"] <= MAX_ALARM * of["ok"])
    return out


def sheet_sums() -> str:
    """One checksum of all the files of the user that the probes read."""
    files = [d / f for d in [*ALL, OLD] for f in ("sheet.json", "ratings.json")]
    return hashlib.sha256(b"".join(hashlib.sha256(f.read_bytes()).digest() for f in files)).hexdigest()


def lines_of(rec: str, cache: dict = {}) -> list[dict]:
    if rec not in cache:
        cache[rec] = cp.load(rec)
    return cache[rec]


def with_simple(c: dict) -> dict:
    after = next((g for g in lines_of(c["rec"]) if g["s"] >= c["e"] - 0.02), {"s": float("inf"), "e": float("inf")})
    return {**c, "gap": after["s"] - c["e"], "next": after["s"] - after["e"] if after["s"] < float("inf") else 0, "len": c["e"] - c["s"]}


def main_ends() -> list[dict]:
    return [with_simple(c) for c in ends(rated(ALL)) if c["group"]]


def old_ends() -> list[dict]:
    """The rated ends of run A that are borders of today's lines, one clip per end."""
    marks = json.loads((OLD / "ratings.json").read_text(encoding="utf-8"))
    every = []
    for c in json.loads((OLD / "sheet.json").read_text(encoding="utf-8")):
        if c["id"] in marks:
            b = marks[c["id"]].get("bounds")
            every.append({**{k: c[k] for k in ("id", "rec", "s", "e")}, "bounds": [b] if isinstance(b, str) else b})
    edge = lambda c, k: any(abs(g[k] - c[k]) <= 0.02 for g in lines_of(c["rec"]))  # noqa: E731
    return [c for c in ends(every) if c["group"] and edge(c, "s") and edge(c, "e")]


def name(c: dict, e: float) -> str:
    return f"{c['rec']}|{c['s']:.2f}|{e:.2f}"


def texts(clips: list[dict], around: bool) -> dict:
    """Name -> the question about an end: the present ones, or also those around them."""
    out = {}
    for c in clips:
        segs = lines_of(c["rec"])
        for e in sorted({c["e"], *(sum(near(segs, c), []) if around else [])}):
            out[name(c, e)] = at_end(segs, c["s"], e)
    return out


def journal(v: str) -> Path:
    return OUT2 / f"{v}__{MODEL}.calls.jsonl"


def scores(v: str, qs: dict) -> dict:
    """The scores of these questions; an answer to another text of a question is refused."""
    rows = r.read_journal(journal(v))
    if cp.left(rows, {i: key(v, t) for i, t in qs.items()}):
        sys.exit("the run is not finished: run it again")
    return {x["id"]: x["score"] for x in rows}


def scored(v: str, clips: list[dict]) -> list[dict]:
    got = scores(v, texts(clips, False))
    return [{**c, "score": got[name(c, c["e"])]} for c in clips]


def winner() -> str | None:
    """The variant for step 2: the plain one if it has passed, else the one with reasoning; not the better number."""
    return next((v for v in PROB if step1(scored(v, main_ends()))["passed"]), None)


def for_step2(v: str) -> tuple[list[dict], dict]:
    """The clips whose ends around are asked about: every cut and late one, and the right ones called cut."""
    rows = scored(v, main_ends())
    lim = limits(rows)
    return [x for x in rows if x["group"] != "ok" or x["score"] < lim[x["rec"]]], lim


def prob_ask(a) -> None:
    """The calls; started by "prob", which watches the video card."""
    if a.step == 1:
        qs = texts(main_ends() + old_ends(), False)
        plan = {v: qs for v in PROB}
    else:
        v = winner() or sys.exit("step 1 has not passed its bar: there is no step 2")
        plan = {v: texts(for_step2(v)[0], True)}
    todo = {v: cp.left(r.read_journal(journal(v)), {i: key(v, t) for i, t in qs.items()}) for v, qs in plan.items()}
    if not any(todo.values()):
        return print("done before, nothing to ask")
    r.OUT, r.PARALLEL = OUT2, 1
    server, _ = r.start_server(MODEL, 99)
    try:
        for v, i in ((v, i) for v in todo for i in todo[v]):
            t, row = time.time(), {"id": i, "key": key(v, plan[v][i])}
            with open(journal(v), "a", encoding="utf-8") as f:
                f.write(json.dumps({**row, **answer(v, plan[v][i]), "sec": round(time.time() - t, 2)}, ensure_ascii=False) + "\n")
    finally:
        server.terminate()
        server.wait()
    print({v: len(x) for v, x in todo.items()}, "asked")


def key(v: str, text: str) -> int:
    return zlib.crc32((PROB[v] + WORD + text).encode())


def answer(v: str, text: str, chat=r.chat) -> dict:
    """One question -> the score. A reply without the two words stops the run and is not written down."""
    talk = [{"role": "system", "content": PROB[v]}, {"role": "user", "content": text}]
    why = None
    if v == "p2":
        why = chat(talk, 120)["choices"][0]["message"].get("content") or ""
        talk += [{"role": "assistant", "content": why}, {"role": "user", "content": WORD}]
    d = chat(talk, 1, logprobs=True, top_logprobs=TOP)
    top = d["choices"][0]["logprobs"]["content"][0]["top_logprobs"]
    score = odds(top)
    if score is None:
        raise SystemExit("neither yes nor no among the likely tokens: the answer is not what was asked for")
    return {"score": score, "why": why, "in": d.get("usage", {}).get("prompt_tokens", 0)}


def prob(a) -> None:
    guard(OUT2, "prob-ask", "--step", str(a.step))


def prob_score(a) -> None:
    if a.step == 1:
        result = {}
        for v in PROB:
            try:
                result[v] = step1(scored(v, main_ends()))
            except SystemExit as e:  # the other variant is counted all the same
                result[v] = {"passed": False, "error": str(e)}
                continue
            lim = limits(scored(v, main_ends()))  # that of the recording, found on the others
            try:
                old = [(x["group"], x["score"] < lim[x["rec"]]) for x in scored(v, old_ends())]
            except SystemExit as e:  # run A is outside the bar
                result[v]["run A, called cut"] = str(e)
                continue
            result[v]["run A, called cut"] = {g: [old.count((g, True)), sum(k == g for k, _ in old)] for g in ("cut", "ok", "late")}
        result["step 2 with"] = next((v for v in PROB if result[v]["passed"] or "error" in result[v]), None)
        if "error" in result.get(result["step 2 with"], {}):  # as in "winner": an earlier variant is not counted yet
            result["step 2 with"] = None
    else:
        v = winner() or sys.exit("step 1 has not passed its bar: there is no step 2")
        clips, every = for_step2(v)[0], rated(ALL)
        got, rows = scores(v, texts(clips, True)), []
        lim = limits(scored(v, main_ends()))
        for c in clips:
            b, f = near(lines_of(c["rec"]), c)
            mine = {e: got[name(c, e)] for e in (c["e"], *b, *f)}
            e, what = choose(c, b, f, mine, lim[c["rec"]])
            rows.append({**c, "new": e, "what": what, "side": side(c, b, f, mine)})
        asked = {(c["rec"], c["e"]) for c in clips}
        rows += [{**c, "new": c["e"], "what": "kept", "side": None} for c in main_ends() if (c["rec"], c["e"]) not in asked]
        result = {"variant": v, **step2(rows), "shifts": {g: sorted(round(x["new"] - x["e"], 1) for x in rows if x["group"] == g and x["what"] == "moved") for g in ("cut", "ok", "late")},
                  "to_the_accepted_end": [{"needed": round(longer(x, every) - x["e"], 1), "moved": round(x["new"] - x["e"], 1), "what": x["what"]}
                                          for x in rows if known_better(x, every)]}
    (OUT2 / f"score{a.step}.json").write_text(json.dumps(result, ensure_ascii=False, indent=1), encoding="utf-8")
    print(json.dumps(result, ensure_ascii=False, indent=1))


def cost(qs: dict) -> str:
    """By the calls of the first probe: 1.9 characters a token at least (2.3 in the middle), 0.5 ms a token read, 20 ms a token written."""
    n = {v: [(len(PROB[v]) + len(t)) / 1.9 for t in qs.values()] for v in PROB}
    sec = {"p1": sum(n["p1"]) * 0.0005 + len(qs) * 0.1, "p2": 2 * sum(n["p2"]) * 0.0005 + len(qs) * (0.2 + 120 * 0.02)}
    return "; ".join(f"{v}: {len(qs)} questions, tokens in {sum(n[v]):.0f}, longest {max(n[v]):.0f}, up to {sec[v] / 60:.1f} min" for v in PROB)


def chance(rows: list[dict], true: float, n: int = 1000) -> float:
    """How often the bar of step 1, without its interval, is passed when the real AUC is "true" (two normal curves)."""
    rng, shift = random.Random(1), NormalDist().inv_cdf(true) * 2 ** 0.5
    return sum(step1([{**x, "score": rng.gauss(0 if x["group"] == "cut" else shift, 1)} for x in rows], False)["passed"]
               for _ in range(n)) / n


def dry(_a) -> None:
    clips, old, rows = rated(ALL), old_ends(), main_ends()
    every = ends(clips)
    print(f"{len(clips)} rated clips, {len(every)} distinct ends, {len(every) - len(rows)} left out; {len(moments(rows))} moments")
    for rec in sorted({c["rec"] for c in rows}):
        print(rec, {g: sum(c["group"] == g and c["rec"] == rec for c in rows) for g in ("cut", "ok", "late")})
    print("run A, apart:", {g: sum(c["group"] == g for c in old) for g in ("cut", "ok", "late")})
    for k in SIMPLE:
        s = step1([{**x, "score": x[k]} for x in rows])
        print("without a model,", k, {x: s[x] for x in ("auc", "interval", "called_cut")})
    print("step 1 |", cost(texts(rows + old, False)))
    print("step 2, cut and late |", cost(texts([c for c in rows if c["group"] != "ok"], True)))
    ok = [c for c in rows if c["group"] == "ok"]
    print("step 2, all the right ones (at most a quarter is asked) |", cost(texts(ok, True)))
    print("the bar of step 1 is passed by chance:", {t: chance(rows, t) for t in (0.5, 0.6, 0.7, 0.75, 0.8, 0.85)})


def selftest_prob() -> None:
    segs = [{"s": t + 0.0, "e": t + 9.0, "text": f"строка {t}", "speaker": None} for t in range(0, 600, 10)]
    a = {"id": "a", "rec": "x", "s": 100.0, "e": 149.0, "group": "cut"}
    for e in (129.0, 149.0, 199.0):
        head, tail = at_end(segs, 100.0, e).split("\n=== КОНЕЦ КЛИПА ===\n")
        assert head.split("\n")[-1].startswith(f"[{e - 9:.0f}–{e:.0f}]") and len(tail.split("\n")) == NEXT
    for bad in ((100.0, 125.0), (105.0, 129.0)):
        try:
            at_end(segs, *bad)
            raise AssertionError("a border inside a line must not pass")
        except ValueError:
            pass
    lines_of.__defaults__[0]["x"] = segs  # two clips with one start: the same questions, whichever end is the present one
    one, two = texts([a], True), texts([{**a, "e": 159.0}], True)
    both = one.keys() & two.keys()
    assert {name(a, 149.0), name(a, 159.0)} <= both and all(one[i] == two[i] for i in both)
    del lines_of.__defaults__[0]["x"]
    b, f = near(segs, a)
    assert b == [139.0, 129.0] and f[0] == 159.0 and len(f) == NEAR  # 119 is shorter than 20 s
    lp = lambda **k: [{"token": w, "logprob": math.log(p)} for w, p in k.items()]  # noqa: E731
    assert abs(odds(lp(Да=0.6, Нет=0.2)) - math.log(3)) < 1e-9 and abs(odds(lp(Да=0.4, да=0.2, Нет=0.2)) - math.log(3)) < 1e-9
    assert odds(lp(Да=0.9, Это=0.01)) > 4 and odds(lp(Это=0.9)) is None
    said = []

    def fake(talk, n, **more):
        said.append((list(talk), n, more))
        return {"choices": [{"message": {"content": "причина"}, "logprobs": {"content": [{"top_logprobs": lp(Да=0.5, Нет=0.5)}]}}]}
    assert answer("p1", "т", fake)["score"] == 0 and len(said) == 1 and said[0][1:] == (1, {"logprobs": True, "top_logprobs": TOP})
    assert answer("p2", "т", fake)["why"] == "причина" and [len(x[0]) for x in said] == [2, 2, 4] and said[2][0][3]["content"] == WORD
    assert auc([2, 3], [0, 1]) == 1 and auc([0, 1], [2, 3]) == 0 and auc([1], [1]) == 0.5 and auc([1, 3], [2]) == 0.5
    c = lambda rec, s, group, score: {"rec": rec, "s": s, "e": s + 30, "group": group, "score": score, "gap": 0, "len": 30, "next": 0}  # noqa: E731
    assert [len(m) for m in moments([c("x", 0, "ok", 0), c("x", 20, "ok", 0), c("x", 60, "ok", 0), c("y", 60, "ok", 0)])] == [2, 1, 1]
    good = [c(rec, 100 * i, "cut" if i < 3 else "ok", i) for rec in "xyz" for i in range(12)]
    s = step1(good)
    assert s["passed"] and s["auc"] == 1 and s["called_cut"] == {"cut": 9, "ok": 0, "late": 0} and limit(good) == 3, s
    assert not step1([{**x, "score": 0} for x in good])["passed"] and not step1([{**x, "score": -x["score"]} for x in good])["passed"]
    odd = [{**x, "score": x["score"] + (100 if x["rec"] == "z" else 0)} for x in good]
    assert limits(odd)["z"] == 3 and step1(odd)["called_cut"]["cut"] < 9  # the limit never sees its own recording
    mine = {149.0: 0, 139.0: 1, 129.0: 5, 159.0: 4, 169.0: 2, 179.0: 9}
    assert choose(a, [139.0, 129.0], [159.0, 169.0, 179.0], mine, 0) == (149.0, "kept")
    assert choose(a, [139.0, 129.0], [159.0, 169.0, 179.0], mine, 3) == (179.0, "moved")
    assert choose(a, [139.0, 129.0], [159.0, 169.0, 179.0], mine, 10) == (149.0, "rejected")
    assert side(a, [139.0, 129.0], [159.0, 169.0, 179.0], mine) == "early" and side(a, [139.0], [159.0], mine) == "late"
    assert side(a, [], [159.0], mine) is None
    m = lambda g, new, what, sd: {"group": g, "e": 0, "new": new, "what": what, "side": sd}  # noqa: E731
    fine = [m("cut", 5, "moved", "late"), m("cut", 0, "rejected", "late"), m("late", -5, "moved", "early")] + [m("ok", 0, "kept", None)] * 9
    assert step2(fine + [m("ok", 5, "moved", None)])["passed"] and not step2(fine + [m("ok", 5, "moved", None)] * 5)["passed"]
    assert not step2([{**x, "side": "late"} for x in fine])["passed"]  # always later is no comparison
    assert not step2([{**x, "new": -5, "what": "moved"} if x["group"] == "cut" else x for x in fine])["passed"]


def selftest_flow() -> None:
    """Both steps with a crash in the middle of each: the rerun asks only what is left. No model, no server."""
    segs = {rec: [{"s": t + 0.0, "e": t + 9.0, "text": f"{rec} {t}", "speaker": None} for t in range(0, 6000, 10)] for rec in "xyz"}
    clips = [{"id": f"{rec}{i}", "rec": rec, "s": 400.0 * i, "e": 400.0 * i + 99, "bounds": ["end"] if i < 3 else ["ok"],
              "group": "cut" if i < 3 else "ok", "good": True, "gap": 1, "len": 99, "next": -9} for rec in "xyz" for i in range(12)]
    mark = {at_end(segs[c["rec"]], c["s"], c["e"]): c["group"] for c in clips}
    asked, crash = [], [20]

    def fake(v, text):
        if len(asked) == crash[0]:
            crash[0] = -1
            raise OSError("crash")
        asked.append((v, text))
        return {"score": {"cut": -1, "ok": 1}.get(mark.get(text), 0)}

    class Server:
        terminate = wait = lambda self: None
    g = globals()
    old, keep = {k: g[k] for k in ("OUT2", "main_ends", "old_ends", "rated", "answer")}, (r.start_server, r.OUT, r.PARALLEL)
    with tempfile.TemporaryDirectory() as tmp:
        try:
            g.update(OUT2=Path(tmp), main_ends=lambda: clips, old_ends=lambda: [], rated=lambda *_: clips, answer=fake)
            r.start_server = lambda *_: (Server(), 0)
            lines_of.__defaults__[0].update(segs)
            prob_score(argparse.Namespace(step=1))  # nothing is asked yet: both say so, no variant is chosen
            res = json.loads((Path(tmp) / "score1.json").read_text(encoding="utf-8"))
            assert res["step 2 with"] is None and "error" in res["p1"] and "error" in res["p2"], res
            for step in (1, 2):
                a = argparse.Namespace(step=step)
                crash[0] = len(asked) + 20
                for again in (True, False, False):
                    try:
                        prob_ask(a)
                        assert not again, "no crash"
                    except OSError:
                        assert again
                prob_score(a)
                assert len(asked) == len(set(asked)), "a question was asked twice"
            res = json.loads((Path(tmp) / "score1.json").read_text(encoding="utf-8"))
            assert res["step 2 with"] == "p1" and res["p2"]["passed"] and (Path(tmp) / "score2.json").exists(), res
            read = lambda: json.loads((Path(tmp) / "score1.json").read_text(encoding="utf-8"))  # noqa: E731
            g["old_ends"] = lambda: [{**clips[0], "s": clips[0]["s"] + 10}]  # run A is not finished: the bar is counted
            prob_score(argparse.Namespace(step=1))
            assert read()["p1"]["passed"] and "not finished" in read()["p1"]["run A, called cut"], read()
            journal("p1").unlink()  # the first variant is not finished: the second one is counted, not chosen
            prob_score(argparse.Namespace(step=1))
            assert read()["p2"]["passed"] and read()["step 2 with"] is None, read()
            clips[0]["s"] += 10  # another question under a new name: not answered, not taken from the journal
            try:
                scored("p2", clips)
                raise AssertionError("an unanswered question must stop the count")
            except SystemExit:
                pass
        finally:
            g.update(old)
            r.start_server, r.OUT, r.PARALLEL = keep
            lines_of.__defaults__[0].clear()


def selftest(_a) -> None:
    was, r.PARALLEL = r.PARALLEL, 1  # as before our calls: one slot with all of its tokens
    assert r.server_size() == ["-c", str(r.SLOT_CTX), "-np", "1"], r.server_size()
    r.PARALLEL = was
    assert r.server_size() == ["-c", str(was * r.SLOT_CTX), "-np", str(was)] and r.server_size(3)[-1] == "3"
    selftest_prob()
    selftest_flow()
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
    ap.add_argument("cmd", choices=(steps := {"selftest": selftest, "ends": show_ends, "run": run, "ask": ask, "score": score,
                                             "dry": dry, "prob": prob, "prob-ask": prob_ask, "prob-score": prob_score}))
    ap.add_argument("--step", type=int, choices=(1, 2), default=1, help="of the second probe")
    args = ap.parse_args()
    r.low_priority()
    steps[args.cmd](args)
