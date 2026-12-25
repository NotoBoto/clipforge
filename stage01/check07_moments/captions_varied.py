"""Check 7, captions without the one shape "... про ...": the present question about a caption against a changed one,
on clips the user has accepted already. Moments stay; run.py is not changed and does not call this file.

  python captions_varied.py selftest   no data needed
  python captions_varied.py share      how often the shape is in every caption saved so far: numbers only
  python captions_varied.py dry        the clips, the size of the questions, are they the frozen ones: no model
  python captions_varied.py run        the captions; watches the video card, a rerun asks only what is missing
  python captions_varied.py sheet      the automatic bar; if it is passed - the pairs for the page (nothing is cut again)
  python captions_varied.py serve      the page: which caption is better, which is false; http://127.0.0.1:8727
  python captions_varied.py count      after the user has rated every pair: the second bar

No command prints which side of a pair is the new caption. The rule: docs/stage01/07_captions_varied.md.
"""
import argparse
import contextlib
import hashlib
import io
import json
import random
import re
import sys
import tempfile
import time
import zlib
from collections import Counter
from pathlib import Path
from unittest import mock

import check_pass as cp
import clip_end as ce
import end_check as ec
import intro_line as il
import run as r
import sheet as sh

OUT = ec.DATA7 / "captions_varied_2512"
MODEL = "qwen3.5-9b"
JOURNAL = OUT / f"{MODEL}.calls.jsonl"
CARD = OUT / "card.md"  # the channel card without the sample captions of the shape; outside the repository like the card
SEED = "captions-varied-2512"
START_MIB = 4000
FROZEN = "58ae54d43c8e6e244cd3510fc31cc38c772f1d69979cb6de2148d05d4366be35"  # sha256 of every question, see "frozen"
# the bars, set before the run (a proposal of the author, not words of the user)
MAX_SHAPE = 0.10  # of the captions that are not empty
MAX_SAME, MAX_EMPTY = 3, 4  # captions of the 21 with one and the same first word; empty ones
SHAPE = re.compile(r"\bпро\b|\w\W+(?:о|об|обо)\b", re.I)  # "о" too: the same shape with another word is no gain
STRICT = re.compile(r"\w\W+про\b", re.I)

FIRST_RULE = r.CAPTION_RULES[:r.CAPTION_RULES.index("\n- Образцы")]  # it names the shape itself
OWN = """- Имя или прозвище стримера в подписи необязательно: чаще достаточно назвать саму тему.
- Строй подписи каждый раз свой, от самого клипа: найди в нём самое приметное — событие, предмет, поворот, чей-то \
поступок или ответ — и назови именно его, а не жанр ролика («история», «разговор», «мнение»)."""
BAN = """
- Не строй подпись по схеме «кто-то про что-то» или «что-то о чём-то»: предлоги «про» и «о» в ней не нужны."""
NEW = {"own": OWN, "ban": OWN + BAN}  # in this order: the page gets the first one that passes the automatic bar
SYSTEMS = {v: s + r.DONATION for v, s in [("old", r.RECAP), *((v, r.RECAP.replace(FIRST_RULE, x)) for v, x in NEW.items())]}

FORM = {"title": "Подписи: какая лучше", "group": "Запись", "sides": True, "closed": "Запись {g} закрыта, можно остановиться",
        "more": "Следующая запись", "groups": [
            {"key": "which", "title": "Какая подпись лучше", "multi": False, "need": True,
             "options": [["left", "левая"], ["right", "правая"], ["same", "одинаковы"], ["bad", "обе плохие"]]},
            {"key": "false", "title": "Неправда: в клипе такого нет", "multi": True,
             "options": [["left", "левая — неправда"], ["right", "правая — неправда"]]}]}


# ── the questions ────────────────────────────────────────────────────────────

