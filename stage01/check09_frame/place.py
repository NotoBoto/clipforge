"""Check 9, the trial of a camera window marked once for the channel: is the place one, the new layout, two rating pages.

Order (needs the python of the OpenShorts environment, as run.py; serve, serve-pairs, count and selftest - any python):
  python place.py check                      frames of every recording outside the segments of check 9 -> samples.json
  python place.py pick                       6 new segments by chance, next to the 15 old ones -> segments.json
  python run.py detect --data check09_place  the layout with the marked windows
  python run.py detect --data check09_place_auto  the same 6 new segments, the camera looked for as before
  python place.py cards                      which clips changed, the cards in a random order -> cards.json
  python place.py render                     the clips of the cards
  python place.py serve | serve-pairs        the pages: the layout, right or left; two variants side by side
  python place.py count
  python place.py selftest

check09_place/place.json (by hand, once): {"cams": [[x, y, w, h], ...], "overlays": {scene: {name: [x, y, w, h]}}}.
The layout reads "cams" only. Marks: check09_place/ratings.json and ratings_pairs.json; the 15 marks of check 9 are only read.
"""
import argparse
import json
import random
import subprocess
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from common import swipe  # noqa: E402
from common.paths import DATA  # noqa: E402

import rate  # noqa: E402

BASE, OUT, AUTO = DATA / "check09", DATA / "check09_place", DATA / "check09_place_auto"
RECS = [f"К1-З{n}" for n in range(1, 6)]
SEED, DUR, GAP = 9, 30, 60  # GAP: seconds between a new segment and any other one
KEYS = ("crop", "cam_crop", "screen_crop")
# the two open questions, on segments of check 9 that have such a scene
PAIRS = [("05", "donation"), ("10", "donation"), ("09", "wide"), ("03", "wide")]
ASK = {"donation": "Донат сверху, стример на весь кадр: срезан по краям или виден целиком, а стример мельче.",
       "wide": "Широкий экран внизу: крупная часть или весь экран, но мельче."}
PAIR_FORM = {"title": "Два варианта кадра", "group": "Вопрос", "sides": True, "tap": True, "groups": [
    {"key": "pick", "title": "Какой вариант лучше", "need": True,
     "options": [["left", "левый"], ["right", "правый"], ["same", "без разницы"], ["none", "оба не годятся"]]}]}


def read(path: Path):
    return json.loads(path.read_text(encoding="utf-8"))


def check() -> None:
    import cv2
    import run
    import scene as sc
    boxes, segs, rows = read(OUT / "place.json")["cams"], read(BASE / "segments.json"), []
    for rec in RECS:
        path = run.rec_path(rec)
        W, H, _ = run.probe(path)
        dur = float(subprocess.run(["ffprobe", "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", str(path)],
                                   capture_output=True, text=True, check=True).stdout)
        step, t, mine = max(45, dur / 200), 37.0, []
        while t < dur - 10:
            if not any(s["rec"] == rec and s["start"] - 15 <= t <= s["start"] + s["dur"] + 15 for s in segs):
                for img in list(run.frames(path, W, H, round(t, 1), 0.4, "fps=5"))[:1]:
                    faces = run.faces(img)
                    seen = [round(sc.edges_seen(cv2.cvtColor(img, cv2.COLOR_BGR2GRAY), b), 2) for b in boxes]
                    away = [f for f in faces if sc._small(f, W) and not any(sc.face_in([f], b, W) for b in boxes)]
                    mine.append({"rec": rec, "t": round(t, 1), "kind": sc.label_at(faces, seen, boxes, W), "seen": seen,
                                 "face_in": [bool(sc.face_in(faces, b, W)) for b in boxes], "away": away})
            t += step
        rows += mine
        print(rec, len(mine), "frames;", {k: sum(m["kind"] == k for m in mine) for k in sorted({m["kind"] for m in mine})},
              "; window by its border only:", sum(m["kind"].startswith("screen_cam") and not any(m["face_in"]) for m in mine),
              "; by a face only:", sum(any(m["face_in"]) and max(m["seen"]) < 0.5 for m in mine),
              "; no window, but a small face elsewhere:", sum(bool(m["away"]) and not m["kind"].startswith("screen_cam") for m in mine), flush=True)
    swipe.write_json(OUT / "samples.json", rows)


