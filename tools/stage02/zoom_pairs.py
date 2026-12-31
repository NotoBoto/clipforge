"""END-3, REN-5: the trial of zooms on the face (session 2.15). It is kept as it was rated; the product has its own code by ZOOM-1...ZOOM-6.

  PY = C:\\dev\\clipforge-data\\tools\\worker-venv\\Scripts\\python.exe -X utf8    (mediapipe on the processor)
  PY tools/stage02/zoom_pairs.py make          finds the places, renders the clips again with zooms, puts them next to the old ones
  python tools/stage02/zoom_pairs.py           serves http://127.0.0.1:8735, this PC only; Ctrl+C to stop
  python tools/stage02/zoom_pairs.py count     the result by the rule below; nothing until every pair is rated
  python tools/stage02/zoom_pairs.py selftest
  --out FOLDER   another folder of the trial (a copy for trying the page); the answers lie in it, answers.json

The run of session 2.14 (--run) is only read. "Without" is the picture of its ready clip, "with" is rendered from the same edit list.

The rule of the count, written before the first render. Five clips, each in both ways of VARIANTS: 10 pairs. For each way
d = pairs where "with" was picked minus pairs where "without" was picked. d >= 2: the way is liked; d <= -2: disliked; between
them: no clear difference, clips stay without zooms. Both are liked: the one with the bigger d, equal - ask the user. This is
only a hint: five clips of one recording and one viewer; the decision is the user's word (plan/DECISIONS.md).
"""
import argparse
import json
import random
import sqlite3
import statistics
import subprocess
import sys
from contextlib import closing
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path[:0] = [str(ROOT / "stage01"), str(ROOT / "worker")]
from common import swipe  # noqa: E402
from common.paths import BASE  # noqa: E402

PORT = 8735  # 8731-8734 are the other pages of stage 2
TOOL = ROOT / "tools" / "stage02" / "montage.cs"
WIDTH, HEIGHT, FPS = 1080, 1920, 30  # of a clip
FRAME = (1920, 1080)  # of the recording
CLIPS = 5
FIRST = 1.0  # seconds at the start of a clip that are never zoomed: the usual frame is seen first
PAUSE = 0.7  # as in the subtitles: a longer pause ends a phrase
# When: from the start of a phrase to the end of the same or a later one, `shortest`..`longest` seconds, `apart` from the last zoom.
# How much: `zoom`. How: evenly over the whole time and `back` seconds back, or at once (back 0).
# The kinds and the size are of the order OpenShorts takes (its limits: 1.15 and 8 s); no code is taken from it.
VARIANTS = {"smooth": {"zoom": 1.12, "shortest": 3.0, "longest": 8.0, "apart": 6.0, "back": 0.6},
            "cut": {"zoom": 1.15, "shortest": 1.5, "longest": 5.0, "apart": 3.0, "back": 0.0}}
HEAD = (0.15, 0.35, 0.1)  # the head around the box of the detector: of its width at each side, of its height above and below
SEEN = 0.8  # part of the samples of a zoom in which the face must be found
FORM = {"title": "Два варианта клипа", "group": "", "sides": True, "tap": True, "groups": [
    {"key": "pick", "title": "Какой вариант лучше", "need": True, "options": [["left", "левый"], ["right", "правый"], ["same", "без разницы"]]}]}


def read(path: Path):
    return json.loads(path.read_text(encoding="utf-8"))


def phrases(words: list[dict]) -> list[tuple[float, float]]:
    found, start = [], None
    for i, w in enumerate(words):
        start = w["start"] if start is None else start
        if i + 1 == len(words) or w["text"].rstrip()[-1:] in (*".!?…",) or words[i + 1]["start"] - w["end"] > PAUSE:
            found.append((start, w["end"]))
            start = None
    return found


