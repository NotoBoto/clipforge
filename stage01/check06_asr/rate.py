"""Check 6: the user's marks on a page (common/swipe.py) instead of the columns of sheet.csv.

  python rate.py serve [--port N] [--ratings FILE]   30 cards "a fragment and one text under it" (right: the meaning
                                                     is kept, left: distorted), then 4 clips with word subtitles
                                                     (right: the highlighted word is the spoken one)
  python rate.py count [--ratings FILE]              marks per model
  python rate.py selftest

The page does not name the model: the three texts of a fragment go in a fixed random order, the subtitle clips too.
Marks: check06/samples/ratings.json, {"frag_01.mp4 <variant>": {"ok": true|false, "other": "text"},
"subs_01_<model>.mp4": {...}}; "ok" of a text: the meaning is kept; of a subtitle clip: the highlight fits.
"""
import argparse
import json
import random
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from common import swipe  # noqa: E402
from common.paths import DATA  # noqa: E402

SAMPLES = DATA / "check06" / "samples"
RATINGS = SAMPLES / "ratings.json"
FORM = {"title": "Речь: текст и подсветка слов", "right": "Смысл передан", "left": "Искажён", "groups": [],
        "closed": "{g}: всё оценено, можно остановиться", "more": "Дальше: подсветка слов"}


def items() -> dict:
    """Card id -> (key in the marks, the card). Only the card goes to the page."""
    rows = swipe.read_csv(SAMPLES / "sheet.csv")
    texts = [i for i, h in enumerate(rows[0]) if h.startswith("текст ")]
    # shortcut: marks written into the csv by hand are not read, the sheet was given out empty; read them here if that changes
    if any(c.strip() for r in rows[1:] for i, c in enumerate(r) if i > 4 and i not in texts):
        sys.exit("sheet.csv has marks made by hand: the page would not see them")
    out = {}
    for r in rows[1:]:
        order = texts[:]
        random.Random(r[1]).shuffle(order)  # blind: the place of a text says nothing about its model
        for k, i in enumerate(order):
            out[f"{r[1][:-4]}_{k}"] = (f"{r[1]} {rows[0][i][6:]}", {
                "group": "Тексты", "video": True, "note": f"фрагмент {r[0]}, текст {k + 1} из {len(order)}",
                "lines": [["", r[i].strip() or "(пусто: текста для этого фрагмента нет)"]]})
    rnd = random.Random(6)
    for k, p in enumerate(sorted(sorted(SAMPLES.glob("subs_*.mp4")), key=lambda p: (p.name[:7], rnd.random()))):
        out[f"subs_{k}"] = (p.name, {"group": "Подсветка слов", "video": True, "right": "Подсветка совпадает",
                                     "left": "Не совпадает", "lines": [["", "Подсвеченное слово совпадает с произносимым?"]]})
    return out


def marks() -> dict:
    return json.loads(RATINGS.read_text(encoding="utf-8")) if RATINGS.exists() else {}


def answers() -> dict:
    got = marks()
    return {cid: got[key] for cid, (key, _) in items().items() if key in got}


def save(cid: str, a: dict) -> None:
    if not isinstance(a.get("ok"), bool):
        raise ValueError("no verdict")
    got = marks()
    got[items()[cid][0]] = {"ok": a["ok"], "other": str(a.get("other", ""))}
    swipe.backup(RATINGS)
    swipe.write_json(RATINGS, got)


def tally(got: dict) -> dict:
    """What was rated -> [marked "right", rated]: per model for the texts, per clip for the subtitles."""
    out = {}
    for key, m in sorted(got.items()):
        n = out.setdefault(key.split(" ")[1] if " " in key else key, [0, 0])
        n[0] += m["ok"]
        n[1] += 1
    return out


def serve(a) -> None:
    swipe.serve(a.port, FORM, lambda: [{"id": cid, **card} for cid, (_, card) in items().items()], answers, save,
                lambda cid: SAMPLES / items()[cid][0].split(" ")[0])


def count(_a) -> None:
    for name, (yes, n) in tally(marks()).items():
        print(f"{name}: {yes} of {n}" + (" (the meaning is kept)" if not name.endswith(".mp4") else " (the highlight fits)"))


def selftest(_a) -> None:
    global SAMPLES, RATINGS
    real = SAMPLES, RATINGS
    with tempfile.TemporaryDirectory() as tmp:
        SAMPLES, RATINGS = Path(tmp), Path(tmp) / "ratings.json"
        try:
            head = ["№", "файл", "тип", "запись", "начало, с", "текст m1", "оценка m1", "текст m2", "оценка m2", "заметки"]
            swipe.write_csv(SAMPLES / "sheet.csv", [head, ["1", "frag_01.mp4", "разговор", "К1-З1", "30", "один", "", "", "", ""],
                                                    ["2", "frag_02.mp4", "крик", "К1-З2", "60", "три", "", "четыре", "", ""]])
            for name in ("subs_01_m1.mp4", "subs_01_m2.mp4"):
                (SAMPLES / name).touch()
            got = items()
            assert list(got) == ["frag_01_0", "frag_01_1", "frag_02_0", "frag_02_1", "subs_0", "subs_1"] and got == items()
            assert {key for key, _ in got.values()} == {"frag_01.mp4 m1", "frag_01.mp4 m2", "frag_02.mp4 m1", "frag_02.mp4 m2",
                                                        "subs_01_m1.mp4", "subs_01_m2.mp4"}
            assert not any(w in json.dumps([c for _, c in got.values()] + list(got)) for w in ("m1", "m2")), "the page must stay blind"
            assert {c["lines"][0][1] for cid, (_, c) in got.items() if cid.startswith("frag_01")} == {"один", "(пусто: текста для этого фрагмента нет)"}
            for cid in got:
                save(cid, {"ok": got[cid][0].endswith("m1") or got[cid][0].endswith("m1.mp4"), "other": "x"})
            assert set(answers()) == set(got) and answers()["subs_0"]["other"] == "x"
            assert tally(marks()) == {"m1": [2, 2], "m2": [0, 2], "subs_01_m1.mp4": [1, 1], "subs_01_m2.mp4": [0, 1]}
            assert (SAMPLES / "ratings.before_swipe.json").exists() and not (SAMPLES / "ratings.tmp").exists()
            try:
                save("subs_0", {})
                raise AssertionError("no verdict must not be saved")
            except ValueError:
                pass
        finally:
            SAMPLES, RATINGS = real
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=["serve", "count", "selftest"])
    ap.add_argument("--port", type=int, default=swipe.PORTS["asr"])
    ap.add_argument("--ratings", help="another marks file (trying the page on a copy)")
    args = ap.parse_args()
    RATINGS = Path(args.ratings) if args.ratings else RATINGS
    {"serve": serve, "count": count, "selftest": selftest}[args.cmd](args)