def choose(samples: list[dict], taken: list[dict]) -> list[dict]:
    """By chance: two segments with the first window, two with the second, two without a window; the two from different recordings."""
    rng, new = random.Random(SEED), []
    for kinds in (("screen_cam0",), ("screen_cam1",), ("face", "screen")):
        pool, used = [s for s in samples if s["kind"] in kinds], set()
        rng.shuffle(pool)
        for s in pool:
            start = int(s["t"]) - DUR // 2
            if start >= 0 and s["rec"] not in used and all(
                    x["rec"] != s["rec"] or start >= x["start"] + x["dur"] + GAP or start + DUR + GAP <= x["start"] for x in taken + new):
                new.append({"id": f"n{len(new) + 1}", "rec": s["rec"], "start": start, "dur": DUR})
                used.add(s["rec"])
            if len(used) == 2:
                break
    return new


def pick() -> None:
    old = read(BASE / "segments.json")
    new = choose(read(OUT / "samples.json"), old)
    AUTO.mkdir(exist_ok=True)
    swipe.write_json(OUT / "segments.json", old + new)
    swipe.write_json(AUTO / "segments.json", new)
    print([(s["id"], s["rec"], s["start"]) for s in new])


def same(a: list[dict], b: list[dict]) -> bool:
    """The same picture for the eye: the same scenes, borders within 0.1 s, crops within 8 px of the 1920."""
    return len(a) == len(b) and all(
        x["label"] == y["label"] and abs(x["start"] - y["start"]) <= 0.1 and abs(x["end"] - y["end"]) <= 0.1
        and all(abs(p - q) <= 8 for k in KEYS for p, q in zip(x.get(k, ()), y.get(k, ()), strict=True)) for x, y in zip(a, b))


def by_id(folder: Path) -> dict:
    return {s["id"]: s for s in read(folder / "detect.json")}


def make_cards(before: dict, auto: dict, now: dict) -> dict:
    """before: the 15 of check 9; auto: the new segments, camera looked for as before; now: all of them with the marked windows."""
    rng = random.Random(SEED)
    carried = [i for i in before if same(before[i]["scenes"], now[i]["scenes"])]
    cards = [{"seg": i, "part": "main", "variant": ["place"]} for i in before if i not in carried]
    for i in auto:
        both = same(auto[i]["scenes"], now[i]["scenes"])
        cards += [{"seg": i, "part": "new", "variant": v} for v in ([["place", "auto"]] if both else [["place"], ["auto"]])]
    rng.shuffle(cards)
    pairs = [{"seg": i, "ask": ask, "left": left, "right": "whole" if left == "now" else "now"}
             for (i, ask), left in zip(PAIRS, rng.sample(["now", "whole"] * 2, 4))]
    return {"carried": carried, "cards": {f"k{n:02d}": c for n, c in enumerate(cards, 1)}, "pairs": {f"p{n}": p for n, p in enumerate(pairs, 1)}}


def cards() -> None:
    if any((OUT / f).exists() for f in ("ratings.json", "ratings_pairs.json")):
        sys.exit("there are marks already: a new list of cards would not match them")
    got = make_cards(by_id(BASE), by_id(AUTO), by_id(OUT))
    swipe.write_json(OUT / "cards.json", got)
    print("carried over:", got["carried"], "| cards:", len(got["cards"]), "| pairs:", len(got["pairs"]))


def whole(scenes: list[dict]) -> list[dict]:
    """The other answer to the open questions: the camera scene and the screen block show the whole picture across the width."""
    return [{**s, "wide": True} if s["label"] == "screen_cam" else {**s, "label": "screen"} for s in scenes]


