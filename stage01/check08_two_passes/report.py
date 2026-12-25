"""Check 8: time, cloud price and clip borders of the two passes, from the saved runs and ratings of check 7.
Reads only; no model, no network, no paid call. Prints no clip ids and no texts.

  python -X utf8 report.py selftest    no data needed
  python -X utf8 report.py time        8.1: seconds per pass
  python -X utf8 report.py cost        8.2: tokens x price list, an estimate
  python -X utf8 report.py bounds      8.3: borders by the user's marks
"""
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "check07_moments"))
import sheet as sh  # noqa: E402  (check 7; it also puts stage01/ on the path)

SRC = sh.DATA / "check07"
HOURS = 8
RUNS = {"A gemma4-12b": (".", "A__gemma4-12b"), "A qwen3.5-9b": (".", "A__qwen3.5-9b"), "A t-lite-2.1": (".", "A__t-lite-2.1"),
        "B2d": ("chat_2412", "B2d__qwen3.5-9b"), "B2d fresh": ("fresh_2412", "B2d__qwen3.5-9b")}
# USD per million tokens, input and output, standard rate; read on 24.12.2026 (links: docs/stage01/08_two_passes.md)
PRICES = {"Claude Haiku 5.5": (0.10, 0.50), "Gemini 4 Hydrogen": (1.50, 7.50), "Claude Sonnet 5.6": (2, 10), "Claude Opus 5.6": (4, 20)}
END_IN, END_OUT, END_CLIPS = 2500, 300, 100  # clip_end.py: the longest question, rounded up; the limit of the reply
THINK = 1000  # tokens of thinking per call in the "with thinking" column: an example, not measured
# in the order the user rated them; the 40 marks of trial_2312_marked are copied into chat_2412
SHEETS = (".", "chat_2412", "fresh_2412", "merged_2412", "voices_sheet_2412")


def project(run: dict, hours: float = HOURS) -> dict:
    """Pass 1 grows with the recording; pass 2 always reads the same 24 windows and is taken as it is."""
    k = hours * 3600 / run["audio_s"]
    return {f: run[f] * (k if f.startswith("p1") else 1) for f in ("p1_s", "p2_s", "p1_in", "p1_out", "p2_in", "p2_out")} \
        | {"calls": run["windows"] * k + run["shortlist"]}


def usd(tokens_in: float, tokens_out: float, price: tuple) -> float:
    return (tokens_in * price[0] + tokens_out * price[1]) / 1e6


def pooled(runs: list[dict]) -> dict:
    """Several recordings as one: pass 1 summed over all hours, pass 2 the mean of a recording."""
    return {f: sum(r[f] for r in runs) / (len(runs) if f.startswith("p2") or f == "shortlist" else 1)
            for f in ("audio_s", "windows", "shortlist", "p1_s", "p2_s", "p1_in", "p1_out", "p2_in", "p2_out")}


def kind(bounds: list[str]) -> str:
    """Codes of sheet.BOUNDS -> none (no answer), ok, extra (only too much), cut (something is missing)."""
    if "ok" in bounds and len(bounds) > 1:
        raise ValueError(f"'ok' together with another answer: {bounds}")
    if not bounds:
        return "none"
    return "cut" if {"start", "end"} & set(bounds) else "ok" if bounds == ["ok"] else "extra"


def tally(kinds: list[str]) -> dict:
    n = {k: kinds.count(k) for k in ("ok", "extra", "cut", "none")}
    said = len(kinds) - n["none"]
    share = lambda x: f"{x}/{said} = {100 * x / said:.0f}%" if said else "-"  # noqa: E731
    return {"clips": len(kinds), **n, "right, extra is wrong": share(n["ok"]), "right, extra is fine": share(n["ok"] + n["extra"])}


