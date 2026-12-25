"""Check 7: the blind rating sheet (plan/STAGE_01.md, 5.1). Clips never leave the data folder.

  python sheet.py build К1-З2 К1-З3      top clips of every run -> one shuffled list per recording, clips cut
                                         by ffmpeg; recordings go to the sheet in the order given
  python sheet.py serve [--model NAME]   the sheet on http://127.0.0.1:8707 (the page: common/swipe.py);
                                         marks go to check07/ratings.json; --model: only the clips this
                                         model picked (the page does not name it)
  python sheet.py recaption [--card F]   new captions for every clip of the sheet, each by the model that
                                         picked the clip, with the channel card (a file outside the
                                         repository); moments and borders stay; a rerun continues; a caption
                                         with swearing (the word list of check 13) becomes empty
  python sheet.py recaption --clean      the same word check over the captions already in the sheet, no model
  python sheet.py --dir FOLDER versus К1-З5 К1-З3 [--count]    two runs of every recording (the two files of
                                         FOLDER/<recording>, by name): only the clips of the two tops that differ,
                                         mixed; --count: how many, nothing is cut or written
  python sheet.py --dir FOLDER verdict   the marks of such a sheet: "good" of each run
  python sheet.py selftest
  python sheet.py --dir FOLDER build|serve ...   a sheet of its own (results of "run.py find --out FOLDER"):
                                         sheet.json, ratings.json and the clips live in FOLDER

Clips of different runs with the same borders (2 s each side) are one item; run, model and score
are not shown. ratings.json: {item id: {"ok": true|false, "bounds": [codes of BOUNDS] (older marks: one code or "both"),
"captions": {"0": true|false, ...}, "tags": [codes of GOOD and BAD], "why": "text"}}; captions are
numbered as in sheet.json. Marks given before the tags have no "tags". After recaption: "captions" are
answers about the new captions, "captions_old" - about the ones before it ("caption_old" in sheet.json).
"""
import argparse
import hashlib
import json
import random
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from common import swipe  # noqa: E402
from common.paths import DATA  # noqa: E402
import run  # noqa: E402
from check13_safety.run import OUT as SAFETY, load_words, word_hits  # noqa: E402
from run import CARD, MODELS, OUT, TOP, low_priority  # noqa: E402

SHEET, RATINGS = OUT / "sheet.json", OUT / "ratings.json"
PORT = swipe.PORTS["moments"]
NEAR = 3.0  # seconds: the same for the comparison of two runs ("versus")
SAME = 2.0  # seconds: clips of different runs closer than this on both sides are one clip
MODEL = None  # serve --model: only the clips of this model

GOOD, BAD = swipe.GOOD, swipe.BAD
# "start" and "end" keep the meaning of the first sheet (the start / the end is cut off)
BOUNDS = [["ok", "в порядке"], ["start_early", "в начале лишнее (начать позже)"], ["start", "начало обрезано (начать раньше)"],
          ["end", "конец обрезан (закончить позже)"], ["end_late", "в конце лишнее (закончить раньше)"]]
FORM = {"title": "Оценка моментов", "group": "Запись", "right": "Годится", "left": "Не годится",
        "closed": "Запись {g} закрыта, можно остановиться", "more": "Следующая запись",
        "groups": [{"key": "good", "title": "Что понравилось", "multi": True, "options": GOOD},
                   {"key": "bad", "title": "Что не понравилось", "multi": True, "options": BAD},
                   {"key": "bounds", "title": "Границы", "multi": True, "none": "ok", "options": BOUNDS,
                    "either": [["start_early", "start"], ["end", "end_late"]]},
                   {"key": "cap", "title": "Подпись", "multi": False,
                    "options": [[True, "подходит"], [False, "не подходит"]]}]}
# a caption is optional (decision of 23.12.2026); the question about it keeps a meaning for an empty one
NO_CAPTION = "без подписи («подходит» — она и не нужна, «не подходит» — нужна)"
JOURNAL = OUT / "recaption.calls.jsonl"
COMPARE = DATA / "check08" / "captions_compare.md"
WORDS = SAFETY / "dict" / "words.tsv"  # outside the repository, as for check 13
SWEAR = ("mat", "rude", "slur")  # not "pii": the question here is only swearing


def merge(runs: list[dict]) -> list[dict]:
    """Top clips of every run of one recording -> items; same borders within SAME seconds are one item."""
    items = []
    for run in runs:
        for c in sorted(run["clips"], key=lambda c: -c["score"])[:TOP]:
            src = {"run": run["run"]["run"], "model": run["run"]["model"], "score": c["score"],
                   "caption": c["caption"], "reason": c["reason"]}
            same = next((i for i in items if abs(i["s"] - c["s"]) <= SAME and abs(i["e"] - c["e"]) <= SAME), None)
            if same:
                same["sources"].append(src)
            else:
                items.append({"s": c["s"], "e": c["e"], "sources": [src]})
    return items


