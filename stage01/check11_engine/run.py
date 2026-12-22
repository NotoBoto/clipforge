"""Check 11, steps 11.2 and 11.3: both engines render clips by boundaries and a layout plan given from outside.

Needs the local engine copies with the patches of this folder applied (docs/stage01/11_engine.md).
Processor only: the engines are started with the video card hidden and software encoding.
Any python 3 runs this file; it starts the engines with their own environments.

  python run.py material     segments of check 9 -> check11/material/material.mp4 and plan.json
  python run.py openshorts   clips of CLIPS through recut.perform_recut(layout_plan=...)
  python run.py autoclip     the same clips through `autoclip ingest` + `autoclip render --plan`
  python run.py check        size, length and likeness to the clips of check 9 -> check11/result.json

plan.json: [{"start", "end", "label", "crop" | "cam_crop", "screen_crop"}] in seconds of material.mp4;
it is the detect.json of check 9 moved onto the material timeline.
"""
import json
import os
import re
import shutil
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from common.paths import DATA, TOOLS  # noqa: E402

OUT = DATA / "check11"
MATERIAL = OUT / "material" / "material.mp4"
PLAN = OUT / "material" / "plan.json"
SEGMENTS = ["04", "07", "14"]  # segments of check 9 with a scene change the detector got right
SEG_LEN = 30
# clip -> stretches of the material, seconds. The first three are whole segments (11.2);
# the last two are the same material with changed boundaries (11.3).
CLIPS = {
    "04": [(0, 30)],
    "07": [(30, 60)],
    "14": [(60, 90)],
    "04_new_bounds": [(3, 22)],
    "two_stretches": [(5, 15), (66, 80)],
}
# no video card: it is busy with the measurements of another session
NO_GPU = {"CUDA_VISIBLE_DEVICES": "-1", "GPU_DECODE": "0", "FFMPEG_ENCODER": "x264", "AUTOCLIP_VIDEO_ENCODER": "x264"}

OPENSHORTS_CALL = """
import json, os, sys, time
import recut
job = json.loads(sys.argv[1])
t0 = time.time()
served, _ = recut.perform_recut(input_path=job["src"], segments=job["segments"], output_dir=job["dir"],
                                clean_name=job["name"], layout_plan=job["plan"])
for suffix in ("", ".layout.json"):
    os.replace(os.path.join(job["dir"], served + suffix), os.path.join(job["dir"], job["name"] + suffix))
print("main imported:", "main" in sys.modules, "seconds:", round(time.time() - t0, 1))
"""


def material_plan(detected, segments=SEGMENTS, seg_len=SEG_LEN):
    """Scenes of the chosen check 9 segments, back to back on one timeline."""
    by_id = {s["id"]: s for s in detected}
    plan = []
    for k, seg_id in enumerate(segments):
        for scene in by_id[seg_id]["scenes"]:
            plan.append({**scene, "start": round(scene["start"] + k * seg_len, 3), "end": round(scene["end"] + k * seg_len, 3)})
    return plan


def material():
    MATERIAL.parent.mkdir(parents=True, exist_ok=True)
    detected = json.loads((DATA / "check09" / "detect.json").read_text(encoding="utf-8"))
    by_id = {s["id"]: s for s in detected}
    cmd, graph = ["ffmpeg", "-v", "error", "-y"], ""
    for k, seg_id in enumerate(SEGMENTS):
        seg = by_id[seg_id]
        assert seg["dur"] == SEG_LEN, seg
        cmd += ["-ss", str(seg["start"]), "-t", str(SEG_LEN), "-i", str(DATA / "check05" / seg["rec"] / f"{seg['rec']}_full.mp4")]
        graph += f"[{k}:v][{k}:a]"
    cmd += ["-filter_complex", graph + f"concat=n={len(SEGMENTS)}:v=1:a=1[v][a]", "-map", "[v]", "-map", "[a]",
            "-c:v", "libx264", "-preset", "fast", "-crf", "16", "-c:a", "aac", "-b:a", "160k", str(MATERIAL)]
    subprocess.run(cmd, check=True)
    PLAN.write_text(json.dumps(material_plan(detected), indent=1), encoding="utf-8")
    print(MATERIAL, PLAN)


def engine_env(**extra):
    return {**os.environ, **NO_GPU, "PYTHONIOENCODING": "utf-8", **extra}


def openshorts():
    out = OUT / "openshorts_plan"
    out.mkdir(exist_ok=True)
    plan = json.loads(PLAN.read_text(encoding="utf-8"))
    for name, stretches in CLIPS.items():
        job = {"src": str(MATERIAL), "dir": str(out), "name": f"openshorts_{name}.mp4", "plan": plan,
               "segments": [{"start": a, "end": b} for a, b in stretches]}
        res = subprocess.run([str(TOOLS / "openshorts-venv" / "Scripts" / "python.exe"), "-c", OPENSHORTS_CALL, json.dumps(job)],
                             cwd=TOOLS / "openshorts", env=engine_env(), capture_output=True, text=True, encoding="utf-8")
        print(name, res.stdout.strip().splitlines()[-1:] or res.stderr[-800:], flush=True)
        res.check_returncode()