def render() -> None:
    import run
    if any((OUT / f).exists() for f in ("ratings.json", "ratings_pairs.json")):
        sys.exit("there are marks already: the clips they were given to are not rendered again")
    got, now, auto = read(OUT / "cards.json"), by_id(OUT), by_id(AUTO)
    (OUT / "clips").mkdir(exist_ok=True)
    for cid, c in got["cards"].items():
        run.render_clip((now if "place" in c["variant"] else auto)[c["seg"]], OUT / "clips" / f"{cid}.mp4")
        print(cid, "done", flush=True)
    for pid, p in got["pairs"].items():
        seg, parts = now[p["seg"]], []
        for side in ("left", "right"):
            parts.append(OUT / "clips" / f"{pid}_{side}.mp4")
            run.render_clip({**seg, "scenes": whole(seg["scenes"])} if p[side] == "whole" else seg, parts[-1])
        subprocess.run(["ffmpeg", "-v", "error", "-y", "-i", str(parts[0]), "-i", str(parts[1]), "-filter_complex",
                        "[0:v]scale=540:960,pad=580:960:0:0[a];[1:v]scale=540:960[b];[a][b]hstack[v]", "-map", "[v]", "-map", "0:a",
                        "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-threads", "6", "-c:a", "copy", str(OUT / "clips" / f"{pid}.mp4")], check=True)
        for part in parts:
            part.unlink()
        print(pid, "done", flush=True)


def serve(a) -> None:
    rate.RATINGS = Path(a.ratings) if a.ratings else OUT / "ratings.json"
    items = [{"id": cid, "group": "1", "video": True} for cid in read(OUT / "cards.json")["cards"]]
    swipe.serve(a.port or swipe.PORTS["place"], {**rate.FORM, "group": "Лист"}, lambda: items, rate.answers, rate.save, lambda cid: OUT / "clips" / f"{cid}.mp4")


def save_pair(path: Path, cid: str, a: dict) -> None:
    if a.get("pick") not in [code for code, _ in PAIR_FORM["groups"][0]["options"]]:
        raise ValueError("no choice")
    swipe.write_json(path, {**(read(path) if path.exists() else {}), cid: {"pick": a["pick"], "other": str(a.get("other", ""))}})


def serve_pairs(a) -> None:
    path = Path(a.ratings) if a.ratings else OUT / "ratings_pairs.json"
    items = [{"id": pid, "group": "1", "video": True, "lines": [["", ASK[p["ask"]]]]} for pid, p in read(OUT / "cards.json")["pairs"].items()]
    swipe.serve(a.port or swipe.PORTS["place_pairs"], PAIR_FORM, lambda: items, lambda: read(path) if path.exists() else {},
                lambda cid, got: save_pair(path, cid, got), lambda cid: OUT / "clips" / f"{cid}.mp4")


def result(sheet: dict, before: dict, marks: dict, pairs: dict) -> dict:
    """before: {segment: good or not} of check 9; marks and pairs: the answers of the two pages."""
    ok = {c["seg"]: marks[cid]["ok"] for cid, c in sheet["cards"].items() if c["part"] == "main" and cid in marks}
    now = {**{i: before[i] for i in sheet["carried"]}, **ok}
    res = {"main": {"rated": len(now), "of": len(before), "carried": len(sheet["carried"]), "good": sum(now.values()), "before": sum(before.values()),
                    "became good": [i for i in now if now[i] and not before[i]], "became bad": [i for i in now if before[i] and not now[i]]}}
    res["new"] = {v: [marks[cid]["ok"] for cid, c in sheet["cards"].items() if c["part"] == "new" and v in c["variant"] and cid in marks]
                  for v in ("place", "auto")}
    res["pairs"] = [(p["ask"], p["seg"], p.get(pairs[pid]["pick"], pairs[pid]["pick"])) for pid, p in sheet["pairs"].items() if pid in pairs]
    return res


def count() -> None:
    def marks(name):
        return read(OUT / name) if (OUT / name).exists() else {}
    r = result(read(OUT / "cards.json"), {n[3:5]: m["ok"] for n, m in read(BASE / "ratings.json").items()},
               {n[:-4]: m for n, m in marks("ratings.json").items()}, marks("ratings_pairs.json"))
    print("the 15 segments:", r["main"])
    print("the new segments:", {v: f"good {sum(m)} of {len(m)}" for v, m in r["new"].items()})
    print("pairs (now - the crop, whole - across the width):", r["pairs"])