def distinct(clips: list[dict]) -> list[dict]:
    """A clip met on an earlier sheet (NEAR seconds on both sides) is counted once; "kinds" keeps every answer in order."""
    out = []
    for c in clips:
        old = next((o for o in out if o["rec"] == c["rec"] and c["sheet"] not in o["sheets"]
                    and abs(o["s"] - c["s"]) <= sh.NEAR and abs(o["e"] - c["e"]) <= sh.NEAR), None)
        if old:
            old["kinds"].append(c["kind"])
            old["sheets"].append(c["sheet"])
        else:
            out.append({**c, "kinds": [c["kind"]], "sheets": [c["sheet"]]})
    return out


def answer(clip: dict, last: bool = False) -> str:
    said = [k for k in clip["kinds"] if k != "none"]
    return said[-1 if last else 0] if said else "none"


def rated() -> list[dict]:
    out = []
    for name in SHEETS:
        cards, marks = (json.loads((SRC / name / f).read_text(encoding="utf-8")) for f in ("sheet.json", "ratings.json"))
        for c in cards:
            if "ok" in marks.get(c["id"], {}):
                runs = {f"{x['run']} {x['model']}" if x["run"] == "A" else x["run"] for x in c["sources"]}
                out.append({"rec": c["rec"], "s": c["s"], "e": c["e"], "sheet": name, "runs": runs,
                            "kind": kind(sh.bounds_list(marks[c["id"]].get("bounds")))})
        print(name, "cards", len(cards), "rated", sum(c["sheet"] == name for c in out))
    return out


def saved() -> dict:
    return {name: [json.loads(p.read_text(encoding="utf-8"))["run"] for p in sorted((SRC / folder).glob(f"К1-З*/{file}.json"))]
            for name, (folder, file) in RUNS.items()}


def show_time() -> None:
    runs = saved()
    runs["B2d, all five"] = runs["B2d"] + runs["B2d fresh"]
    for name, rs in runs.items():
        rows = [(r["rec"], r) for r in rs] + ([("together", pooled(rs))] if len(rs) > 1 else [])
        for rec, r in rows if name != "B2d, all five" else rows[-1:]:
            p, h = project(r), r["audio_s"] / 3600
            print(f"{name:14} {rec:9} {h:5.2f} h | per hour: pass 1 {r['p1_s'] / h:5.1f} s, pass 2 {r['p2_s'] / h:5.1f} s"
                  f" | {HOURS} h: {p['p1_s']:6.1f} + {p['p2_s']:5.1f} = {p['p1_s'] + p['p2_s']:6.1f} s; all by length {(r['p1_s'] + r['p2_s']) / h * HOURS:6.1f} s")


def show_cost() -> None:
    runs = saved()
    rs = runs["B2d"] + runs["B2d fresh"]
    for name, r in [(r["rec"], r) for r in rs] + [("B2d", pooled(rs)), ("A qwen", pooled(runs["A qwen3.5-9b"]))]:
        for hours in (1, HOURS):
            p = project(r, hours)
            t_in, t_out = p["p1_in"] + p["p2_in"], p["p1_out"] + p["p2_out"]
            print(f"{name:7} {hours} h: {p['calls']:4.0f} calls, in {p['p1_in']:7.0f} + {p['p2_in']:6.0f}, out {p['p1_out']:6.0f} + {p['p2_out']:5.0f} | "
                  + "; ".join(f"{m} ${usd(t_in, t_out, x):.3f} (thinking {THINK}: ${usd(t_in, t_out + THINK * p['calls'], x):.2f})" for m, x in PRICES.items()))
    for m, x in PRICES.items():
        print(f"end of a clip, {END_CLIPS} clips: {m} ${usd(END_CLIPS * END_IN, END_CLIPS * END_OUT, x):.3f}, "
              f"thinking {THINK}: ${usd(END_CLIPS * END_IN, END_CLIPS * (END_OUT + THINK), x):.2f}")