def differing(runs: list[dict], seed: str) -> tuple[list[dict], int]:
    """The tops of two runs without the clips both have (NEAR seconds on both sides), mixed so that two clips
    with more than half of the shorter one in common do not stand side by side -> (items, common clips)."""
    one, two = (merge([r]) for r in runs)
    common = []
    for x in one:
        y = next((y for y in two if abs(x["s"] - y["s"]) <= NEAR and abs(x["e"] - y["e"]) <= NEAR
                  and all(y is not k for _, k in common)), None)
        common += [(x, y)] if y else []
    gone = {id(k) for pair in common for k in pair}
    items = [x for x in one + two if id(x) not in gone]

    def alike(x: dict, y: dict) -> bool:
        return (min(x["e"], y["e"]) - max(x["s"], y["s"])) * 2 > min(x["e"] - x["s"], y["e"] - y["s"])
    rnd = random.Random(seed)
    for _ in range(10000):
        rnd.shuffle(items)
        if not any(alike(x, y) for x, y in zip(items, items[1:])):
            return items, len(common)
    sys.exit("no order keeps similar clips apart")


def versus(a) -> None:
    rules, sheet = swear_rules(), []
    if SHEET.exists() or RATINGS.exists():
        sys.exit(f"{OUT} has a sheet or answers: a new sheet would not match them")
    for rec in a.recs:
        runs = [json.loads(p.read_text(encoding="utf-8")) for p in sorted((OUT / rec).glob("*.json"))]
        if len(runs) != 2:
            sys.exit(f"{OUT / rec}: {len(runs)} runs, not two")
        items, common = differing(runs, rec)
        print(f"{rec}: common {common}, differ {len(items)}, {sum(i['e'] - i['s'] for i in items) / 60:.1f} min")
        sheet += [{**i, "rec": rec} for i in items]
    if a.count:
        return
    for i in sheet:
        cut(i)
    drop_swearing(sheet, rules)
    swipe.write_json(SHEET, sheet)
    print(f"{len(sheet)} clips in the sheet")


def tally(sheet: list[dict], marks: dict) -> dict:
    """{run: (good, clips)}; every clip must have a mark."""
    out = {}
    for i in sheet:
        good, n = out.get(i["sources"][0]["run"], (0, 0))
        out[i["sources"][0]["run"]] = good + marks[i["id"]]["ok"], n + 1
    return out


def verdict(_a) -> None:
    sheet, marks = (json.loads(p.read_text(encoding="utf-8")) for p in (SHEET, RATINGS))
    left = sum("ok" not in marks.get(i["id"], {}) for i in sheet)
    print(f"no verdict: {left} clips without a mark" if left else tally(sheet, marks))


def cut(it: dict) -> None:
    """The id and the clip of an item; a clip that is there is not cut again."""
    rec = it["rec"]
    it["id"] = hashlib.sha1(f"{rec}|{it['s']}|{it['e']}".encode()).hexdigest()[:10]
    clip = OUT / rec / "clips" / f"{it['id']}.mp4"
    if not clip.exists():
        clip.parent.mkdir(exist_ok=True)
        # re-encoded, not stream copy: a copy starts at a key frame and the borders are what is rated
        part = clip.with_suffix(".part.mp4")  # a clip cut halfway must not pass for a finished one
        # two threads: the user plays on the same computer, and it restarted once while clips were cut
        subprocess.run(["ffmpeg", "-v", "error", "-y", "-filter_threads", "1", "-threads", "2", "-ss", str(it["s"]), "-to", str(it["e"]),
                        "-i", str(DATA / "check05" / rec / f"{rec}_full.mp4"), "-vf", "scale=-2:720", "-c:v", "libx264",
                        "-preset", "veryfast", "-crf", "23", "-threads", "2", "-c:a", "aac", "-movflags", "+faststart", str(part)], check=True)
        part.replace(clip)


def build(a) -> None:
    rules = swear_rules()  # the captions of the first pass are checked like the new ones
    sheet = []
    for rec in a.recs:
        folder = OUT / rec
        runs = [json.loads(p.read_text(encoding="utf-8")) for p in sorted(folder.glob("*.json")) if "first" not in p.name]
        items = merge(runs)
        random.Random(rec).shuffle(items)  # blind: the order says nothing about run or score
        for it in items:
            it["rec"] = rec
            cut(it)
        sheet += items
    drop_swearing(sheet, rules)
    SHEET.write_text(json.dumps(sheet, ensure_ascii=False, indent=1), encoding="utf-8")
    print(f"{len(sheet)} clips in the sheet")