def clips() -> list[dict]:
    """Every accepted clip of the last sheet that shares no second with a clip the caption prompt was tried on."""
    marks = ec.load(ec.OUT / "ratings.json")
    tried = ec.load(ec.DATA7 / "sheet.json") + ec.load(ec.DATA7 / "captions_2412" / "sheet.json")
    return sorted(({k: c[k] for k in ("id", "rec", "s", "e")} for c in ec.load(ec.OUT / "sheet.json")
                   if marks[c["id"]]["ok"] and ec.apart(c, tried)), key=lambda c: (c["rec"], c["s"]))


def questions() -> dict:
    """"variant|clip" -> (system, user). The text of a clip as in "run.recaption_joined"."""
    old, new = r.card_top(r.CARD), r.card_top(CARD)
    texts = {c["id"]: "\n".join(r.said(g) for g in ce.lines_of(c["rec"]) if c["s"] - 0.01 <= g["s"] < c["e"] - 0.01) for c in clips()}
    return {f"{v}|{i}": (system, r.recap_user(old if v == "old" else new, text)) for v, system in SYSTEMS.items() for i, text in texts.items()}


def frozen(qs: dict) -> str:
    return hashlib.sha256(json.dumps(qs, ensure_ascii=False).encode()).hexdigest()


def ready() -> dict:
    if frozen(qs := questions()) != FROZEN:
        raise SystemExit("the questions are not the frozen ones: a prompt, a card, a transcript or a rating has changed")
    return qs


def keys(qs: dict) -> dict:
    return {i: zlib.crc32("".join(q).encode()) for i, q in qs.items()}


def dry(_a) -> None:
    qs, cs = questions(), clips()
    size = sorted(len("".join(q)) for q in qs.values())
    print(f"{len(cs)} clips, {dict(Counter(c['rec'] for c in cs))}, {sum(c['e'] - c['s'] for c in cs) / 60:.1f} min of video;",
          f"{len(qs)} questions, characters: middle {size[len(size) // 2]}, longest {size[-1]}; left to ask {len(cp.left(r.read_journal(JOURNAL), keys(qs)))}")
    print("quoted samples of the shape in the changed card:", sum(bool(SHAPE.search(x)) for x in re.findall("«([^»]{1,40})»", r.card_top(CARD))),
          "| clips without a file:", sum(not media(c["id"]).exists() for c in cs))
    print("frozen:", got := frozen(qs), "as in the code" if got == FROZEN else "NOT as in the code")


def run(_a) -> None:
    ready()
    ce.START_MIB = START_MIB
    ce.guard(OUT, "ask", script=__file__, sheet_sums=il.former)


def ask(_a) -> None:
    """The calls; started by "run", which watches the video card."""
    qs = ready()
    key = keys(qs)
    todo = cp.left(r.read_journal(JOURNAL), key)
    if not todo:
        return print("done before, nothing to ask")
    r.OUT, r.PARALLEL, r.SLOT_CTX = OUT, 1, 8192  # the server log goes to our folder; one slot: less memory
    server, _ = r.start_server(MODEL, 99)
    try:
        for i in todo:
            t = time.time()
            reply, use = r.ask(*qs[i], r.RECAP_SCHEMA, 80)
            with open(JOURNAL, "a", encoding="utf-8") as f:
                f.write(json.dumps({"id": i, "key": key[i], "reply": reply, "in": use.get("prompt_tokens", 0),
                                    "out": use.get("completion_tokens", 0), "sec": round(time.time() - t, 2)}, ensure_ascii=False) + "\n")
    finally:
        server.terminate()
        server.wait()
    print(len(todo), "asked")


# ── the automatic bar ────────────────────────────────────────────────────────

def start(caption: str) -> str:
    return re.findall(r"\w+", caption.lower().replace("ё", "е"))[0]


def measure(captions: list[str]) -> dict:
    have = [c for c in captions if re.search(r"\w", c)]
    return {"captions": len(captions), "empty": len(captions) - len(have), "shape": sum(bool(SHAPE.search(c)) for c in have),
            "про": sum(bool(STRICT.search(c)) for c in have), "same start": max(Counter(map(start, have)).values(), default=0),
            "first person": sum(bool(il.FIRST.search(c)) for c in have), "repeated whole": len(have) - len(set(have))}


