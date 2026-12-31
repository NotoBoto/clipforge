"""Checks of the zooms of the product on the PC (docs/CLIPS_SPEC.md, ZOOM-1...ZOOM-6): every clip of the run of session 2.14.

  python -X utf8 tools/stage02/zoom_check.py [--out FOLDER]

1. The zooms the worker puts into the edit list against the "smooth" ones of the trial (zoom_pairs.py), the scenes against the
ready edit list. 2. Frame by frame: a clip by the old edit list against the ready clip; the picture with zooms before the
encoder against that of the trial (the encoder gives other bytes on another number of cores). 3. Seconds of the layout and of the render, without zooms and with them. Only the processor; the run and the trial
are read, everything new goes to app-dev/zoom_product.
"""
import argparse
import json
import subprocess
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path[:0] = [str(ROOT / "stage01"), str(Path(__file__).parent)]
import zoom_pairs  # noqa: E402
from common.paths import BASE  # noqa: E402

DEV = BASE.parent / "app-dev"
RUN, TRIAL = DEV / "trial_210", DEV / "zoom_215"
PYTHON = BASE.parent.parent / "tools" / "worker-venv" / "Scripts" / "python.exe"
TOOL = ROOT / "tools" / "stage02" / "montage.cs"


def read(path):
    return json.loads(path.read_text(encoding="utf-8"))


def timed(program, **more):
    begun = time.monotonic()
    subprocess.run([str(p) for p in program], check=True, stdout=subprocess.DEVNULL, **more)
    return time.monotonic() - begun


def layout(old, video, cameras, zoom, out):
    given = {k: v for k, v in old.items() if k != "scenes"}
    job = {"video": str(video), "ffmpeg": "ffmpeg", "width": 1920, "height": 1080, "fps": 60, "cameras": cameras, "faces": True, "sheet": given, "zoom": zoom, "out": str(out)}
    file = out.with_suffix(".job.json")
    file.write_text(json.dumps(job, ensure_ascii=False), encoding="utf-8")
    return timed([PYTHON, "-X", "utf8", "-m", "clipforge_worker", "layout", file], cwd=ROOT / "worker", stderr=subprocess.DEVNULL)


def frames(clip):
    out = subprocess.run(["ffmpeg", "-v", "error", "-nostdin", "-i", str(clip), "-f", "framemd5", "-"], check=True, capture_output=True, text=True).stdout
    return [line for line in out.splitlines() if not line.startswith("#")]


def picture(video, sheet, subs, zooms=()):
    """The frames before the encoder; zooms: those of the trial, put in by its own code."""
    args = json.loads(subprocess.run(["dotnet", "run", "--no-build", str(TOOL), "--", "arguments", str(video), str(sheet), str(subs), "none.mp4"],
                                     check=True, capture_output=True, encoding="utf-8").stdout)
    graph = args[args.index("-filter_complex") + 1]
    if zooms:
        before, mark, after = graph.partition(",ass=")
        graph = before + "," + zoom_pairs.zoom_filter(zooms, zoom_pairs.VARIANTS["smooth"]["zoom"]) + mark + after
    made = subprocess.run(["ffmpeg", *args[:args.index("-filter_complex")], "-filter_complex", graph + ";[a]anullsink", "-map", "[v]", "-f", "framemd5", "-"],
                          check=True, capture_output=True, text=True).stdout
    return [line for line in made.splitlines() if not line.startswith("#")]


def main(out):
    out.mkdir(parents=True, exist_ok=True)
    subprocess.run(["dotnet", "build", str(TOOL), "-v", "q"], check=True)
    cameras, trial = read(RUN / "profile.json")["camera"], read(TRIAL / "places.json")
    total = [0.0] * 4
    for sheet in sorted(RUN.glob("recordings/*/sheets/*.json")):
        clip, old, video = sheet.stem, read(sheet), sheet.parents[1] / "video.mp4"
        off, on = out / f"{clip}.off.json", out / f"{clip}.on.json"
        spent = [layout(old, video, cameras, False, off), layout(old, video, cameras, True, on)]
        new = read(on)
        print(clip[:4], f"{old['end'] - old['start']:.0f} s; scenes the same: {new['scenes'] == old['scenes']}; without zooms the old list: {read(off) == old}")
        fps, mine = old["style"]["fps"], []
        for z in new["zooms"]:
            a, b, c = (round((z[k] - old["start"]) * fps) for k in ("start", "end", "back"))
            mine.append({"from": a, "to": b, "back": c, "at": [z["x"], z["y"]]})
        theirs = trial.get(clip, {}).get("smooth", [])
        print("   zooms the same as in the trial:", mine == theirs, [(z["from"], z["to"], z["back"], z["at"]) for z in mine], "" if mine == theirs else f"trial: {theirs}")
        for name, source in (("off", sheet), ("on", on)):
            spent.append(timed(["dotnet", "run", "--no-build", TOOL, "--", "clip", video, source, out / f"{clip}.{name}.mp4"]))
        ready, bare = frames(next((RUN / "clips").rglob(f"{clip}*.mp4"))), frames(out / f"{clip}.off.mp4")
        print("   without zooms the ready clip:", bare == ready)
        if theirs:
            subs = out / f"{clip}.on.ass"
            plain, mine, made = picture(video, sheet, subs), picture(video, on, subs), picture(video, sheet, subs, theirs)
            inside = {n for z in theirs for n in range(z["from"], z["back"] + 1)}
            print("   the picture of the trial:", mine == made, "; outside the zooms as without them:",
                  all(a == b for n, (a, b) in enumerate(zip(plain, mine)) if n not in inside))
        print("   seconds, layout without and with, render without and with:", *(f"{s:.1f}" for s in spent), flush=True)
        total = [a + b for a, b in zip(total, spent)]
    print("all:", *(f"{s:.1f}" for s in total))


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--out", type=Path, default=DEV / "zoom_product")
    main(ap.parse_args().out.resolve())
