"""END-1, END-2: the swipe page for the ready clips of the first run of the whole way (session 2.14), and the count.

  python tools/stage02/rate_clips.py           serves http://127.0.0.1:8734, this PC only; Ctrl+C to stop
  python tools/stage02/rate_clips.py count     the numbers for docs/measurements.md; none of them until every clip is rated
  python tools/stage02/rate_clips.py selftest
  --run FOLDER   another data folder of the run (a copy for trying); the answers lie in it, rate_clips/answers.json

The base, the sheets and the clips are only read. Blind: the page gets no score, reason or recording, and the order is mixed.
An answer belongs to the id of a clip, not to its picture: run count before the clips are rendered again or deleted.
"""
import argparse
import json
import random
import sqlite3
import sys
from contextlib import closing
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "stage01"))
from common import swipe  # noqa: E402
from common.paths import BASE  # noqa: E402

PORT = 8734  # 8731-8733 are the other pages of stage 2
WRONG = [["moment", "скучный момент"], ["start", "плохо начат"], ["end", "обрезан или плохо закончен"], ["subtitles", "субтитры"],
         ["sound", "звук"], ["caption", "подпись"], ["words", "чужие слова"]]
FRAME = [["not_face", "рисунок или картинка вместо лица"], ["no_streamer", "стримера нет в кадре"], ["jump", "кадр дёргается"],
         ["screen_cut", "экран срезан, важное потеряно"]]  # the kinds of LAY-8
# both questions after either verdict: a clip worth posting may have a fault in the frame too
FORM = {"title": "Клипы", "group": "", "right": "да", "left": "нет",
        "groups": [{"key": "wrong", "title": "Что не так, по желанию", "multi": True, "options": WRONG},
                   {"key": "frame", "title": "Кадр, по желанию", "multi": True, "options": FRAME}]}


def clips(run: Path) -> dict[str, dict]:
    with closing(sqlite3.connect(f"{(run / 'clipforge.db').as_uri()}?mode=ro", uri=True)) as base:
        rows = base.execute("SELECT id, caption, video_path, sheet_path FROM clips WHERE file_deleted_at IS NULL ORDER BY id").fetchall()
    random.Random("END-1").shuffle(rows)  # by id and a fixed seed: the same order at every start
    return {cid: {"caption": caption, "video": run / video, "sheet": run / sheet} for cid, caption, video, sheet in rows}


def cards(found: dict[str, dict]) -> list[dict]:
    return [{"id": cid, "group": "Клип", "video": True, "note": "проверку безопасности не проходил",  # SAFE-1
             "lines": [["Выложили бы такой клип?", ""], ["Подпись:", c["caption"] or "(пустая)"]]} for cid, c in found.items()]


def answers(run: Path) -> dict:
    path = run / "rate_clips" / "answers.json"
    return json.loads(path.read_text(encoding="utf-8")) if path.exists() else {}


def save(run: Path, cid: str, a: dict) -> None:
    if not isinstance(a.get("ok"), bool):
        raise ValueError("no verdict")
    path = run / "rate_clips" / "answers.json"
    path.parent.mkdir(exist_ok=True)
    swipe.write_json(path, {**answers(run), cid: {"ok": a["ok"], **{g["key"]: a.get(g["key"], []) for g in FORM["groups"]}, "other": a.get("other", "")}})


def cropped(sheet: Path) -> bool:
    """The screen under the camera is cut out of the wide picture (LAY-6); a screen without a camera is shown whole."""
    made = json.loads(sheet.read_text(encoding="utf-8"))
    return made["style"]["wide_screen"] == "crop" and any(s["kind"] == "screen_cam" for s in made["scenes"])