def first_bar(new: dict, old: dict) -> bool:
    return new["shape"] <= MAX_SHAPE * (new["captions"] - new["empty"]) and new["same start"] <= MAX_SAME \
        and new["empty"] <= MAX_EMPTY and new["first person"] <= old["first person"]


def captions() -> dict:
    """Variant -> {clip id: caption}; one with swearing is empty, as everywhere."""
    qs, rows, rules = ready(), r.read_journal(JOURNAL), sh.swear_rules()
    if cp.left(rows, keys(qs)):
        raise SystemExit("the run is not finished: captions_varied.py run")
    out = {v: {} for v in SYSTEMS}
    for x in rows:
        v, i = x["id"].split("|")
        text = r.recap_caption(x["reply"])
        out[v][i] = "" if sh.word_hits(text, rules) else text
    return out


def sheet(_a) -> None:
    if (OUT / "sheet.json").exists():
        raise SystemExit("the sheet is there")
    got = captions()
    m = {v: measure(list(x.values())) for v, x in got.items()}
    chosen = next((v for v in NEW if first_bar(m[v], m["old"])), None)
    result = {"measures": m, "passed": {v: first_bar(m[v], m["old"]) for v in NEW}, "on the page": chosen}
    sh.swipe.write_json(OUT / "gate.json", result)
    print(json.dumps(result, ensure_ascii=False, indent=1))
    if not chosen:
        raise SystemExit("no variant passed the automatic bar: no page")
    pairs = [c for c in clips() if got["old"][c["id"]] != got[chosen][c["id"]]]  # nothing to choose between equal ones
    sides = [k % 2 for k in range(len(pairs))]  # half of the new captions on each side
    random.Random(SEED).shuffle(sides)
    items = [{"id": c["id"], "rec": c["rec"], "new": ("left", "right")[k], "captions": [got[v][c["id"]] for v in (("old", chosen) if k else (chosen, "old"))]}
             for c, k in zip(pairs, sides)]
    sh.swipe.write_json(OUT / "sheet.json", items)
    print(f"{len(items)} pairs for the page, {len(clips()) - len(items)} clips with equal captions")


# ── the page ─────────────────────────────────────────────────────────────────

def media(cid: str) -> Path:
    return next(ec.OUT / c["rec"] / "clips" / f"{cid}.mp4" for c in clips() if c["id"] == cid)


def cards() -> list[dict]:
    """What the page sees: not which caption is new."""
    return [{"id": c["id"], "group": c["rec"], "video": True, "lines": [
        [f"{side}:", text or "(без подписи)"] for side, text in zip(("Левая", "Правая"), c["captions"])]} for c in ec.load(OUT / "sheet.json")]


def marks() -> dict:
    return ec.load(OUT / "ratings.json") if (OUT / "ratings.json").exists() else {}


def save(cid: str, a: dict) -> None:
    known = [{code for code, _ in g["options"]} for g in FORM["groups"]]
    if a.get("which") not in known[0]:
        raise ValueError("no answer")
    sh.swipe.write_json(OUT / "ratings.json", {**marks(), cid: {
        "which": a["which"], "false": [x for x in a.get("false", []) if x in known[1]], "other": str(a.get("other", ""))}})


def serve(_a) -> None:
    if not (OUT / "sheet.json").exists():
        raise SystemExit("no pairs yet: captions_varied.py sheet")
    sh.swipe.serve(sh.swipe.PORTS["captions"], FORM, cards, marks, save, media)


# ── the second bar ───────────────────────────────────────────────────────────