def cards() -> list[dict]:
    """What the page sees: no run, model or score. With --model: only its clips and its captions."""
    out = []
    for i in json.loads(SHEET.read_text(encoding="utf-8")):
        i["shown"] = [k for k, s in enumerate(i["sources"]) if MODEL in (None, s["model"])]
        if i["shown"]:
            out.append(i)
    return out


def bounds_list(value) -> list[str]:
    """"bounds" of a mark or an answer -> codes; before 23.12.2026 it was one string, "both" = start and end."""
    if isinstance(value, str):
        value = ["start", "end"] if value == "both" else [value]
    return [code for code, _ in BOUNDS if isinstance(value, list) and code in value]


def to_answer(mark: dict, shown: list[int]) -> dict:
    """A mark of ratings.json -> an answer of the page (common/swipe.py)."""
    a = {k: mark[k] for k in ("ok",) if k in mark}
    if "bounds" in mark:
        a["bounds"] = bounds_list(mark["bounds"])
    a["good"] = [t for t in mark.get("tags", []) if [t, dict(GOOD).get(t)] in GOOD]
    a["bad"] = [t for t in mark.get("tags", []) if [t, dict(BAD).get(t)] in BAD]
    caps = {mark.get("captions", {}).get(str(k)) for k in shown}
    if len(caps) == 1 and None not in caps:
        a["cap"] = caps.pop()
    if mark.get("why"):
        a["other"] = mark["why"]
    return a


def to_mark(old: dict, a: dict, shown: list[int]) -> dict:
    """An answer of the page over the mark already there: what the page did not ask stays as it was."""
    mark = {**old, "ok": bool(a["ok"]), "tags": [str(t) for t in a.get("good", []) + a.get("bad", [])]}
    if bounds_list(a.get("bounds")):
        mark["bounds"] = bounds_list(a["bounds"])
    elif a.get("bounds") == []:  # every choice taken back: the question is skipped
        mark.pop("bounds", None)
    if isinstance(a.get("cap"), bool):  # one answer for every caption shown: 116 of 118 clips have one
        mark["captions"] = {**old.get("captions", {}), **{str(k): a["cap"] for k in shown}}
    if "other" in a:
        mark["why"] = str(a["other"])
    return mark


def answers() -> dict:
    marks = json.loads(RATINGS.read_text(encoding="utf-8")) if RATINGS.exists() else {}
    return {c["id"]: to_answer(marks[c["id"]], c["shown"]) for c in cards() if "ok" in marks.get(c["id"], {})}


def save(cid: str, answer: dict) -> None:
    if not isinstance(answer.get("ok"), bool):
        raise ValueError("no verdict")
    marks = json.loads(RATINGS.read_text(encoding="utf-8")) if RATINGS.exists() else {}
    before = RATINGS.with_name(RATINGS.stem + ".before_swipe.json")  # by the file: a trial copy has its own
    if RATINGS.exists() and not before.exists():
        shutil.copy2(RATINGS, before)  # the marks of the first sheet, as they were
    shown = next(c["shown"] for c in cards() if c["id"] == cid)
    marks[cid] = to_mark(marks.get(cid, {}), answer, shown)
    swipe.write_json(RATINGS, marks)


def page_cards() -> list[dict]:
    return [{"id": c["id"], "group": c["rec"], "video": True, "note": f"{round(c['e'] - c['s'])} с",
             # no hook line (decision of 23.12.2026): sheets built before it keep the field, it is not shown
             "lines": [["", c["sources"][k]["caption"] or NO_CAPTION] for k in c["shown"]]}
            for c in cards()]


def media(cid: str) -> Path:
    rec = next(c["rec"] for c in cards() if c["id"] == cid)
    return OUT / rec / "clips" / f"{cid}.mp4"


def serve(a) -> None:
    global MODEL, RATINGS
    MODEL, RATINGS = a.model, Path(a.ratings) if a.ratings else RATINGS
    if a.need_bounds:
        next(g for g in FORM["groups"] if g["key"] == "bounds")["need"] = True
    swipe.serve(a.port, FORM, page_cards, answers, save, media)


# ── recaption: new captions with the channel card, the moments stay ──────────

def recap_todo(sheet: list[dict], rows: list[dict]) -> list[tuple[dict, int]]:
    """(clip, number of its source) still without an answer in the journal."""
    done = {(r["id"], r["k"]) for r in rows}
    return [(i, k) for i in sheet for k in range(len(i["sources"])) if (i["id"], k) not in done]


def recap_sheet(sheet: list[dict], rows: list[dict]) -> None:
    """New captions where the page reads them; the old ones stay next to them."""
    new = {(r["id"], r["k"]): run.recap_caption(r["reply"]) for r in rows}
    for i in sheet:
        for k, s in enumerate(i["sources"]):
            s["caption_old"], s["caption"] = s["caption"], new[i["id"], k]


