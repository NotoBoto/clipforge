"""Check 9: the user's marks of the trial vertical clips on a page (common/swipe.py) instead of the csv sheet.

  python rate.py serve [--port N] [--ratings FILE]   15 clips: right - the layout is good, left - it is not;
                                                     then ready answers: what is liked, what is not
  python rate.py count [--ratings FILE]
  python rate.py selftest

Needs no OpenCV: any python. Marks: check09/ratings.json, {"09_01.mp4": {"ok": true|false, "good": [codes of GOOD],
"bad": [codes of BAD], "other": "text"}}. What the program took the scenes for is not shown.
"""
import argparse
import json
import sys
import tempfile
from collections import Counter
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from common import swipe  # noqa: E402
from common.paths import DATA  # noqa: E402

OUT = DATA / "check09"
RATINGS = OUT / "ratings.json"
GOOD = [["face", "лицо в кадре целиком"], ["screen", "экран виден и читается"], ["switch", "смена раскладки к месту"]]
# what broke in the session's own look at the frames (docs/stage01/09_frame.md)
BAD = [["face_cut", "лицо обрезано или не в кадре"], ["screen_cut", "экран обрезан: текст или картинка срезаны"],
       ["wrong_scene", "раскладка не для этой сцены"], ["overlay_cut", "наложение срезано краем (донат, баннер)"],
       ["switch_bad", "смена раскладки не вовремя"], ["jump", "вырез прыгает"]]
# both questions after any verdict (the user, 23.12.2026)
FORM = {"title": "Раскладка кадра", "group": "Запись", "right": "Раскладка годится", "left": "Не годится",
        "groups": [{"key": "good", "title": "Что понравилось", "multi": True, "options": GOOD},
                   {"key": "bad", "title": "Что не понравилось", "multi": True, "options": BAD}]}


def cards() -> list[dict]:
    rows = swipe.read_csv(OUT / "оценка_раскладки.csv")[1:]
    # shortcut: marks written into the csv by hand are not read, the sheet was given out empty; read them here if that changes
    if any(c.strip() for r in rows for c in r[5:]):
        sys.exit("оценка_раскладки.csv has marks made by hand: the page would not see them")
    return [{"id": r[0][:-4], "group": r[1], "video": True} for r in rows]


def marks() -> dict:
    return json.loads(RATINGS.read_text(encoding="utf-8")) if RATINGS.exists() else {}


def answers() -> dict:
    return {name[:-4]: m for name, m in marks().items()}


def save(cid: str, a: dict) -> None:
    if not isinstance(a.get("ok"), bool):
        raise ValueError("no verdict")
    got = marks()
    got[cid + ".mp4"] = {"ok": a["ok"], **{k: [c for c in a.get(k, []) if c in dict(known)] for k, known in (("good", GOOD), ("bad", BAD))},
                         "other": str(a.get("other", ""))}
    swipe.backup(RATINGS)
    swipe.write_json(RATINGS, got)


def serve(a) -> None:
    swipe.serve(a.port, FORM, cards, answers, save, lambda cid: OUT / "clips" / f"{cid}.mp4")


def count(_a) -> None:
    got = marks()
    print(f"rated {len(got)}, the layout is good: {sum(m['ok'] for m in got.values())}")
    for k in ("good", "bad"):
        print(f"  {k}: " + ", ".join(f"{c} {n}" for c, n in Counter(c for m in got.values() for c in m[k]).most_common()))


def selftest(_a) -> None:
    global OUT, RATINGS
    real = OUT, RATINGS
    with tempfile.TemporaryDirectory() as tmp:
        OUT, RATINGS = Path(tmp), Path(tmp) / "ratings.json"
        try:
            head = ["клип", "запись", "начало, с", "длина, с", "сцены (программа)", "раскладка верная (да/нет)", "что не так"]
            swipe.write_csv(OUT / "оценка_раскладки.csv", [head, ["09_01.mp4", "К1-З2", "360", "30", "face -> split", "", ""],
                                                           ["09_02.mp4", "К1-З3", "90", "30", "split", "", ""]])
            assert cards() == [{"id": "09_01", "group": "К1-З2", "video": True}, {"id": "09_02", "group": "К1-З3", "video": True}]
            swipe.write_json(RATINGS, {"09_01.mp4": {"ok": True, "good": [], "bad": [], "other": "old"}})
            save("09_02", {"ok": False, "good": ["face"], "bad": ["jump", "zz"], "other": "x"})
            assert marks() == {"09_01.mp4": {"ok": True, "good": [], "bad": [], "other": "old"},
                               "09_02.mp4": {"ok": False, "good": ["face"], "bad": ["jump"], "other": "x"}}
            assert answers()["09_02"]["bad"] == ["jump"] and len(marks()) == 2
            assert json.loads((OUT / "ratings.before_swipe.json").read_text(encoding="utf-8")) == {"09_01.mp4": {"ok": True, "good": [], "bad": [], "other": "old"}}
            try:
                save("09_01", {"good": ["face"]})
                raise AssertionError("no verdict must not be saved")
            except ValueError:
                pass
            assert not any("when" in g for g in FORM["groups"])
        finally:
            OUT, RATINGS = real
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=["serve", "count", "selftest"])
    ap.add_argument("--port", type=int, default=swipe.PORTS["frame"])
    ap.add_argument("--ratings", help="another marks file (trying the page on a copy)")
    args = ap.parse_args()
    RATINGS = Path(args.ratings) if args.ratings else RATINGS
    {"serve": serve, "count": count, "selftest": selftest}[args.cmd](args)
