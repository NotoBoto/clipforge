"""Check 7, the ends of clips: the frozen rule of "end_signals.py" (four signals and the length of the next line, equal
weights) on clips that nobody has rated yet. The user rates them blind; the rule does not learn from them.

  python end_check.py selftest   no data needed
  python end_check.py chance     how often the bar below is passed, by the real AUC and the share of cut ends
  python end_check.py freeze     once: the places of the rated ends and the limit -> frozen.json
  python end_check.py score      the new clips by the frozen rule -> scores.json; prints only its checksum
  python end_check.py sheet      the clips of the sheet, cut one by one; then "sheet.py --dir FOLDER serve --need-bounds"
  python end_check.py count      after the user has rated every clip: the bar

Nothing about the scores is printed before "count": the user must not see them.
"""
import argparse
import contextlib
import hashlib
import io
import json
import random
import subprocess
from statistics import NormalDist, mean

import clip_end as ce
import end_signals as es
import run as r
import sheet as sh

DATA7 = r.DATA / "check07"
OUT = DATA7 / "end_check_2412"
RUNS = {"К1-З1": "chat_2412", "К1-З2": "chat_2412", "К1-З3": "chat_2412", "К1-З4": "chat_2412", "К1-З5": "fresh_2412"}
RATED = [*ce.ALL, DATA7, DATA7 / "trial_2312_marked"]  # every sheet the user has rated before this one
NAMES = (*es.SIGNALS, "next")
FROZEN = "694f1867d64c6cadf9fe358cc169420c01d6f00c745dec26fbcd6d9e11b50789"  # sha256 of frozen.json
SCORES = "197e4f7a19eb919cc7c9f03a1e010cba1bc98273f2a54f650e9137ecd8c6f471"  # sha256 of scores.json
# the bar, set before the ratings (a proposal of the author, not words of the user)
MIN_EACH = 5        # fewer cut or fewer right ends: no conclusion
MAX_SHARE = 2 / 3   # the share of cut ends among the kept clips against that among all
MIN_KEPT = 1 / 2    # of the right ends


def place(x: float | None, ref: list[float | None]) -> float | None:
    """Where a value stands among the ends rated before; for one of them it is its place in "end_signals.ranks"."""
    have = [y for y in ref if y is not None]
    return None if x is None else (sum(y < x for y in have) + have.count(x) / 2) / len(have)


def total(row: dict, ref: dict, names=NAMES) -> float:
    return mean(p for k in names if (p := place(row[k], ref[k])) is not None)


def freeze_rule(rows: list[dict]) -> dict:
    """Rated ends with their signals -> the values to compare with and the limits over all of them."""
    ref = {k: [x[k] for x in rows] for k in NAMES}
    out = {"ref": ref}
    for name, names in (("limit", NAMES), ("limit_plain", es.SIGNALS)):
        scores = [total(x, ref, names) for x in rows]
        if scores != es.joined(rows, names):
            raise ValueError("the rated ends do not get their former scores")
        out[name] = ce.limit([{**x, "score": s} for x, s in zip(rows, scores)])
    return out


def apply_rule(row: dict, rule: dict) -> dict:
    return {**row, "score": total(row, rule["ref"]), "plain": total(row, rule["ref"], es.SIGNALS)}


def verdict(rows: list[dict], rule: dict, n: int = 4000) -> dict:
    """Rows with rec, s, e, group, score, plain, next -> the numbers, "answer": passed, not passed or too few."""
    ok, cut = ce.split(rows)
    kept = [x for x in rows if x["score"] >= rule["limit"]]
    kept_ok, kept_cut = ce.split(kept)
    out = {"of": {g: sum(x["group"] == g for x in rows) for g in ("cut", "ok", "late")},
           "kept": {g: sum(x["group"] == g for x in kept) for g in ("cut", "ok", "late")}}
    if min(len(ok), len(cut)) < MIN_EACH:
        return {**out, "answer": "too few"}
    share = {"all": len(cut) / len(ok + cut), "kept": len(kept_cut) / max(1, len(kept_ok + kept_cut))}
    out |= {"auc": round(ce.auc(ok, cut), 3), "interval": ce.interval(rows, n=n, level=0.95),
            "cut_share": {k: round(v, 3) for k, v in share.items()}, "half as many cut": share["kept"] <= share["all"] / 2}
    good = out["interval"][0] > 0.5 and share["kept"] <= share["all"] * MAX_SHARE and len(kept_ok) >= MIN_KEPT * len(ok)
    return {**out, "answer": "passed" if good else "not passed"}