def recap_marks(marks: dict) -> bool:
    """Answers about the old captions move to "captions_old": they must not count for the new ones.
    True if anything moved; the rest of a mark is not touched."""
    moved = False
    for m in marks.values():
        if "captions" in m:
            m["captions_old"] = {**m.get("captions_old", {}), **m.pop("captions")}
            moved = True
    return moved


def recap_compare(sheet: list[dict], marks: dict) -> str:
    """For the clips rated before: the page skips them, so old and new captions go to a file. No models."""
    said = {True: "подходит", False: "не подходит", None: "нет ответа"}
    out = ["| Клип | Старая подпись | Ответ о старой | Новая подпись |", "|---|---|---|---|"]
    for i in sheet:
        of = [x["id"] for x in sheet if x["rec"] == i["rec"]]
        for k, s in enumerate(i["sources"] if "ok" in marks.get(i["id"], {}) else []):
            out.append(f"| {i['rec']}, {of.index(i['id']) + 1} из {len(of)} | {s['caption_old']} | "
                       f"{said[marks[i['id']].get('captions_old', {}).get(str(k))]} | {s['caption'] or 'без подписи'} |")
    return "\n".join(out) + "\n"


def swear_rules() -> list:
    """No list - no captions: the check must never pass by being absent."""
    rules = [r for r in load_words(WORDS) if r[0] in SWEAR] if WORDS.exists() else []
    if not rules:
        sys.exit(f"no swearing word list at {WORDS}: captions are not written or accepted without this check")
    return rules


def drop_swearing(sheet: list[dict], rules: list) -> list[tuple[str, str]]:
    """A caption with a word of the list becomes empty, its text stays in "caption_dirty" -> [(clip, text)]."""
    dropped = []
    for i in sheet:
        of = [x["id"] for x in sheet if x["rec"] == i["rec"]]
        for s in i["sources"]:
            if word_hits(s["caption"], rules):
                s["caption_dirty"], s["caption"] = s["caption"], ""
                dropped.append((f"{i['rec']}, {of.index(i['id']) + 1} из {len(of)}", s["caption_dirty"]))
    return dropped


def clean() -> None:
    """The word check over a finished sheet; ratings.json is not touched."""
    rules = swear_rules()
    sheet = json.loads(SHEET.read_text(encoding="utf-8"))
    dropped = drop_swearing(sheet, rules)
    if dropped:
        before = SHEET.with_name(SHEET.stem + ".before_clean.json")
        if not before.exists():
            shutil.copy2(SHEET, before)
        if COMPARE.exists():  # only the new caption, the last cell of a row: the answers there stay as written
            table = COMPARE.read_text(encoding="utf-8")
            for _, text in dropped:
                table = table.replace(f"| {text} |\n", "| без подписи |\n")
            COMPARE.write_text(table, encoding="utf-8")
        swipe.write_json(SHEET, sheet)  # last: a crash before it is mended by a rerun
    src = [s for i in sheet for s in i["sources"]]
    print(f"{len(src)} captions, {len(dropped)} with swearing made empty: {[clip for clip, _ in dropped]}")
    for key in ("hook", "reason", "caption_old"):  # reported only, not changed
        print(f"  {key}: {sum(bool(word_hits(s.get(key, ''), rules)) for s in src)} with swearing")


def clip_text(rec: str, s: float, e: float, cache: dict = {}) -> str:
    if rec not in cache:
        src = run.transcript(rec, None).read_text(encoding="utf-8")
        cache[rec] = [w for x in src.splitlines() if x.strip() for w in json.loads(x)["words"]]
    return "\n".join(g["text"] for g in run.relines([w for w in cache[rec] if s - 0.01 <= w["s"] and w["e"] <= e + 0.01]))


def recap_user(card: str, i: dict) -> str:
    return run.recap_user(card, clip_text(i["rec"], i["s"], i["e"]))