def selftest() -> None:
    samples = [{"rec": f"К1-З{1 + n % 3}", "t": 100.0 * n + 40, "kind": ("screen_cam0", "screen_cam1", "face", "screen")[n % 4]} for n in range(60)]
    taken = [{"id": "01", "rec": "К1-З1", "start": 300, "dur": 30}]
    new = choose(samples, taken)
    assert len(new) == 6 and new == choose(samples, taken)
    for n, s in enumerate(new):
        assert all(x is s or x["rec"] != s["rec"] or abs(x["start"] - s["start"]) >= DUR + GAP for x in taken + new)
        assert n % 2 == 0 or new[n - 1]["rec"] != s["rec"]

    face = [{"start": 0, "end": 30, "label": "face", "crop": [100, 0, 606, 1080]}]
    moved = [{**face[0], "crop": [106, 0, 606, 1080]}]
    cam = [{"start": 0, "end": 30, "label": "screen_cam", "cam_crop": [0, 0, 438, 312], "screen_crop": [454, 0, 1012, 1080]}]
    assert same(face, moved) and not same(face, [{**face[0], "crop": [120, 0, 606, 1080]}]) and not same(face, cam) and not same(face, face * 2)
    assert whole(face)[0]["label"] == "screen" and whole(cam)[0]["wide"] and "wide" not in cam[0]

    def seg(*scenes):
        return {"scenes": list(scenes)}
    before = {"01": seg(*face), "02": seg(*face), "03": seg(*cam)}
    now = {"01": seg(*moved), "02": seg(*cam), "03": seg(*face), "n1": seg(*face), "n2": seg(*cam)}
    sheet = make_cards(before, {"n1": seg(*face), "n2": seg(*face)}, now)
    assert sheet["carried"] == ["01"] and len(sheet["cards"]) == 5 and len(sheet["pairs"]) == 4
    assert all({p["left"], p["right"]} == {"now", "whole"} for p in sheet["pairs"].values())
    where = {(c["seg"], *c["variant"]): cid for cid, c in sheet["cards"].items()}
    marks = {where["02", "place"]: {"ok": True}, where["03", "place"]: {"ok": False}, where["n1", "place", "auto"]: {"ok": True},
             where["n2", "place"]: {"ok": True}, where["n2", "auto"]: {"ok": False}}
    r = result(sheet, {"01": True, "02": False, "03": True}, marks, {"p1": {"pick": "left"}, "p2": {"pick": "same"}})
    assert r["main"] == {"rated": 3, "of": 3, "carried": 1, "good": 2, "before": 2, "became good": ["02"], "became bad": ["03"]}, r
    assert r["new"]["place"] == [True, True] and sorted(r["new"]["auto"]) == [False, True], r
    assert r["pairs"][0][2] == sheet["pairs"]["p1"]["left"] and r["pairs"][1][2] == "same", r
    assert result(sheet, {"01": True, "02": False, "03": True}, {}, {})["main"]["rated"] == 1  # not rated is not bad

    with tempfile.TemporaryDirectory() as tmp:
        path = Path(tmp) / "pairs.json"
        save_pair(path, "p1", {"pick": "left"})
        save_pair(path, "p2", {"pick": "none", "other": "x"})
        assert read(path) == {"p1": {"pick": "left", "other": ""}, "p2": {"pick": "none", "other": "x"}}
        try:
            save_pair(path, "p1", {"pick": "zz"})
            raise AssertionError("an unknown choice must not be saved")
        except ValueError:
            pass
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=["check", "pick", "cards", "render", "serve", "serve-pairs", "count", "selftest"])
    ap.add_argument("--port", type=int)
    ap.add_argument("--ratings", help="another marks file (trying the page on a copy)")
    args = ap.parse_args()
    if args.cmd in ("serve", "serve-pairs"):
        {"serve": serve, "serve-pairs": serve_pairs}[args.cmd](args)
    else:
        {"check": check, "pick": pick, "cards": cards, "render": render, "count": count, "selftest": selftest}[args.cmd]()
