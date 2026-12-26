"""Checks of session 2.4 on the PC (docs/CLIPS_SPEC.md, SUB-2 and plan/STAGE_02.md, 2.4). Reads the data of stage 1, writes to app-dev.

  PY = C:\\dev\\clipforge-data\\tools\\openshorts-venv\\Scripts\\python.exe -X utf8    (fontTools, numpy)
  PY montage_check.py widths    SUB-2: widths of all words of the К1 transcripts and the showings against stage 1
  PY montage_check.py clips     three clips of the stage 1 showing by edit lists: like the showing, and with two lines;
                                 about 3 minutes; `clips 03` makes only the shortest one
"""
import json
import re
import subprocess
import sys
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "stage01"))
sys.path.insert(0, str(ROOT / "stage01" / "check11_engine"))
import subs  # noqa: E402
from common.paths import BASE  # noqa: E402

OUT = BASE.parent / "app-dev" / "montage"
FONT = ROOT / "src" / "ClipForge.Engine" / "Montage" / "Fonts" / "Montserrat-ExtraBold.ttf"
STYLE = ROOT / "src" / "ClipForge.Engine" / "Montage" / "style.json"
SHOWING = BASE / "demo_2512"
REC = "К1-З1"
CLIPS = ("03", "01", "02")  # both layouts with a scene change, twice; a screen with a camera only


TOOL = str(Path(__file__).with_name("montage.cs"))


def tool(*args):
    subprocess.run(["dotnet", "run", "--no-build", TOOL, "--", *map(str, args)], check=True)


def words_of(path):
    rows = [json.loads(x) for x in path.read_text(encoding="utf-8").splitlines() if x.strip()]
    return [w for r in rows for w in r["words"] if w["w"].strip()]


def widths():
    recs = {}
    for path in sorted((BASE / "check06" / "transcripts").glob("К1-*.jsonl")):
        # as own_ass of stage 1 prepares a word
        recs[path.stem] = [{"s": w["s"], "e": w["e"], "w": w["w"].strip().upper().replace("{", "(").replace("}", ")")} for w in words_of(path)]
    (OUT / "words.json").write_text(json.dumps({r: [{"Start": w["s"], "End": w["e"], "Text": w["w"]} for w in ws] for r, ws in recs.items()},
                                               ensure_ascii=False), encoding="utf-8")
    tool("widths", OUT / "words.json", OUT / "widths.json")
    got, width = json.loads((OUT / "widths.json").read_text(encoding="utf-8")), subs.font_width(FONT)
    worst, wrong = 0.0, 0
    for rec, ws in recs.items():
        mine = got[rec]
        assert len(mine["widths"]) == len(ws), rec
        far = max(abs(a - width(w["w"])) for a, w in zip(mine["widths"], ws))
        same = [len(b) for b in subs.blocks(ws, width)] == mine["showings"]
        worst, wrong = max(worst, far), wrong + (not same)
        print(rec, len(ws), "words, biggest difference", f"{far:.6f} px,", len(mine["showings"]), "showings", "the same" if same else "DIFFERENT")
    print("SUB-2:", "ok" if worst <= 1 and not wrong else "FAILED", f"{sum(map(len, recs.values()))} words, {worst:.6f} px, {wrong} transcripts split otherwise")


def crop(c):
    return dict(zip(("x", "y", "width", "height"), c))


def sheet(seg, words, n, **style):
    t0 = seg["start"]
    scenes = [{"start": round(s["start"] + t0, 3), "end": round(s["end"] + t0, 3), "kind": s["label"],
               **{k: crop(s[k]) for k in ("crop", "cam_crop", "screen_crop") if k in s}} for s in seg["scenes"]]
    return {"version": 1, "clip": f"00000000-0000-0000-0000-{n:012d}", "start": t0, "end": round(t0 + seg["dur"], 3), "scenes": scenes,
            "words": [{"start": w["s"], "end": w["e"], "text": w["w"]} for w in words if t0 <= w["s"] and w["e"] <= t0 + seg["dur"]],
            "style": {**json.loads(STYLE.read_text(encoding="utf-8")), **style}}


def one(i, seg, words):
    old, lines = SHOWING / "check07" / REC / "clips" / f"{i}.mp4", []
    for name, style in (("as_showing", {"max_lines": 1, "bottom_margin": 680, "face_tracking": False}),
                        ("one_line", {"max_lines": 1, "face_tracking": False}), ("two_lines", {})):
        plan, new = OUT / f"{i}_{name}.json", OUT / f"{i}_{name}.mp4"
        plan.write_text(json.dumps(sheet(seg, words, int(i), **style), ensure_ascii=False, indent=1), encoding="utf-8")
        tool("clip", SHOWING / "check05" / REC / f"{REC}_full.mp4", plan, new)
        same = ""
        if name != "two_lines":  # the showing is a few source frames late, so this is not close to 1 (the pull request of session 2.4)
            log = subprocess.run(["ffmpeg", "-nostdin", "-hide_banner", "-i", str(new), "-i", str(old), "-lavfi",
                                  "[0:v]crop=1080:1000:0:0[a];[1:v]crop=1080:1000:0:0[b];[a][b]ssim", "-an", "-f", "null", "-"],
                                 capture_output=True, text=True, encoding="utf-8", errors="replace").stderr
            same = "SSIM above the subtitles " + re.search(r"All:([\d.]+)", log)[1]
        lines.append(f"{i} {name} {new} {same}")
    a, b = ([x for x in p.read_text(encoding="utf-8").splitlines() if x.startswith("Dialogue")]
            for p in (OUT / f"{i}_as_showing.ass", SHOWING / "check10" / f"{i}.ass"))
    a = [x.replace("{\\fscx100\\fscy100}", "") for x in a]  # stage 1 did not reset the scale: with one line nothing follows it
    lines.append(f"{i} subtitle events {len(a)} and {len(b)}, " + ("the same" if a == b else "DIFFERENT"))
    return lines


def clips(ids=CLIPS):
    words = words_of(SHOWING / "check06" / "transcripts" / f"{REC}__large-v3__b8.jsonl")
    segs = {s["id"]: s for s in json.loads((SHOWING / "check09" / "detect.json").read_text(encoding="utf-8"))}
    with ThreadPoolExecutor(len(ids)) as pool:
        for lines in pool.map(lambda i: one(i, segs[i], words), ids):
            print(*lines, sep="\n")


if __name__ == "__main__":
    cmd, ids = sys.argv[1] if len(sys.argv) > 1 else "", sys.argv[2:]
    if not (cmd == "widths" and not ids or cmd == "clips" and set(ids) <= set(CLIPS)):
        sys.exit(__doc__)
    OUT.mkdir(parents=True, exist_ok=True)
    subprocess.run(["dotnet", "build", TOOL, "-v", "q"], check=True)
    widths() if cmd == "widths" else clips(ids or CLIPS)