def recaption(a) -> None:
    if a.clean:
        return clean()
    rules = swear_rules()  # before the models: without the list nothing is started
    sheet = json.loads(SHEET.read_text(encoding="utf-8"))
    if any("caption_old" in s for i in sheet for s in i["sources"]):
        sys.exit("the sheet has the new captions already")
    card = run.card_top(a.card)
    run.PORT = a.port  # the card with the longest clip of the sheet is about 2200 tokens of a slot
    # every reply is journaled at once: a rerun asks only what is missing
    # shortcut: the journal is trusted to belong to this sheet, card and prompt; change one of them -> a new journal file
    rows = run.read_journal(JOURNAL)

    def one(job):
        return job, run.ask(run.RECAP, recap_user(card, job[0]), run.RECAP_SCHEMA, 80)[0]

    for model in MODELS:  # each clip by the model that picked it: the comparison of the models stays fair
        todo = [(i, k) for i, k in recap_todo(sheet, rows) if i["sources"][k]["model"] == model]
        if not todo:
            continue
        t = time.time()
        server, _load = run.start_server(model, 99)
        try:
            with ThreadPoolExecutor(run.PARALLEL) as pool:
                for (i, k), reply in pool.map(one, todo):
                    rows.append({"id": i["id"], "k": k, "model": model, "reply": reply})
                    with open(JOURNAL, "a", encoding="utf-8") as f:
                        f.write(json.dumps(rows[-1], ensure_ascii=False) + "\n")
        finally:
            server.terminate()
            server.wait()
        print(f"{model}: {len(todo)} captions, {time.time() - t:.0f} s with the model load", flush=True)

    def before(p: Path) -> Path:
        return p.with_name(p.stem + ".before_recaption.json")

    if RATINGS.exists() and not before(RATINGS).exists():
        shutil.copy2(RATINGS, before(RATINGS))
    # shortcut: no lock against a running "serve" (it rewrites the same file and its open page still shows the
    # old captions): the second look only mends a mark the page wrote over the move; for a sheet in daily use -
    # refuse to work while the page's port answers
    while True:
        marks = json.loads(RATINGS.read_text(encoding="utf-8")) if RATINGS.exists() else {}
        if not recap_marks(marks):
            break
        swipe.write_json(RATINGS, marks)
        time.sleep(0.5)
    shutil.copy2(SHEET, before(SHEET))
    recap_sheet(sheet, rows)
    dropped = drop_swearing(sheet, rules)
    COMPARE.write_text(recap_compare(sheet, marks), encoding="utf-8")
    swipe.write_json(SHEET, sheet)  # the last step: a crash anywhere before it is mended by a rerun
    caps = [s["caption"] for i in sheet for s in i["sources"]]
    bad = sum(run.parse_json(r["reply"]) is None for r in rows)  # such a reply gives an empty caption
    print(f"{len(caps)} captions, {caps.count('')} empty, {bad} replies not parsed, {len(dropped)} made empty for swearing; rated clips: {COMPARE}")


def selftest_recaption() -> None:
    assert [run.recap_caption(r) for r in ('{"caption": " «Два слова». "}', '{"caption": ""}', "не JSON")] == ["Два слова", "", ""]
    src = {"run": "A", "score": 90, "hook": "h", "reason": "r"}
    sheet = [{"id": "a", "rec": "К1-З2", "s": 0.0, "e": 30.0, "sources": [{**src, "model": "m1", "caption": "old a"}]},
             {"id": "b", "rec": "К1-З2", "s": 40.0, "e": 70.0, "sources": [{**src, "model": "m1", "caption": "old b0"},
                                                                         {**src, "model": "m2", "caption": "old b1"}]}]
    rows = [{"id": "b", "k": 1, "model": "m2", "reply": '{"caption": "new b1"}'}]  # the run stopped after one reply
    assert [(i["id"], k) for i, k in recap_todo(sheet, rows)] == [("a", 0), ("b", 0)]  # a rerun asks only the rest
    rows += [{"id": "a", "k": 0, "model": "m1", "reply": '{"caption": ""}'}, {"id": "b", "k": 0, "model": "m1", "reply": '{"caption": "new b0"}'}]
    assert recap_todo(sheet, rows) == []
    recap_sheet(sheet, rows)
    assert [(s["caption_old"], s["caption"]) for i in sheet for s in i["sources"]] == \
        [("old a", ""), ("old b0", "new b0"), ("old b1", "new b1")]
    assert {k: v for k, v in sheet[1]["sources"][1].items() if "caption" not in k} == {**src, "model": "m2"} and sheet[1]["s"] == 40.0
    marks = {"a": {"ok": True, "bounds": "end", "captions": {"0": False}, "tags": ["funny"], "why": "w"},
             "b": {"ok": False, "why": "x"}, "c": {"ok": True, "captions": {"1": True}, "captions_old": {"0": False}}}
    assert recap_marks(marks) and not recap_marks(marks)  # the second look finds nothing to move
    assert marks == {"a": {"ok": True, "bounds": "end", "tags": ["funny"], "why": "w", "captions_old": {"0": False}},
                     "b": {"ok": False, "why": "x"}, "c": {"ok": True, "captions_old": {"0": False, "1": True}}}
    assert to_answer(marks["a"], [0]) == {"ok": True, "bounds": ["end"], "good": ["funny"], "bad": [], "other": "w"}  # no "cap"
    table = recap_compare(sheet, marks)
    assert "| К1-З2, 1 из 2 | old a | не подходит | без подписи |" in table and "| old b1 | нет ответа | new b1 |" in table
    assert not any(w in table for w in ("m1", "m2"))  # blind
    global SHEET
    real = SHEET
    with tempfile.TemporaryDirectory() as tmp:
        SHEET = Path(tmp) / "sheet.json"
        SHEET.write_text(json.dumps(sheet), encoding="utf-8")
        assert [c["lines"] for c in page_cards()] == [[["", NO_CAPTION]], [["", "new b0"], ["", "new b1"]]]
    SHEET = real
    selftest_clean()
    selftest_paths()