def stills(scenes: list[dict]) -> list[dict]:
    """Stretches where the crop of the face stands (LAY-9): a zoom lies inside one of them, so it never moves together with the crop."""
    found = []
    for s in scenes:
        if s["kind"] == "face":
            path = s.get("path") or [{"time": s["start"], "x": s["crop"]["x"]}]
            for a, b in zip(path, [*path[1:], None]):
                if b is None or a["x"] == b["x"]:
                    found.append({"start": max(a["time"], s["start"]), "end": s["end"] if b is None else min(b["time"], s["end"]), "x": a["x"], "crop": s["crop"]})
    return found


def anchor(faces: list, still: dict, zoom: float) -> tuple[float, float] | None:
    """The point of the clip that stays in place: the middle of the face, its chin, so the face grows away from the subtitles.
    None: the face is not seen well enough, or the zoom would cut the head."""
    seen = [f for f in faces if f]
    if not faces or len(seen) < SEEN * len(faces):
        return None
    k = WIDTH / still["crop"]["width"]
    boxes = [((x - still["x"]) * k, (y - still["crop"]["y"]) * k, w * k, h * k) for x, y, w, h in seen]
    ax = min(max(statistics.median(x + w / 2 for x, y, w, h in boxes), 0), WIDTH)
    ay = min(max(statistics.median(y + h for x, y, w, h in boxes), 0), HEIGHT)
    side, above, below = HEAD
    left, top = ax * (1 - 1 / zoom), ay * (1 - 1 / zoom)
    fits = all(x - side * w >= left and x + (1 + side) * w <= left + WIDTH / zoom and y - above * h >= top and y + (1 + below) * h <= top + HEIGHT / zoom
               for x, y, w, h in boxes)
    return (round(ax, 1), round(ay, 1)) if fits else None


def places(sheet: dict, faces: list[list], way: dict) -> list[dict]:
    """The zooms of a clip, in its frames. faces: [time of the recording, box or None]."""
    found, free, said = [], sheet["start"] + FIRST, phrases(sheet["words"])
    for i, (start, _) in enumerate(said):
        if start < free:
            continue
        still = next((s for s in stills(sheet["scenes"]) if s["start"] <= start < s["end"]), None)
        for end in reversed([e for _, e in said[i:] if way["shortest"] <= e - start <= way["longest"]]):
            if still and end + way["back"] <= still["end"]:
                # half a second around: the samples are that far from each other
                near = [f for t, f in faces if max(start - 0.5, still["start"]) <= t <= min(end + way["back"] + 0.5, still["end"])]
                if at := anchor(near, still, way["zoom"]):
                    a, b, c = (round((t - sheet["start"]) * FPS) for t in (start, end, end + way["back"]))
                    found.append({"from": a, "to": b, "back": c, "at": at})
                    free = end + way["back"] + way["apart"]
                    break
    return found


def zoom_filter(zooms: list[dict], zoom: float) -> str:
    """`perspective` moves the picture by parts of a pixel; scale and zoompan round to whole ones, and a slow zoom would tremble."""
    def ramp(z: dict) -> str:
        n = "(in-1)"  # the filter counts from 1
        if z["back"] == z["to"]:
            return f"between({n},{z['from']},{z['to'] - 1})"
        return f"(clip(({n}-{z['from']})/{z['to'] - z['from']},0,1)*(1-clip(({n}-{z['to']})/{z['back'] - z['to']},0,1)))"

    def eased(z: dict) -> str:
        return ramp(z) if z["back"] == z["to"] else f"(st(0,{ramp(z)})*0+ld(0)*ld(0)*(3-2*ld(0)))"

    def side(of: list[float], sign: str, whole: str) -> str:
        return f"'{whole}{sign}(" + "+".join(f"{round(p * (1 - 1 / zoom), 3)}*{eased(z)}" for p, z in zip(of, zooms)) + ")'"
    left, top = side([z["at"][0] for z in zooms], "+", "0"), side([z["at"][1] for z in zooms], "+", "0")
    right, bottom = side([WIDTH - z["at"][0] for z in zooms], "-", "W"), side([HEIGHT - z["at"][1] for z in zooms], "-", "H")
    return f"format=yuv420p,perspective={left}:{top}:{right}:{top}:{left}:{bottom}:{right}:{bottom}:interpolation=cubic:sense=source:eval=frame"