def count(run: Path) -> list[str]:
    with closing(sqlite3.connect(f"{(run / 'clipforge.db').as_uri()}?mode=ro", uri=True)) as base:
        recordings = base.execute("SELECT count(DISTINCT recording_id) FROM clips WHERE file_deleted_at IS NULL").fetchone()[0]
    if recordings > 1:
        raise SystemExit(f"clips of {recordings} recordings: the count is for one (END-1)")
    found, got = clips(run), answers(run)
    left = sum(cid not in got for cid in found)
    if left or not found:
        return [f"clips {len(found)}, not rated yet {left}: the numbers come when all are rated"]
    marks = [got[cid] for cid in found]
    lines = [f"would post: {sum(m['ok'] for m in marks)} of {len(found)}"]
    for key, options in (("wrong", WRONG), ("frame", FRAME)):
        lines.append(f"{key}: " + ", ".join(f"{code} {sum(code in m[key] for m in marks)}" for code, _ in options))
    lines.append(f"clips with any fault of the frame: {sum(bool(m['frame']) for m in marks)} of {len(found)}")
    screens = [cid for cid, c in found.items() if cropped(c["sheet"])]
    # shortcut: the mark is for the clip, not the scene; look at the clip by eye if its other scenes could be meant
    lines.append(f"clips with a cropped wide screen: {len(screens)}, of them something important is lost: {sum('screen_cut' in got[cid]['frame'] for cid in screens)}")
    lines.append(f"with a text in \"other\": {sum(bool(m['other']) for m in marks)}, see answers.json")
    return lines


def selftest() -> None:
    import tempfile
    with tempfile.TemporaryDirectory() as tmp:
        run = Path(tmp)
        with closing(sqlite3.connect(run / "clipforge.db")) as base:
            base.execute("CREATE TABLE clips (id, caption, video_path, sheet_path, file_deleted_at, score, recording_id)")
            base.executemany("INSERT INTO clips VALUES (?, ?, ?, ?, ?, 77, 1)", [(c, "" if c == "a" else f"cap {c}", f"clips\\{c}.mp4", f"{c}.json", None) for c in "abc"]
                             + [("gone", "x", "x", "x", "2026-12-30")])
            base.commit()
        for c, kind in (("a", "screen_cam"), ("b", "screen"), ("c", "screen_cam")):
            swipe.write_json(run / f"{c}.json", {"style": {"wide_screen": "crop"}, "scenes": [{"kind": "face"}, {"kind": kind}]})
        found = clips(run)
        assert sorted(found) == ["a", "b", "c"] and list(found) == list(clips(run))
        page = cards(found)
        assert "77" not in json.dumps(page) and all(c["note"] for c in page)
        assert next(c for c in page if c["id"] == "a")["lines"][1] == ["Подпись:", "(пустая)"]
        save(run, "a", {"ok": True})
        save(run, "a", {"ok": False, "wrong": ["moment", "end"], "frame": ["screen_cut"], "other": "x"})  # the later answer wins
        save(run, "b", {"ok": True, "frame": ["screen_cut"]})
        assert count(run) == ["clips 3, not rated yet 1: the numbers come when all are rated"]
        try:
            save(run, "c", {"wrong": ["moment"]})
            raise AssertionError("no verdict must not be saved")
        except ValueError:
            pass
        save(run, "c", {"ok": True})
        assert count(run) == ["would post: 2 of 3", "wrong: moment 1, start 0, end 1, subtitles 0, sound 0, caption 0, words 0",
                              "frame: not_face 0, no_streamer 0, jump 0, screen_cut 2", "clips with any fault of the frame: 2 of 3",
                              "clips with a cropped wide screen: 2, of them something important is lost: 1", 'with a text in "other": 1, see answers.json'], count(run)
        swipe.write_json(run / "a.json", {"style": {"wide_screen": "whole"}, "scenes": [{"kind": "screen_cam"}]})
        assert "clips with a cropped wide screen: 1, of them something important is lost: 0" in count(run)
        with closing(sqlite3.connect(run / "clipforge.db")) as base:
            base.execute("UPDATE clips SET recording_id = 2 WHERE id = 'c'")
            base.commit()
        try:
            count(run)
        except SystemExit as e:
            assert "2 recordings" in str(e)
        else:
            raise AssertionError("clips of two recordings must not be counted")
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", nargs="?", default="serve", choices=["serve", "count", "selftest"])
    ap.add_argument("--run", type=Path, default=BASE.parent / "app-dev" / "trial_210")
    a = ap.parse_args()
    folder = a.run.resolve()
    if a.cmd == "selftest":
        selftest()
    elif a.cmd == "count":
        print("\n".join(count(folder)))
    else:
        shown = clips(folder)
        if lost := [cid for cid, c in shown.items() if not c["video"].exists()]:
            raise SystemExit(f"no file of the clips: {lost}")
        swipe.serve(PORT, FORM, lambda: cards(shown), lambda: answers(folder), lambda cid, ans: save(folder, cid, ans), lambda cid: shown[cid]["video"])
