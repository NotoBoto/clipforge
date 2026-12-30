"""SEL-12, step 2: the swipe page for the clips of the new ten that have no mark, and the count with the answers.

  python tools/stage02/rate_select.py           cuts the clips (first time) and serves http://127.0.0.1:8732
  python tools/stage02/rate_select.py count     the count of select_dozens.py with these answers
  python tools/stage02/rate_select.py selftest
  --dir FOLDER   another folder of the page (a copy for trying); --run FOLDER: the data folder of select_run.cs

The page is that of the reference set: the question, the buttons and the cut of the clip are sheet.py of check 7.
Blind: the page gets no recording, score or count of good clips, and the order is mixed.
"""
import argparse
import json
import random
import sqlite3
from pathlib import Path

import select_dozens as sd  # puts stage01/check07_moments on the path
import sheet  # noqa: E402
from common import swipe  # noqa: E402

DEV = Path(r"C:\dev\clipforge-data\data\app-dev")
PORT = 8732  # 8731 is camera_page.py, 8733 the page of donations
FORM = {**sheet.FORM, "group": ""}


def build(run: Path) -> None:
    base = sqlite3.connect(f"{(run / 'clipforge.db').as_uri()}?mode=ro", uri=True)
    items = []
    for n, _, lists, marks in sd.dozens(run):
        for c in sd.unrated(lists, marks):
            row = base.execute("SELECT caption FROM clips WHERE recording_id = ? AND start_s = ? AND end_s = ?", (str(n), c["s"], c["e"])).fetchone()
            # a clip of the former ten only has no caption here
            items.append({"rec": f"К1-З{n}", "s": c["s"], "e": c["e"], "sources": [{"model": None, "caption": (row and row[0]) or ""}]})
    random.Random("SEL-12").shuffle(items)
    sheet.low_priority()  # ffmpeg inherits it
    for i in items:
        (sheet.OUT / i["rec"]).mkdir(exist_ok=True)
        sheet.cut(i)
    swipe.write_json(sheet.SHEET, items)  # last: a stop halfway goes on at the next start
    print(f"{len(items)} clips")


def cards() -> list[dict]:
    return [{**c, "group": "Клипы"} for c in sheet.page_cards()]  # the group of sheet.py is the recording


def media(cid: str) -> Path:
    return sheet.OUT / next(c["rec"] for c in sheet.cards() if c["id"] == cid) / "clips" / f"{cid}.mp4"


def use(folder: Path) -> None:
    sheet.OUT, sheet.SHEET, sheet.RATINGS = folder, folder / "sheet.json", folder / "answers.json"


def own() -> list[dict]:
    marks = json.loads(sheet.RATINGS.read_text(encoding="utf-8")) if sheet.RATINGS.exists() else {}
    return [{"rec": c["rec"], "s": c["s"], "e": c["e"], "good": marks[c["id"]]["ok"]} for c in sheet.cards() if c["id"] in marks]


def selftest() -> None:
    import tempfile
    with tempfile.TemporaryDirectory() as tmp:
        use(Path(tmp))
        swipe.write_json(sheet.SHEET, [{"id": "a", "rec": "К1-З1", "s": 1.0, "e": 30.0, "sources": [{"model": None, "caption": "x"}]}])
        assert own() == []
        sheet.save("a", {"ok": True, "good": ["funny"], "cap": True})
        sheet.save("a", {"ok": False, "bad": ["boring"]})
        assert own() == [{"rec": "К1-З1", "s": 1.0, "e": 30.0, "good": False}]
        assert cards() == [{"id": "a", "group": "Клипы", "video": True, "note": "29 с", "lines": [["", "x"]]}], cards()
        assert sd.marked({"s": 1.0, "e": 30.0}, [{"s": 1.0, "e": 30.0, "good": True}], own()) == "good"  # the reference set wins
        assert media("a") == Path(tmp) / "К1-З1" / "clips" / "a.mp4"
    lists = {"new": [{"s": 0, "e": 30}, {"s": 100, "e": 130}], "old": [{"s": 1, "e": 30}]}
    assert sd.unrated(lists, {"new": ["none", "good"], "old": ["none"]}) == [{"s": 0, "e": 30}]
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", nargs="?", default="serve", choices=["serve", "count", "selftest"])
    ap.add_argument("--dir", type=Path, default=DEV / "rate_select")
    ap.add_argument("--run", type=Path, default=DEV / "select_2612")
    a = ap.parse_args()
    if a.cmd == "selftest":
        selftest()
    else:
        use(a.dir.resolve())
        if not sheet.SHEET.exists():
            if a.cmd == "count":
                raise SystemExit(f"no page in {a.dir} yet")
            a.dir.mkdir(parents=True, exist_ok=True)
            build(a.run.resolve())
        if a.cmd == "count":
            sd.main(a.run.resolve(), own())
        else:
            swipe.serve(PORT, FORM, cards, sheet.answers, sheet.save, media)