def selftest_paths() -> None:
    """build and recaption themselves check the words. Clips and replies are ready: no ffmpeg, no model."""
    global OUT, SHEET, RATINGS, JOURNAL, COMPARE, WORDS
    real = OUT, SHEET, RATINGS, JOURNAL, COMPARE, WORDS
    clip = {"s": 0.0, "e": 30.0, "score": 90, "reason": "r", "caption": "кряк"}
    iid = hashlib.sha1("К1-З2|0.0|30.0".encode()).hexdigest()[:10]
    with tempfile.TemporaryDirectory() as tmp:
        OUT = Path(tmp)
        SHEET, RATINGS, JOURNAL, COMPARE, WORDS = (OUT / n for n in ("sheet.json", "ratings.json", "j.jsonl", "c.md", "w.tsv"))
        (OUT / "К1-З2" / "clips").mkdir(parents=True)
        (OUT / "К1-З2" / "clips" / f"{iid}.mp4").touch()
        (OUT / "К1-З2" / "A.json").write_text(json.dumps({"run": {"run": "A", "model": "m1"}, "clips": [clip]}), encoding="utf-8")
        (OUT / "card.md").write_text("card", encoding="utf-8")
        JOURNAL.write_text(json.dumps({"id": iid, "k": 0, "reply": '{"caption": "кряк два"}'}) + "\n", encoding="utf-8")
        steps = ((build, argparse.Namespace(recs=["К1-З2"])),
                 (recaption, argparse.Namespace(clean=False, card=str(OUT / "card.md"), port=run.PORT)))
        for fn, args in steps:  # no word list: nothing is written
            try:
                fn(args)
                raise AssertionError("no word list must be a refusal")
            except SystemExit:
                assert not COMPARE.exists() and (fn is build) == (not SHEET.exists())
            WORDS.write_text("mat\tкряк\\w*\n", encoding="utf-8")
            fn(args)
            got = json.loads(SHEET.read_text(encoding="utf-8"))[0]["sources"][0]
            assert got["caption"] == "" and got["caption_dirty"] in ("кряк", "кряк два"), got
            WORDS.unlink()
    OUT, SHEET, RATINGS, JOURNAL, COMPARE, WORDS = real


def selftest_clean() -> None:
    """Made-up words in a temporary list: a hit empties the caption, a clean one stays, no list - a refusal."""
    global SHEET, COMPARE, WORDS
    src = [{"model": "m", "hook": "кряк", "reason": "r", "caption": c, "caption_old": "кряк"} for c in ("Ну, Кряк!", "чисто")]
    real = SHEET, COMPARE, WORDS
    with tempfile.TemporaryDirectory() as tmp:
        SHEET, COMPARE, WORDS = (Path(tmp) / n for n in ("sheet.json", "compare.md", "words.tsv"))
        SHEET.write_text(json.dumps([{"id": "a", "rec": "К1-З2", "sources": src}]), encoding="utf-8")
        COMPARE.write_text("| 1 | Ну, Кряк! | нет | Ну, Кряк! |\n", encoding="utf-8")
        for text in (None, "pii\tкряк\n"):  # no file; a file without swearing rules
            if text:
                WORDS.write_text(text, encoding="utf-8")
            try:
                clean()
                raise AssertionError("no word list must be a refusal")
            except SystemExit:
                pass
        WORDS.write_text("mat\tкряк\\w*\n", encoding="utf-8")
        clean()
        clean()  # a second run changes nothing
        got = json.loads(SHEET.read_text(encoding="utf-8"))[0]["sources"]
        assert [(s["caption"], s.get("caption_dirty"), s["caption_old"]) for s in got] == \
            [("", "Ну, Кряк!", "кряк"), ("чисто", None, "кряк")]
        assert COMPARE.read_text(encoding="utf-8") == "| 1 | Ну, Кряк! | нет | без подписи |\n"
        before = json.loads(SHEET.with_name("sheet.before_clean.json").read_text(encoding="utf-8"))
        assert before[0]["sources"] == src
    SHEET, COMPARE, WORDS = real