def autoclip():
    out = OUT / "autoclip_plan"
    out.mkdir(exist_ok=True)
    env = engine_env(AUTOCLIP_DATA_DIR=str(out / "data"))
    exe = str(TOOLS / "autoclip-venv" / "Scripts" / "autoclip.exe")

    def call(*args):
        t0 = time.time()
        res = subprocess.run([exe, *args], env=env, capture_output=True, text=True, encoding="utf-8")
        found = re.search(r"\{.*\}", res.stdout, re.S)  # the CLI prints one JSON object, sometimes after log lines
        answer = json.loads(found.group(0)) if found else {}
        if not answer.get("ok"):
            sys.exit(f"autoclip {args[0]} failed: {res.stdout[-800:]} {res.stderr[-800:]}")
        return answer, round(time.time() - t0, 1)

    ingest_file = out / "ingest.json"
    # the source is brought in once (again only after a new `material`); every render after that starts from the plan
    if not ingest_file.exists() or ingest_file.stat().st_mtime < MATERIAL.stat().st_mtime:
        answer, _ = call("ingest", str(MATERIAL), "--no-transcribe")
        ingest_file.write_text(json.dumps(answer, ensure_ascii=False, indent=1), encoding="utf-8")
    project = json.loads(ingest_file.read_text(encoding="utf-8"))["project_id"]
    plan = json.loads(PLAN.read_text(encoding="utf-8"))
    for name, stretches in CLIPS.items():
        plan_file = out / f"plan_{name}.json"
        plan_file.write_text(json.dumps({
            "clips": [{"id": "c", "title": name, "scenes": [{"start": a, "end": b} for a, b in stretches]}],
            "platforms": ["tiktok"], "subtitles": False, "layout_plan": plan}), encoding="utf-8")
        answer, seconds = call("render", project, "--plan", str(plan_file), "--no-kits")
        shutil.copyfile(answer["outputs"][0]["video_path"], out / f"autoclip_{name}.mp4")
        print(name, "llm_calls:", answer["llm_calls"], "seconds:", seconds, flush=True)


def probe(path):
    out = subprocess.run(["ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries",
                          "stream=width,height,r_frame_rate:format=duration", "-of", "json", str(path)],
                         capture_output=True, text=True, check=True).stdout
    info = json.loads(out)
    s = info["streams"][0]
    return {"width": s["width"], "height": s["height"], "fps": s["r_frame_rate"], "seconds": round(float(info["format"]["duration"]), 2)}


def ssim(clip, reference):
    """Likeness of two clips, 30 frames a second, 0..1; 1 is the same picture."""
    res = subprocess.run(["ffmpeg", "-v", "info", "-i", str(clip), "-i", str(reference), "-lavfi",
                          "[0:v]fps=30,scale=540:960[a];[1:v]fps=30,scale=540:960[b];[a][b]ssim=shortest=1", "-an", "-f", "null", "-"],
                         capture_output=True, text=True, encoding="utf-8", errors="replace")
    found = re.search(r"All:([0-9.]+)", res.stderr)
    return float(found.group(1)) if found else None


def check():
    result = {}
    for engine in ("openshorts", "autoclip"):
        for name, stretches in CLIPS.items():
            clip = OUT / f"{engine}_plan" / f"{engine}_{name}.mp4"
            row = probe(clip)  # a missing clip stops the check: every engine renders every clip
            row["expected_seconds"] = sum(b - a for a, b in stretches)
            row["length_ok"] = abs(row["seconds"] - row["expected_seconds"]) <= 0.1
            reference = DATA / "check09" / "clips" / f"09_{name}.mp4"
            if reference.exists():  # only the whole segments have a clip of check 9 to compare with
                row["ssim_to_check09"] = ssim(clip, reference)
            result[clip.name] = row
            print(clip.name, row)
    (OUT / "result.json").write_text(json.dumps(result, indent=1), encoding="utf-8")


def _selfcheck():
    detected = [{"id": "04", "scenes": [{"start": 0, "end": 8.917, "label": "screen_cam"}, {"start": 8.917, "end": 30, "label": "face"}]},
                {"id": "07", "scenes": [{"start": 0, "end": 30, "label": "face"}]}]
    plan = material_plan(detected, ["04", "07"])
    assert [(p["start"], p["end"]) for p in plan] == [(0, 8.917), (8.917, 30), (30, 60)], plan
    assert all(0 <= a < b <= SEG_LEN * len(SEGMENTS) for stretches in CLIPS.values() for a, b in stretches)
    print("run: ok")


if __name__ == "__main__":
    cmd = sys.argv[1] if len(sys.argv) == 2 else ""
    if cmd in ("material", "openshorts", "autoclip", "check"):
        OUT.mkdir(exist_ok=True)
        globals()[cmd]()
    elif cmd == "selfcheck":
        _selfcheck()
    else:
        sys.exit(__doc__)