def show_bounds() -> None:
    clips = rated()
    for name in SHEETS:
        for run in sorted({r for c in clips if c["sheet"] == name for r in c["runs"]}):
            mine = [c for c in clips if c["sheet"] == name and run in c["runs"]]
            print(f"\n{name} | {run}:", tally([c["kind"] for c in mine]))
            for rec in sorted({c["rec"] for c in mine}):
                print("   ", rec, tally([c["kind"] for c in mine if c["rec"] == rec]))
    alone = lambda *runs: [c for c in clips if c["runs"] & set(runs)]  # noqa: E731
    groups = {"every sheet": clips, "B2d top ten (chat, fresh)": [c for c in alone("B2d") if c["sheet"] in SHEETS[1:3]],
              "B2d with joined and voices sheets": alone("B2d"), "B2dv": alone("B2dv")}
    for name, mine in groups.items():
        one = distinct(mine)
        print(f"\n== {name}: {len(mine)} cards, {len(one)} distinct clips")
        print("  first answer:", tally([answer(c) for c in one]))
        print("  last answer: ", tally([answer(c, True) for c in one]))
        twice = [[k for k in c["kinds"] if k != "none"] for c in one]
        twice = [k for k in twice if len(k) > 1]
        print("  answered on two sheets:", len(twice), "| different:", [k for k in twice if len(set(k)) > 1])
        for rec in sorted({c["rec"] for c in one}):
            print("   ", rec, tally([answer(c) for c in one if c["rec"] == rec]))


def selftest() -> None:
    r = {"audio_s": 7200, "windows": 100, "shortlist": 24, "p1_s": 60, "p2_s": 30, "p1_in": 1000, "p1_out": 100, "p2_in": 500, "p2_out": 50}
    assert project(r) == {"p1_s": 240, "p2_s": 30, "p1_in": 4000, "p1_out": 400, "p2_in": 500, "p2_out": 50, "calls": 424}
    p = pooled([r, {**r, "audio_s": 3600, "p1_s": 60, "p2_s": 50}])
    assert (p["audio_s"], p["p1_s"], p["p2_s"], p["windows"], p["shortlist"]) == (10800, 120, 40, 200, 24)
    assert abs(usd(1e6, 1e5, (2, 10)) - 3) < 1e-9
    assert [kind(b) for b in ([], ["ok"], ["end_late"], ["start_early", "end_late"], ["start_early", "end"], ["start", "end_late"])] == \
        ["none", "ok", "extra", "extra", "cut", "cut"]
    assert kind(sh.bounds_list("both")) == "cut" and kind(sh.bounds_list(None)) == "none"
    try:
        kind(["ok", "end"])
    except ValueError:
        pass
    else:
        raise AssertionError("a contradiction must stop the count")
    t = tally(["ok", "ok", "extra", "cut", "none"])
    assert (t["clips"], t["none"], t["right, extra is wrong"], t["right, extra is fine"]) == (5, 1, "2/4 = 50%", "3/4 = 75%")
    a = {"rec": "x", "s": 10, "e": 50, "sheet": "1", "kind": "none"}
    one = distinct([a, {**a, "s": 11, "e": 53}, {**a, "s": 12, "sheet": "2", "kind": "ok"}, {**a, "sheet": "3", "kind": "cut"},
                    {**a, "rec": "y", "sheet": "2"}, {**a, "e": 53.5, "sheet": "2"}, {**a, "sheet": "2"}])
    assert [c["kinds"] for c in one] == \
        [["none", "ok", "cut"], ["none", "none"], ["none"], ["none"]]  # one sheet: never one clip
    assert (answer(one[0]), answer(one[0], True), answer(one[1])) == ("ok", "cut", "none")
    print("ok")


if __name__ == "__main__":
    steps = {"selftest": selftest, "time": show_time, "cost": show_cost, "bounds": show_bounds}
    if len(sys.argv) != 2 or sys.argv[1] not in steps:
        sys.exit(__doc__)
    steps[sys.argv[1]]()
