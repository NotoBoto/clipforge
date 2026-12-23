"""Check 7: the blind rating sheet (plan/STAGE_01.md, 5.1). Clips never leave the data folder.

  python sheet.py build К1-З2 К1-З3      top clips of every run -> one shuffled list per recording, clips cut
                                         by ffmpeg; recordings go to the sheet in the order given
  python sheet.py serve [--model NAME]   the sheet on http://127.0.0.1:8707 (the page: common/swipe.py);
                                         marks go to check07/ratings.json; --model: only the clips this
                                         model picked (the page does not name it)
  python sheet.py selftest

Clips of different runs with the same borders (2 s each side) are one item; run, model and score
are not shown. ratings.json: {item id: {"ok": true|false, "bounds": one of BOUNDS or the older "both",
"captions": {"0": true|false, ...}, "tags": [codes of GOOD and BAD], "why": "text"}}; captions are
numbered as in sheet.json. Marks given before the tags have no "tags".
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
import urllib.error
import urllib.request
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from common import swipe  # noqa: E402
from common.paths import DATA  # noqa: E402
from run import MODELS, OUT, TOP, low_priority  # noqa: E402

SHEET, RATINGS = OUT / "sheet.json", OUT / "ratings.json"
PORT = 8707
SAME = 2.0  # seconds: clips of different runs closer than this on both sides are one clip
MODEL = None  # serve --model: only the clips of this model

GOOD = [["funny", "смешно"], ["emotion", "эмоция / реакция"], ["story", "интересная мысль или история"],
        ["game", "игровой момент"], ["complete", "законченный эпизод"]]
BAD = [["boring", "скучно / ничего не происходит"], ["context", "непонятно без контекста"],
       ["no_end", "нет завершения"], ["short", "слишком коротко"], ["long", "слишком длинно"],
       ["quality", "плохо слышно / видно"]]
# "start" and "end" keep the meaning of the first sheet (the start / the end is cut off)
BOUNDS = [["ok", "в порядке"], ["start_early", "начало раньше нужного"], ["start", "начало позже нужного"],
          ["end", "конец обрезан (нужно дольше)"], ["end_late", "конец затянут"]]
FORM = {"title": "Оценка моментов", "group": "Запись", "right": "Годится", "left": "Не годится",
        "closed": "Запись {g} закрыта, можно остановиться", "more": "Следующая запись",
        "groups": [{"key": "good", "title": "Что понравилось", "multi": True, "options": GOOD},
                   {"key": "bad", "title": "Что не понравилось", "multi": True, "options": BAD},
                   {"key": "bounds", "title": "Границы", "multi": False, "options": BOUNDS},
                   {"key": "cap", "title": "Подпись", "multi": False,
                    "options": [[True, "подходит"], [False, "не подходит"]]}]}


def merge(runs: list[dict]) -> list[dict]:
    """Top clips of every run of one recording -> items; same borders within SAME seconds are one item."""
    items = []
    for run in runs:
        for c in sorted(run["clips"], key=lambda c: -c["score"])[:TOP]:
            src = {"run": run["run"]["run"], "model": run["run"]["model"], "score": c["score"],
                   "hook": c["hook"], "caption": c["caption"], "reason": c["reason"]}
            same = next((i for i in items if abs(i["s"] - c["s"]) <= SAME and abs(i["e"] - c["e"]) <= SAME), None)
            if same:
                same["sources"].append(src)
            else:
                items.append({"s": c["s"], "e": c["e"], "sources": [src]})
    return items


def build(a) -> None:
    sheet = []
    for rec in a.recs:
        folder = OUT / rec
        runs = [json.loads(p.read_text(encoding="utf-8")) for p in sorted(folder.glob("*.json")) if "first" not in p.name]
        items = merge(runs)
        random.Random(rec).shuffle(items)  # blind: the order says nothing about run or score
        video = DATA / "check05" / rec / f"{rec}_full.mp4"
        for it in items:
            it["rec"] = rec
            it["id"] = hashlib.sha1(f"{rec}|{it['s']}|{it['e']}".encode()).hexdigest()[:10]
            clip = folder / "clips" / f"{it['id']}.mp4"
            if not clip.exists():
                clip.parent.mkdir(exist_ok=True)
                # re-encoded, not stream copy: a copy starts at a key frame and the borders are what is rated
                part = clip.with_suffix(".part.mp4")  # a clip cut halfway must not pass for a finished one
                subprocess.run(["ffmpeg", "-v", "error", "-y", "-ss", str(it["s"]), "-to", str(it["e"]),
                                "-i", str(video), "-vf", "scale=-2:720", "-c:v", "libx264", "-preset", "veryfast",
                                "-crf", "23", "-c:a", "aac", "-movflags", "+faststart", str(part)], check=True)
                part.replace(clip)
        sheet += items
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


def to_answer(mark: dict, shown: list[int]) -> dict:
    """A mark of ratings.json -> an answer of the page (common/swipe.py)."""
    a = {k: mark[k] for k in ("ok", "bounds") if k in mark}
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
    if a.get("bounds") in [b[0] for b in BOUNDS] + ["both"]:
        mark["bounds"] = a["bounds"]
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
             "lines": [[c["sources"][k]["hook"], c["sources"][k]["caption"]] for k in c["shown"]]} for c in cards()]


def media(cid: str) -> Path:
    rec = next(c["rec"] for c in cards() if c["id"] == cid)
    return OUT / rec / "clips" / f"{cid}.mp4"


def serve(a) -> None:
    global MODEL, RATINGS
    MODEL, RATINGS = a.model, Path(a.ratings) if a.ratings else RATINGS
    swipe.serve(a.port, FORM, page_cards, answers, save, media)


def selftest(_a) -> None:
    clip = {"hook": "h", "caption": "c", "reason": "r"}
    a = {"run": {"run": "A", "model": "m1"}, "clips": [{"s": 10.0, "e": 40.0, "score": s, **clip} for s in range(12)]}
    b = {"run": {"run": "A", "model": "m2"}, "clips": [{"s": 11.5, "e": 39.0, "score": 70, **clip},
                                                       {"s": 14.0, "e": 40.0, "score": 60, **clip}]}
    a["clips"] = [{**c, "s": 100.0 * k, "e": 100.0 * k + 30} for k, c in enumerate(a["clips"])]
    b["clips"][0].update(s=1101.5, e=1129.0)  # within 2 s of the best clip of the first run
    b["clips"][1].update(s=1104.0, e=1130.0)  # 4 s off at the start: a separate item
    items = merge([a, b])
    assert len(items) == TOP + 1, len(items)  # 10 best of the first run, one shared, one new
    assert [len(i["sources"]) for i in items if i["s"] == 1100.0] == [2]


    selftest_marks()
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
        assert got["marks"]["a"] == {"ok": True, "bounds": "end", "good": [], "bad": [], "cap": False, "other": "w"}
        assert post({"id": "c", "answer": {"ok": False, "bad": ["no_end"], "good": ["funny"], "bounds": "end_late", "cap": True}}) == 200
        assert post({"id": "zz", "answer": {"ok": True}}) == 400 and post({"id": "d", "answer": {"ok": True}}, **{"Sec-Fetch-Site": "cross-site"}) == 403
        now = json.loads(RATINGS.read_text(encoding="utf-8"))
        assert now["a"] == old["a"] and now["b"] == old["b"], "marks of other clips are not rewritten"
        assert now["c"] == {"why": "no verdict yet", "ok": False, "tags": ["funny", "no_end"], "bounds": "end_late", "captions": {"0": True, "1": True}}
        back = json.loads(urllib.request.urlopen(url + "/items").read())["marks"]["c"]  # both groups come back
        assert (back["good"], back["bad"]) == (["funny"], ["no_end"]) and not any("when" in g for g in FORM["groups"])
        backup = RATINGS.with_name("ratings.before_swipe.json")
        assert post({"id": "d", "answer": {"ok": True}}, Host="evil.example:80") == 403
        assert json.loads(backup.read_text(encoding="utf-8")) == old and not RATINGS.with_suffix(".tmp").exists()
        # back to an old mark, only the verdict changed: bounds, captions and why stay, the older "both" is kept
        assert to_mark({"ok": True, "bounds": "both", "captions": {"0": False}, "why": "w"}, {"ok": False, "bounds": "both"}, [0]) == \
            {"ok": False, "bounds": "both", "captions": {"0": False}, "why": "w", "tags": []}
        RATINGS = RATINGS.with_name("trial.json")  # serve --ratings: the backup goes by the file's name
        swipe.write_json(RATINGS, old)
        save("a", {"ok": False})
        assert RATINGS.with_name("trial.before_swipe.json").exists() and json.loads(backup.read_text(encoding="utf-8")) == old
        RATINGS = RATINGS.with_name("ratings.json")
        MODEL = "m2"  # only the clips of this model, and only its caption gets the answer
        assert [(c["id"], c["lines"]) for c in page_cards()] == [("c", [["h1", "c"]]), ("d", [["h1", "c"]])]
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
    sub = ap.add_subparsers(dest="cmd", required=True)
    for name, fn in (("build", build), ("serve", serve), ("selftest", selftest)):
        sub.add_parser(name).set_defaults(fn=fn)
    sub.choices["build"].add_argument("recs", nargs="+")
    sub.choices["serve"].add_argument("--model", choices=list(MODELS))
    sub.choices["serve"].add_argument("--ratings", help="another marks file (trying the page on a copy)")
    sub.choices["serve"].add_argument("--port", type=int, default=PORT)
    args = ap.parse_args()
    low_priority()
    args.fn(args)