def selftest(_a) -> None:
    clip = {"caption": "c", "reason": "r"}  # as pass 2 answers now: no hook line
    a = {"run": {"run": "A", "model": "m1"}, "clips": [{"s": 10.0, "e": 40.0, "score": s, **clip} for s in range(12)]}
    b = {"run": {"run": "A", "model": "m2"}, "clips": [{"s": 11.5, "e": 39.0, "score": 70, **clip},
                                                       {"s": 14.0, "e": 40.0, "score": 60, **clip}]}
    a["clips"] = [{**c, "s": 100.0 * k, "e": 100.0 * k + 30} for k, c in enumerate(a["clips"])]
    b["clips"][0].update(s=1101.5, e=1129.0)  # within 2 s of the best clip of the first run
    b["clips"][1].update(s=1104.0, e=1130.0)  # 4 s off at the start: a separate item
    items = merge([a, b])
    assert len(items) == TOP + 1, len(items)  # 10 best of the first run, one shared, one new
    assert [len(i["sources"]) for i in items if i["s"] == 1100.0] == [2]
    assert not any("hook" in s for i in items for s in i["sources"])

    def two(name: str, *clips) -> dict:
        return {"run": {"run": name, "model": "m"}, "clips": [{"s": s, "e": e, "score": 80, **clip} for s, e in clips]}
    pair = [two("old", (0.0, 30.0), (100.0, 160.0), (200.0, 230.0)), two("new", (3.0, 27.0), (120.0, 170.0), (203.1, 230.0), (400.0, 430.0))]
    items, common = differing(pair, "К1-З5")
    assert common == 1 and len(items) == 5 and items == differing(pair, "К1-З5")[0]  # 3 s apart is one clip, 3.1 is not
    at = [i["s"] for i in items]
    assert abs(at.index(100.0) - at.index(120.0)) > 1 and abs(at.index(200.0) - at.index(203.1)) > 1, at
    assert tally([{**i, "id": str(n)} for n, i in enumerate(items)], {str(n): {"ok": i["s"] > 110} for n, i in enumerate(items)}) == {"old": (1, 2), "new": (3, 3)}
    assert "Без фамилии стримера" in run.RECAP and run.RECAP.count("Ответь только JSON") == 1  # the shared caption rules

    selftest_marks()
    selftest_recaption()
    print("selftest ok")


