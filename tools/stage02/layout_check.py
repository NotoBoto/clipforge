"""Checks of session 2.12 on the PC (docs/CLIPS_SPEC.md, LAY-1 and LAY-9; plan/STAGE_02.md, 2.12): the 21 segments of stage 1.

  C:\\dev\\clipforge-data\\tools\\worker-venv\\Scripts\\python.exe -X utf8 layout_check.py [id ...]

1. Scenes and still crops against the saved detect.json. 2. The share of samples where the face is whole inside the crop, with
following and without: on the samples the crop was made from, and on 10 samples a second between them. Only the processor; the data
of stage 1 is read, the edit lists go to app-dev/layout.
"""
import json
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path[:0] = [str(ROOT / "stage01"), str(ROOT / "worker")]
from clipforge_worker import layout  # noqa: E402
from clipforge_worker import scene as sc  # noqa: E402
from common.paths import BASE  # noqa: E402

OUT = BASE.parent / "app-dev" / "layout"
SAVED = BASE / "check09_place"
FRAME = 1.5 / 60  # a time of stage 1 is a number of source frames


def job_of(seg, cameras):
    video = BASE / "check05" / seg["rec"] / f"{seg['rec']}_full.mp4"
    out = subprocess.run(["ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height,r_frame_rate", "-of", "json",
                          str(video)], capture_output=True, text=True, check=True).stdout
    s = json.loads(out)["streams"][0]
    n, d = map(int, s["r_frame_rate"].split("/"))
    return {"video": str(video), "ffmpeg": "ffmpeg", "width": s["width"], "height": s["height"], "fps": n / d, "cameras": cameras, "faces": True,
            "sheet": {"start": seg["start"], "end": seg["start"] + seg["dur"]}}


def edge(path, time):
    """The left edge of the moving crop, as the renderer draws it."""
    x = path[0]["x"]
    for a, b in zip(path, path[1:]):
        x += (b["x"] - a["x"]) * min(max((time - a["time"]) / (b["time"] - a["time"]), 0), 1)
    return x


def whole(scene, faces, times, width):
    """[samples with a face, whole inside the still crop, whole inside the moving one]"""
    crop, n = scene["crop"], [0, 0, 0]
    for face, time in ((sc.big_face(f, width), t) for f, t in zip(faces, times)):
        if face and scene["start"] <= time < scene["end"]:
            inside = [x <= face[0] and face[0] + face[2] <= x + crop["width"] for x in (crop["x"], edge(scene["path"], time))]
            n = [n[0] + 1, n[1] + inside[0], n[2] + inside[1]]
    return n


def compare(seg, scenes):
    """What differs from stage 1; moved borders are told apart: stage 1 looked for a cut in a window a quarter of a second too early."""
    old = [(s["label"], [s[k] for k in ("crop", "cam_crop", "screen_crop") if k in s]) for s in seg["scenes"]]
    new = [(s["kind"], [list(s[k].values()) for k in ("crop", "cam_crop", "screen_crop") if k in s]) for s in scenes]
    cuts = [(s["start"], round(n["start"] - seg["start"], 3)) for s, n in zip(seg["scenes"], scenes)]
    return old == new, [c for c in cuts if abs(c[0] - c[1]) > FRAME]


def main(ids):
    OUT.mkdir(parents=True, exist_ok=True)
    cameras = json.loads((SAVED / "place.json").read_text(encoding="utf-8"))["cams"]
    segs = [s for s in json.loads((SAVED / "detect.json").read_text(encoding="utf-8")) if not ids or s["id"] in ids]
    find, same, cuts, moved = layout.detector(), 0, 0, []
    total = {"the same samples": [0, 0, 0], "10 a second": [0, 0, 0]}
    for seg in segs:
        job = job_of(seg, cameras)
        faces, grays = layout.look(job, lambda *_: None)
        scenes = layout.lay_out(job, faces, grays)
        (OUT / f"{seg['id']}.json").write_text(json.dumps(scenes, indent=1), encoding="utf-8")
        ok, other = compare(seg, scenes)
        same, cuts, moved = same + ok, cuts + len(scenes) - 1, moved + other
        line = [seg["id"], seg["rec"], "the same" if ok else "DIFFERENT", f"cuts moved (was, is): {other}" if other else ""]
        for scene in (s for s in scenes if s["kind"] == "face"):
            dense = [find(i) for i in layout.frames(job, scene["start"], scene["end"] - scene["start"], 10)]
            for name, f, t in (("the same samples", faces, [seg["start"] + i * layout.STEP + layout.LATE for i in range(len(faces))]),
                               ("10 a second", dense, [scene["start"] + (i + 0.5) / 10 for i in range(len(dense))])):
                n = whole(scene, f, t, job["width"])
                total[name] = [a + b for a, b in zip(total[name], n)]
                line.append(f"{name}: {n}")
            line.append(f"moves: {sum(a['x'] != b['x'] for a, b in zip(scene['path'], scene['path'][1:]))};")
        print(*line, flush=True)
    print(f"scenes and crops the same: {same} of {len(segs)}; cuts: {cuts}, moved: {len(moved)}")
    for name, (n, still, moving) in total.items():
        print(f"{name}: a face in {n}, whole inside the still crop {still}, inside the moving one {moving}")


if __name__ == "__main__":
    main(sys.argv[1:])