def second_bar(items: list[dict], got: dict) -> dict:
    n = {"pairs": len(items), "better": {"new": 0, "old": 0, "same": 0, "bad": 0}, "false": {"new": 0, "old": 0}}
    for c in items:
        name = lambda side: "new" if side == c["new"] else "old"  # noqa: B023, E731
        a = got[c["id"]]
        n["better"][name(a["which"]) if a["which"] in ("left", "right") else a["which"]] += 1
        for side in a["false"]:
            n["false"][name(side)] += 1
    parts = {"no more false": n["false"]["new"] <= n["false"]["old"], "not worse": n["better"]["new"] >= max(1, n["better"]["old"])}
    return {**n, **parts, "answer": "passed" if all(parts.values()) else "not passed"}


def count(_a) -> None:
    items, got = ec.load(OUT / "sheet.json"), marks()
    if left := sum(c["id"] not in got for c in items):
        raise SystemExit(f"{left} pairs of {len(items)} are not rated, nothing is counted yet")
    result = second_bar(items, got)
    sh.swipe.write_json(OUT / "result.json", result)
    print(json.dumps(result, ensure_ascii=False, indent=1))


# ── what is saved already ────────────────────────────────────────────────────

def share(_a) -> None:
    """By the kind of question and the model. Every answer of a model is counted, not only the clips of the sheets."""
    by = {}
    for p in sorted(r.DATA.glob("**/check07/**/*calls*.jsonl")):
        if "before_tie_fix" in p.parts or OUT in p.parents:  # a copy of the same answers; this probe
            continue
        for x in r.read_journal(p):
            if x.get("k") == "p2":
                kind, texts = "first run: no card, no caption rules" if p.name.startswith("A__") else "with the moment", [
                    c["caption"] for c in r.parse_pass2(x["reply"]) or []]
            elif x.get("k") == "cap" or p.name.startswith("recaption"):
                kind, texts = "a question of its own", [r.recap_caption(x["reply"])]
            else:
                continue
            by.setdefault((kind, x.get("model") or p.name.split("__")[1].split(".calls")[0]), []).extend(texts)
    for (kind, model), texts in sorted(by.items()):
        m = measure(texts)
        have = m["captions"] - m["empty"]
        print(f"{kind} | {model}: {have} not empty, \"... про ...\" {m['про']} ({m['про'] / max(1, have):.0%}), with \"о\" {m['shape']}, "
              f"one first word {m['same start']}, empty {m['empty']}")


# ── selftest ─────────────────────────────────────────────────────────────────