def look(video: Path, sheet: dict) -> list[list]:
    """The face the crop follows, every half a second, by the code of the product."""
    from clipforge_worker import layout
    from clipforge_worker import scene as sc
    job = {"ffmpeg": "ffmpeg", "video": str(video), "width": FRAME[0], "height": FRAME[1], "fps": 60, "faces": True, "sheet": sheet}
    found, _ = layout.look(job, lambda *_: None)
    timed, result = [(sheet["start"] + i * layout.STEP + layout.LATE, f) for i, f in enumerate(found)], []
    for s in sheet["scenes"]:
        if s["kind"] == "face":
            part = [(t, f) for t, f in timed if s["start"] <= t < s["end"]]
            still = s["crop"]["x"] + s["crop"]["width"] / 2
            result += [[t, f] for (t, _), f in zip(part, sc.one_face([f for _, f in part], still, FRAME[0]))]
    return result


def deal(clips: list[str]) -> list[dict]:
    """Every clip in both ways: first all clips once, then once more, the zoomed one as often on the left as on the right."""
    rng = random.Random("END-3")
    order = rng.sample(clips, len(clips))
    ways = [list(VARIANTS)[(i + turn) % 2] for turn in range(2) for i in range(len(order))]
    sides = rng.sample(["left", "right"] * len(order), 2 * len(order))
    return [{"id": f"p{n:02d}", "clip": c, "way": w, "with": s} for n, (c, w, s) in enumerate(zip(order * 2, ways, sides), 1)]


def ffmpeg(*args) -> None:
    subprocess.run(["ffmpeg", *map(str, args)], check=True, stdin=subprocess.DEVNULL)


def make(run: Path, out: Path) -> None:
    if (out / "answers.json").exists():
        raise SystemExit("there are answers already: the pairs they were given to are not made again")
    if sys.platform == "win32":  # the programs started from here inherit it
        import ctypes
        ctypes.windll.kernel32.SetPriorityClass(ctypes.c_void_p(-1), subprocess.BELOW_NORMAL_PRIORITY_CLASS)
    out.mkdir(parents=True, exist_ok=True)
    (out / "pairs.json").unlink(missing_ok=True)  # a stopped run must not leave the old sides next to new clips
    with closing(sqlite3.connect(f"{(run / 'clipforge.db').as_uri()}?mode=ro&immutable=1", uri=True)) as base:
        rows = base.execute("SELECT c.id, c.sheet_path, c.video_path, r.video_path FROM clips c JOIN recordings r ON r.id = c.recording_id"
                            " WHERE c.file_deleted_at IS NULL ORDER BY c.end_s - c.start_s").fetchall()
    chosen, places_of = [], {}
    for clip, sheet_path, ready, video in rows:
        sheet = read(run / sheet_path)
        if not any(s["kind"] == "face" for s in sheet["scenes"]):
            print(clip[:4], "no scene with the face")
            continue
        if not (seen := out / f"{clip}.faces.json").exists():
            swipe.write_json(seen, look(run / video, sheet))
        zooms = {way: places(sheet, read(seen), v) for way, v in VARIANTS.items()}
        took = len(chosen) < CLIPS and all(zooms.values())
        print(clip[:4], f"{sheet['end'] - sheet['start']:.0f} s,", {w: [(round(z["from"] / FPS, 1), round(z["to"] / FPS, 1), z["at"]) for z in zs] for w, zs in zooms.items()},
              "taken" if took else "not taken")
        if took:  # the shortest first: less to watch
            chosen.append((clip, run / sheet_path, run / ready, run / video))
            places_of[clip] = zooms
    swipe.write_json(out / "places.json", places_of)
    if len(chosen) < CLIPS:
        raise SystemExit(f"only {len(chosen)} clips have a place for a zoom")
    subprocess.run(["dotnet", "build", str(TOOL), "-v", "q"], check=True)
    for clip, sheet_path, ready, video in chosen:
        subs = next(video.parent.glob(f"subs/{clip}*.ass"))
        for way, zooms in places_of[clip].items():
            made = subprocess.run(["dotnet", "run", "--no-build", str(TOOL), "--", "arguments", str(video), str(sheet_path), str(subs), str(out / f"{clip}_{way}.mp4")],
                                  check=True, capture_output=True, encoding="utf-8").stdout
            args = json.loads(made)
            graph = args.index("-filter_complex") + 1
            before, mark, after = args[graph].partition(",ass=")  # under the subtitles: they stay as they are
            assert mark
            args[graph] = before + "," + zoom_filter(zooms, VARIANTS[way]["zoom"]) + mark + after
            ffmpeg(*args)
            print(clip[:4], way, "done", flush=True)
    pairs, ready_of = deal([c[0] for c in chosen]), {c[0]: c[2] for c in chosen}
    for p in pairs:
        both = {"with": out / f"{p['clip']}_{p['way']}.mp4", "without": ready_of[p["clip"]]}
        left, right = ("with", "without") if p["with"] == "left" else ("without", "with")
        ffmpeg("-v", "error", "-y", "-i", both[left], "-i", both[right], "-filter_complex",
               "[0:v]scale=540:960,pad=580:960:0:0[a];[1:v]scale=540:960[b];[a][b]hstack[v]", "-map", "[v]", "-map", "0:a",
               "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-c:a", "copy", out / f"{p['id']}.mp4")
    swipe.write_json(out / "pairs.json", pairs)
    print(len(pairs), "pairs")