def selftest_marks() -> None:
    """Old marks stay readable and untouched, new ones are written whole, rated cards are skipped."""
    global SHEET, RATINGS, MODEL
    old = {"a": {"ok": True, "bounds": "end", "captions": {"0": False}, "why": "w"}, "b": {"ok": False, "why": "x"},
           "c": {"why": "no verdict yet"}}
    src = [{"run": "A", "model": m, "score": 90, "hook": f"h{n}", "caption": "c", "reason": "r"} for n, m in enumerate(("m1", "m2"))]
    sheet = [{"id": i, "rec": "К1-З2", "s": 0.0, "e": 30.0, "sources": src[:n]} for i, n in (("a", 1), ("b", 1), ("c", 2), ("d", 2))]
    real = SHEET, RATINGS
    with tempfile.TemporaryDirectory() as tmp:
        SHEET, RATINGS = Path(tmp) / "sheet.json", Path(tmp) / "ratings.json"
        SHEET.write_text(json.dumps(sheet), encoding="utf-8")
        RATINGS.write_text(json.dumps(old), encoding="utf-8")
        srv = swipe.server(0, FORM, page_cards, answers, save, media)
        threading.Thread(target=srv.serve_forever, daemon=True).start()
        url = f"http://127.0.0.1:{srv.server_address[1]}"

        def post(body: dict, **headers) -> int:
            try:
                return urllib.request.urlopen(urllib.request.Request(url + "/rate", json.dumps(body).encode(), headers)).status
            except urllib.error.HTTPError as e:
                return e.code

        raw = urllib.request.urlopen(url + "/items").read().decode()
        got = json.loads(raw)
        assert not any(w in raw for w in ("model", "score", "reason", "m1", '"run"')), "the page must stay blind"
        assert [i["id"] for i in got["items"]] == list("abcd") and set(got["marks"]) == {"a", "b"}  # "c": no verdict
        assert got["marks"]["a"] == {"ok": True, "bounds": ["end"], "good": [], "bad": [], "cap": False, "other": "w"}
        assert post({"id": "c", "answer": {"ok": False, "bad": ["no_end"], "good": ["funny"], "bounds": ["end", "start_early"], "cap": True}}) == 200
        assert post({"id": "zz", "answer": {"ok": True}}) == 400 and post({"id": "d", "answer": {"ok": True}}, **{"Sec-Fetch-Site": "cross-site"}) == 403
        now = json.loads(RATINGS.read_text(encoding="utf-8"))
        assert now["a"] == old["a"] and now["b"] == old["b"], "marks of other clips are not rewritten"
        assert now["c"] == {"why": "no verdict yet", "ok": False, "tags": ["funny", "no_end"], "bounds": ["start_early", "end"], "captions": {"0": True, "1": True}}
        back = json.loads(urllib.request.urlopen(url + "/items").read())["marks"]["c"]  # both groups come back
        assert back["bounds"] == ["start_early", "end"]
        assert (back["good"], back["bad"]) == (["funny"], ["no_end"]) and not any("when" in g for g in FORM["groups"])
        backup = RATINGS.with_name("ratings.before_swipe.json")
        assert post({"id": "d", "answer": {"ok": True}}, Host="evil.example:80") == 403
        assert json.loads(backup.read_text(encoding="utf-8")) == old and not RATINGS.with_suffix(".tmp").exists()
        # back to an old mark, only the verdict changed: captions and why stay, the old string becomes a list
        old_mark = {"ok": True, "bounds": "both", "captions": {"0": False}, "why": "w"}
        assert to_answer(old_mark, [0])["bounds"] == ["start", "end"]
        assert to_mark(old_mark, {"ok": False, "bounds": ["start", "end"]}, [0]) == \
            {"ok": False, "bounds": ["start", "end"], "captions": {"0": False}, "why": "w", "tags": []}
        assert to_mark(old_mark, {"ok": True}, [0])["bounds"] == "both"  # not asked: stays as it was
        assert "bounds" not in to_mark(old_mark, {"ok": True, "bounds": []}, [0])
        RATINGS = RATINGS.with_name("trial.json")  # serve --ratings: the backup goes by the file's name
        swipe.write_json(RATINGS, old)
        save("a", {"ok": False})
        assert RATINGS.with_name("trial.before_swipe.json").exists() and json.loads(backup.read_text(encoding="utf-8")) == old
        RATINGS = RATINGS.with_name("ratings.json")
        MODEL = "m2"  # only the clips of this model, and only its caption gets the answer
        assert [(c["id"], c["lines"]) for c in page_cards()] == [("c", [["", "c"]]), ("d", [["", "c"]])]
        assert post({"id": "d", "answer": {"ok": True, "cap": False}}) == 200 and post({"id": "a", "answer": {"ok": True}}) == 400
        now = json.loads(RATINGS.read_text(encoding="utf-8"))
        assert now["d"] == {"ok": True, "tags": [], "captions": {"1": False}} and json.loads(backup.read_text(encoding="utf-8")) == old
        MODEL = None
        srv.shutdown()
    SHEET, RATINGS = real
    if shutil.which("node"):  # the page starts from the first card without an answer
        js = next(line for line in swipe.PAGE.splitlines() if line.startswith("const firstFree"))
        out = subprocess.run(["node", "-e", js + "console.log(firstFree([{id:'a'},{id:'b'},{id:'c'}], {a:{}, c:{}}), firstFree([{id:'a'}], {a:{}}))"],
                             capture_output=True, text=True, check=True).stdout.split()
        assert out == ["1", "-1"], out


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--dir", help="folder of a sheet of its own instead of check07 (a trial run)")
    sub = ap.add_subparsers(dest="cmd", required=True)
    for name, fn in (("build", build), ("versus", versus), ("verdict", verdict), ("serve", serve), ("recaption", recaption), ("selftest", selftest)):
        sub.add_parser(name).set_defaults(fn=fn)
    sub.choices["build"].add_argument("recs", nargs="+")
    sub.choices["versus"].add_argument("recs", nargs="+")
    sub.choices["versus"].add_argument("--count", action="store_true")
    sub.choices["serve"].add_argument("--model", choices=list(MODELS))
    sub.choices["serve"].add_argument("--ratings", help="another marks file (trying the page on a copy)")
    sub.choices["serve"].add_argument("--port", type=int, default=PORT)
    sub.choices["serve"].add_argument("--need-bounds", action="store_true", help="no next clip without an answer about the borders")
    sub.choices["recaption"].add_argument("--card", default=str(CARD), help="the channel card; its text stays out of the repository")
    sub.choices["recaption"].add_argument("--clean", action="store_true", help="only check the captions already there, no model")
    sub.choices["recaption"].add_argument("--port", type=int, default=run.PORT, help="port of the model server")
    args = ap.parse_args()
    if args.dir:
        if args.cmd == "recaption":  # its journal and its table of old and new captions belong to the main sheet
            sys.exit("recaption works on the main sheet only")
        OUT = Path(args.dir)
        SHEET, RATINGS = OUT / "sheet.json", OUT / "ratings.json"
    elif args.cmd in ("versus", "verdict"):
        sys.exit("name the folder of the comparison with --dir")
    low_priority()
    args.fn(args)