def selftest(_a) -> None:
    assert SYSTEMS["old"] == r.RECAP + r.DONATION and "«[стример] про [тему]»" in FIRST_RULE  # the present way is not touched
    kept = r.CAPTION_RULES[len(FIRST_RULE):]
    assert kept.count("\n- ") == 7 and all(kept in s for s in SYSTEMS.values())  # every other rule is word for word
    assert not any("про [тему]" in SYSTEMS[v] for v in NEW) and SYSTEMS["ban"].replace(BAN, "") == SYSTEMS["own"]
    assert [bool(SHAPE.search(x)) for x in ("Кот про ёлку", "Про ёлку", "Мечта о доме", "О доме", "Прогулка кота", "Обед кота")] == [True, True, True, False, False, False]
    m = measure(["Кот про ёлку", "Кот, ёлка", "Ёлка", "елка упала", "", "Мой дом"])
    assert m == {"captions": 6, "empty": 1, "shape": 1, "про": 1, "same start": 2, "first person": 1, "repeated whole": 0}
    fine = measure([f"слово{k} кота" for k in range(21)])
    assert first_bar(fine, fine) and first_bar({**fine, "shape": 2}, fine) and first_bar({**fine, "first person": 1}, {**fine, "first person": 1})
    assert not any(first_bar({**fine, k: v}, fine) for k, v in (("shape", 3), ("same start", 4), ("empty", 5), ("first person", 1)))

    def refused(step, part):
        try:
            step(None)
        except SystemExit as e:
            assert part in str(e), e
        else:
            raise AssertionError(f"{step.__name__} must refuse: {part}")
    cs = [{"id": f"c{k}", "rec": f"x{k % 2}", "s": k, "e": k + 1} for k in range(21)]
    qs = {f"{v}|{c['id']}": (s, c["id"]) for v, s in SYSTEMS.items() for c in cs}
    said = []

    def fake(system, user, *_):
        said.append(user)
        if len(said) == 5:
            raise OSError("crash")
        text = f"кот про {user}" if system != SYSTEMS["ban"] else "бяка" if user == "c1" else "кот про c0" if user == "c0" else f"{user} упал"
        return json.dumps({"caption": text}), {}
    here = sys.modules[__name__]
    with tempfile.TemporaryDirectory() as d, contextlib.redirect_stdout(io.StringIO()), \
            mock.patch.multiple(here, OUT=Path(d), JOURNAL=Path(d) / "calls.jsonl", FROZEN=frozen(qs), questions=lambda: qs, clips=lambda: cs), \
            mock.patch.multiple(r, ask=fake, start_server=lambda *_: (mock.Mock(), 0), OUT=None, PARALLEL=4, SLOT_CTX=1), \
            mock.patch.object(sh, "swear_rules", lambda: [("mat", re.compile("бяка"))]):
        with mock.patch.object(ce, "guard") as guard, mock.patch.object(ce, "START_MIB", 1):
            run(None)
            assert ce.START_MIB == 4000
        guard.assert_called_once_with(Path(d), "ask", script=__file__, sheet_sums=il.former)
        refused(sheet, "not finished")
        try:
            ask(None)
            raise AssertionError("no crash")
        except OSError:
            pass
        ask(None)  # goes on where it stopped
        assert len(said) == 63 + 1 and len(r.read_journal(JOURNAL)) == 63 and r.server_size() == ["-c", "8192", "-np", "1"]
        refused(serve, "no pairs")
        sheet(None)
        refused(sheet, "is there")
        gate, items = ec.load(OUT / "gate.json"), ec.load(OUT / "sheet.json")
        assert gate["passed"] == {"own": False, "ban": True} and gate["on the page"] == "ban" and gate["measures"]["ban"]["empty"] == 1
        assert len(items) == 20 and Counter(c["new"] for c in items) == {"left": 10, "right": 10} and "c0" not in {c["id"] for c in items}
        assert all(("упал" in c["captions"][c["new"] == "right"]) == (c["id"] != "c1") for c in items)
        assert all(c.keys() == {"id", "group", "video", "lines"} for c in cards()) and "(без подписи)" in json.dumps(cards(), ensure_ascii=False)
        other = {"left": "right", "right": "left"}
        for c in items[1:]:
            save(c["id"], {"which": c["new"], "false": [other[c["new"]], "zz"]})
        refused(count, "1 pairs of 20")
        save(items[0]["id"], {"which": "bad"})
        count(None)
        res = ec.load(OUT / "result.json")
        assert res["better"] == {"new": 19, "old": 0, "same": 0, "bad": 1} and res["false"] == {"new": 0, "old": 19} and res["answer"] == "passed"
        save(items[0]["id"], {"which": other[items[0]["new"]], "false": [items[0]["new"]]})
        assert second_bar(items[:1], marks())["answer"] == "not passed"
        save(items[0]["id"], {"which": "same"})
        assert second_bar(items[:1], marks())["answer"] == "not passed"  # nobody preferred the new one
        try:
            save("c2", {"which": "maybe"})
            raise AssertionError("an unknown answer must not be saved")
        except ValueError:
            pass
        with mock.patch.object(here, "FROZEN", "x"):
            refused(ask, "not the frozen")
        lost = {**qs, "old|c0": ("другой", "c0")}
        with mock.patch.multiple(here, questions=lambda: lost, FROZEN=frozen(lost)):
            refused(ask, "another prompt")
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=(steps := {f.__name__: f for f in (selftest, share, dry, run, ask, sheet, serve, count)}))
    args = ap.parse_args()
    r.low_priority()
    steps[args.cmd](args)