def answers(out: Path) -> dict:
    return read(out / "answers.json") if (out / "answers.json").exists() else {}


def save(out: Path, pid: str, a: dict) -> None:
    if a.get("pick") not in [code for code, _ in FORM["groups"][0]["options"]]:
        raise ValueError("no choice")
    swipe.write_json(out / "answers.json", {**answers(out), pid: {"pick": a["pick"], "other": str(a.get("other", ""))}})


def cards(pairs: list[dict]) -> list[dict]:
    return [{"id": p["id"], "group": "Пара", "video": True, "note": "проверку безопасности не проходил"} for p in pairs]  # SAFE-1


def count(out: Path) -> list[str]:
    pairs, got = read(out / "pairs.json"), answers(out)
    if left := sum(p["id"] not in got for p in pairs):
        return [f"pairs {len(pairs)}, not rated yet {left}: the numbers come when all are rated"]
    lines, liked = [], {}
    for way in VARIANTS:
        picks = [(got[p["id"]]["pick"], p["with"]) for p in pairs if p["way"] == way]
        same = sum(a == "same" for a, _ in picks)
        yes = sum(a == b for a, b in picks)
        d = yes - (len(picks) - same - yes)
        liked[way] = d
        verdict = "liked" if d >= 2 else "disliked" if d <= -2 else "no clear difference"
        lines.append(f"{way}: with {yes}, without {len(picks) - same - yes}, same {same} of {len(picks)}: {verdict}")
    best = [w for w, d in liked.items() if d >= 2 and d == max(liked.values())]
    lines.append("by the rule: " + ("clips stay without zooms" if not best else best[0] if len(best) == 1 else "both alike, ask the user"))
    lines.append(f"with a text in \"other\": {sum(bool(a['other']) for a in got.values())}, see answers.json")
    return lines