def beside(rows: list[dict], rule: dict) -> dict:
    """For reference, outside the bar."""
    called = lambda xs, k, lim: {g: sum(x["group"] == g and x[k] < lim for x in xs) for g in ("cut", "ok", "late")}  # noqa: E731
    return {"without next": {"auc": round(ce.auc(*ce.split(rows, "plain")), 3), "rejected": called(rows, "plain", rule["limit_plain"])},
            "next alone": round(ce.auc(*ce.split(rows, "next")), 3),
            "recordings": {rec: {"of": {g: sum(x["group"] == g and x["rec"] == rec for x in rows) for g in ("cut", "ok", "late")},
                                 "rejected": called([x for x in rows if x["rec"] == rec], "score", rule["limit"])} for rec in RUNS}}


# ── steps ────────────────────────────────────────────────────────────────────

def load(path):
    return json.loads(path.read_text(encoding="utf-8"))


def digest(path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def pinned(name: str, want: str):
    """A file that must be the one named in the code."""
    if digest(OUT / name) != want:
        raise SystemExit(f"{name} is not the frozen one")
    return load(OUT / name)


def apart(c: dict, rated: list[dict]) -> bool:
    return not any(x["rec"] == c["rec"] and x["s"] < c["e"] and c["s"] < x["e"] for x in rated)


def unanswered(items: list[dict], marks: dict) -> list[str]:
    """The recording and the place in it, as on the page, of every clip without an answer about its borders."""
    of = lambda c: [x["id"] for x in items if x["rec"] == c["rec"]]  # noqa: E731
    return [f"{c['rec']}, {of(c).index(c['id']) + 1}" for c in items if not marks.get(c["id"], {}).get("bounds")]


def new_clips() -> list[dict]:
    """Clips of the saved runs that share no second with a clip rated before, with what the sheet needs."""
    rated = [c for d in RATED for m in [load(d / "ratings.json")] for c in load(d / "sheet.json") if "ok" in m.get(c["id"], {})]
    out = []
    for rec, d in RUNS.items():
        got = load(DATA7 / d / rec / "B2d__qwen3.5-9b.json")
        out += [{"rec": rec, "s": c["s"], "e": c["e"], "sources": [{"run": got["run"]["run"], "model": got["run"]["model"],
                 **{k: c[k] for k in ("score", "caption", "reason")}}]}
                for c in got["clips"] if apart({**c, "rec": rec}, rated)]
    return out


def freeze(_a) -> None:
    if (OUT / "frozen.json").exists():
        raise SystemExit("frozen before")
    OUT.mkdir(parents=True, exist_ok=True)
    done, todo = es.journal(es.questions())
    if todo:
        raise SystemExit("the rated ends are not all measured: end_signals.py measure")
    rows = [{**x, **es.signals(done[ce.name(x, x["e"])], es.wl.chat_series(x["rec"]), x["e"])} for x in ce.main_ends()]
    rule = freeze_rule(rows)
    sh.swipe.write_json(OUT / "frozen.json", rule)
    got = [apply_rule(x, rule) for x in rows]
    print("limits", rule["limit"], rule["limit_plain"], "| rated ends below the first:",
          {g: sum(x["group"] == g and x["score"] < rule["limit"] for x in got) for g in ("cut", "ok", "late")},
          "| sha256", digest(OUT / "frozen.json"))


def score(_a) -> None:
    if (OUT / "scores.json").exists():
        raise SystemExit("scored before")
    rule, clips, sums = pinned("frozen.json", FROZEN), new_clips(), ce.sheet_sums()
    es.OUT, es.JOURNAL = OUT, OUT / "signals.jsonl"
    qs = {ce.name(c, c["e"]): (c["rec"], c["e"]) for c in clips}
    es.questions = lambda only=None: qs
    with contextlib.redirect_stdout(io.StringIO()):  # it prints the signals
        es.measure(argparse.Namespace(only=None))
    done, _ = es.journal(qs)
    rows = [apply_rule({**ce.with_simple({k: c[k] for k in ("rec", "s", "e")}),
                        **es.signals(done[ce.name(c, c["e"])], es.wl.chat_series(c["rec"]), c["e"])}, rule) for c in clips]
    sh.swipe.write_json(OUT / "scores.json", rows)
    if ce.sheet_sums() != sums:
        raise SystemExit("the sheets or the ratings changed during the run")
    print(len(rows), "clips scored, sha256", digest(OUT / "scores.json"))


def sheet(_a) -> None:
    scored = pinned("scores.json", SCORES)  # the rule has spoken before the user can
    if (OUT / "sheet.json").exists():
        raise SystemExit("the sheet is there")
    rules, clips = sh.swear_rules(), new_clips()
    if [[c[k] for k in ("rec", "s", "e")] for c in clips] != [[c[k] for k in ("rec", "s", "e")] for c in scored]:
        raise SystemExit("the clips are not those that were scored")
    sh.OUT = OUT
    items = []
    for rec in RUNS:
        mine = [c for c in clips if c["rec"] == rec]
        random.Random(rec).shuffle(mine)  # as in "sheet.py build": the order says nothing
        items += mine
    for c in items:
        (OUT / c["rec"]).mkdir(exist_ok=True)
        sh.cut(c)
        clip = OUT / c["rec"] / "clips" / f"{c['id']}.mp4"
        got = subprocess.run(["ffprobe", "-v", "error", "-show_entries", "stream=codec_type,duration", "-of", "json", str(clip)],
                             capture_output=True, text=True, check=True).stdout
        long = {x["codec_type"]: float(x["duration"]) for x in json.loads(got)["streams"]}
        if any(abs(long.get(k, 0) - (c["e"] - c["s"])) > 0.3 for k in ("video", "audio")):  # the rest is chapters
            raise SystemExit(f"a clip is not whole: {clip.name}")
    dropped = sh.drop_swearing(items, rules)
    sh.swipe.write_json(OUT / "sheet.json", items)
    print(f"{len(items)} clips, {sum(c['e'] - c['s'] for c in items) / 60:.1f} min, {len(dropped)} captions made empty")


def count(_a) -> None:
    rule, rows = pinned("frozen.json", FROZEN), pinned("scores.json", SCORES)
    items = load(OUT / "sheet.json")
    marks = load(OUT / "ratings.json") if (OUT / "ratings.json").exists() else {}
    bounds = {(c["rec"], c["s"], c["e"]): marks.get(c["id"], {}).get("bounds") for c in items}
    if left := unanswered(items, marks):
        raise SystemExit(f"no answer about the borders of {len(left)} clips of {len(items)}, nothing is counted yet: {left}")
    rows = [{**x, "group": ce.group([bounds[x["rec"], x["s"], x["e"]]])} for x in rows]
    result = verdict(rows, rule)
    if result["answer"] != "too few":
        result["beside"] = beside(rows, rule)
    sh.swipe.write_json(OUT / "result.json", result)
    print(json.dumps(result, ensure_ascii=False, indent=1))


def chance(_a, n: int = 300) -> None:
    """Two normal curves; the limit comes from as many ends as were rated, the new ones are 35: some clips have extra at the end."""
    rng = random.Random(1)
    for share in (0.17, 0.24, 0.33):
        for true in (0.5, 0.6, 0.7, 0.75, 0.8, 0.85):
            shift, got = NormalDist().inv_cdf(true) * 2 ** 0.5, []
            draw = lambda g: {"rec": "x", "group": g, "score": rng.gauss(shift if g == "ok" else 0, 1)}  # noqa: E731
            for _ in range(n):
                lim = ce.limit([draw(g) for g in ["ok"] * 53 + ["cut"] * 17])
                rows = [{**draw("cut" if rng.random() < share else "ok"), "s": 9 * i, "e": 9 * i + 5} for i in range(35)]
                got.append(verdict(rows, {"limit": lim}, 200))
            print(f"cut {share}, real AUC {true}:", {k: round(sum(x["answer"] == k for x in got) / n, 2) for k in ("passed", "not passed", "too few")},
                  "| passed with half as many cut:", round(sum(x["answer"] == "passed" and x["half as many cut"] for x in got) / n, 2), flush=True)


def selftest(_a) -> None:
    rng = random.Random(1)
    rows = [{"rec": rec, "s": 100 * i, "e": 100 * i + 30, "group": "cut" if i < 4 else "late" if i == 4 else "ok",
             **{k: None if k == "chat" and i == 7 else round(i + rng.gauss(0, 2)) for k in NAMES}} for rec in RUNS for i in range(12)]
    rule = freeze_rule(rows)  # it checks that the former scores come back, with equal and missing values too
    one = apply_rule({k: 100 for k in NAMES}, rule)
    assert one["score"] == one["plain"] == 1 and total({k: -100 for k in NAMES}, rule["ref"]) == 0
    assert apply_rule({**dict.fromkeys(NAMES, 100), "chat": None}, rule)["score"] == 1
    assert rule == json.loads(json.dumps(rule))  # the file gives back the same numbers
    new = lambda g, s, i: {"rec": "К1-З1", "s": 100 * i, "e": 100 * i + 30, "group": g, "score": s, "plain": s, "next": s}  # noqa: E731
    lim = {"limit": 0.5, "limit_plain": 0.5}
    kinds = lambda a, b, c, d, late=0: [new(g, s, i) for i, (g, s) in enumerate(  # noqa: E731
        [("cut", 0.1)] * a + [("cut", 0.9)] * b + [("ok", 0.9)] * c + [("ok", 0.1)] * d + [("late", 0.1)] * late)]
    got = verdict(kinds(7, 1, 22, 5, 3), lim, 200)
    assert got["answer"] == "passed" and got["half as many cut"] and got["of"]["late"] == 3 and got["kept"] == {"cut": 1, "ok": 22, "late": 0}, got
    assert verdict(kinds(4, 0, 27, 0), lim, 200)["answer"] == verdict(kinds(9, 9, 4, 0), lim, 200)["answer"] == "too few"
    assert verdict(kinds(2, 6, 25, 2), lim, 200)["answer"] == "not passed"  # hardly fewer cut ends among the kept
    assert verdict(kinds(8, 0, 10, 17), lim, 200)["answer"] == "not passed"  # most of the right ones are lost
    assert verdict(kinds(7, 1, 22, 5, 0), lim, 200)["auc"] == verdict(kinds(7, 1, 22, 5, 9), lim, 200)["auc"]
    assert beside(kinds(7, 1, 22, 5, 3), lim)["recordings"]["К1-З1"]["rejected"] == {"cut": 7, "ok": 5, "late": 3}
    old = [{"rec": "x", "s": 10, "e": 20}]
    assert [apart({"rec": rec, "s": s, "e": e}, old) for rec, s, e in (("x", 20, 30), ("x", 19, 30), ("x", 0, 40), ("y", 10, 20))] == [True, False, False, True]
    items = [{"id": i, "rec": rec} for i, rec in (("a", "x"), ("b", "x"), ("c", "y"))]
    assert unanswered(items, {"a": {"ok": True, "bounds": ["ok"]}, "b": {"ok": True}}) == ["x, 2", "y, 1"]
    assert verdict(kinds(0, 0, 30, 0), lim, 200)["answer"] == "too few"
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=(steps := {f.__name__: f for f in (selftest, chance, freeze, score, sheet, count)}))
    args = ap.parse_args()
    r.low_priority()
    steps[args.cmd](args)