def selftest() -> None:
    import tempfile
    words = [{"start": s, "end": e, "text": t} for s, e, t in ((100, 101, "а"), (101, 102, "б."), (102, 104, "в"), (106, 108, "г"), (108, 110, "д!"), (120, 122, "е."))]
    assert phrases(words) == [(100, 102), (102, 104), (106, 110), (120, 122)]
    crop = {"x": 600, "y": 0, "width": 606, "height": 1080}
    path = [{"time": 100, "x": 600}, {"time": 105, "x": 600}, {"time": 106, "x": 700}]
    scenes = [{"kind": "face", "start": 100, "end": 119, "crop": crop, "path": path}, {"kind": "screen", "start": 119, "end": 123}]
    sheet = {"start": 100, "end": 123, "scenes": scenes, "words": words}
    assert [(s["start"], s["end"], s["x"]) for s in stills(scenes)] == [(100, 105, 600), (106, 119, 700)]
    faces = [[100 + i / 2, (950, 300, 160, 200)] for i in range(38)]
    cut, smooth = (places(sheet, faces, VARIANTS[w]) for w in ("cut", "smooth"))
    # neither the ramp of the crop, nor the first second, nor the screen is zoomed; the middle and the chin stay in place
    assert [(z["from"], z["to"], z["back"]) for z in cut] == [(60, 120, 120)], cut
    assert [(z["from"], z["to"], z["back"]) for z in smooth] == [(180, 300, 318)], smooth
    assert smooth[0]["at"] == (round(330 * WIDTH / 606, 1), round(500 * WIDTH / 606, 1))
    assert not places(sheet, [[t, None if i % 2 else f] for i, (t, f) in enumerate(faces)], VARIANTS["cut"])  # not seen
    assert not places(sheet, [[t, (560 if t < 105 else 700, 300, 160, 200)] for t, _ in faces], VARIANTS["cut"])  # at the edge: would be cut
    assert "between((in-1),60,119)" in zoom_filter(cut, 1.15) and "0*0+" not in zoom_filter(cut, 1.15)

    pairs = deal(list("abcde"))
    assert pairs == deal(list("abcde")) and len({(p["clip"], p["way"]) for p in pairs}) == 10
    assert sum(p["with"] == "left" for p in pairs) == 5 and all(a["clip"] != b["clip"] for a, b in zip(pairs, pairs[1:]))
    shown = json.dumps(cards(pairs), ensure_ascii=False)
    assert not any(x in shown for x in (*VARIANTS, "left", "with", "clip"))
    with tempfile.TemporaryDirectory() as tmp:
        out = Path(tmp)
        swipe.write_json(out / "pairs.json", pairs)
        other = {"left": "right", "right": "left"}
        for i, p in enumerate(pairs):
            assert "not rated yet" in count(out)[0]
            save(out, p["id"], {"pick": p["with"] if p["way"] == "cut" else ("same" if i % 2 else other[p["with"]]), "other": ""})
        got = count(out)
        assert got[1] == "cut: with 5, without 0, same 0 of 5: liked" and got[2] == "by the rule: cut", got
        for p in pairs:
            save(out, p["id"], {"pick": "same"})
        assert count(out)[2] == "by the rule: clips stay without zooms"
        for p in pairs:
            save(out, p["id"], {"pick": p["with"]})
        assert count(out)[2] == "by the rule: both alike, ask the user"
        try:
            save(out, "p01", {"pick": "none"})
        except ValueError:
            pass
        else:
            raise AssertionError("an unknown choice must not be saved")
        try:
            make(out, out)
        except SystemExit as e:
            assert "answers already" in str(e)
        else:
            raise AssertionError("rated pairs must not be made again")
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", nargs="?", default="serve", choices=["serve", "make", "count", "selftest"])
    ap.add_argument("--run", type=Path, default=BASE.parent / "app-dev" / "trial_210")
    ap.add_argument("--out", type=Path, default=BASE.parent / "app-dev" / "zoom_215")
    a = ap.parse_args()
    folder = a.out.resolve()
    if a.cmd == "selftest":
        selftest()
    elif a.cmd == "make":
        make(a.run.resolve(), folder)
    elif a.cmd == "count":
        print("\n".join(count(folder)))
    else:
        shown = read(folder / "pairs.json")
        if lost := [p["id"] for p in shown if not (folder / f"{p['id']}.mp4").exists()]:
            raise SystemExit(f"no file of the pairs: {lost}")
        swipe.serve(PORT, FORM, lambda: cards(shown), lambda: answers(folder), lambda pid, ans: save(folder, pid, ans), lambda pid: folder / f"{pid}.mp4")
