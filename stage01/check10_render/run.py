"""Check 10: render time of a vertical clip with word subtitles, by encoder.

Three ffmpeg runs per variant, the median counts: the 90 s material of check 11 (three segments of the recordings), the layout
plan of check 9 as the filter graph of check 9 (scene.filtergraph), subtitles burned by libass.
The subtitles are made up (a word every 0.4 s): the material has no transcript, and the cost of drawing
does not depend on what the words are.

  python run.py cpu          step 10.1, libx264 variants, processor only -> check10/measure.json
  python run.py gpu          step 10.1, h264_nvenc variants. ONLY when the video card is free (plan/STAGE_01.md, 2.5)
  python run.py clips cpu    step 10.2: the 15 segments of check 9 cut from the recordings by our own ffmpeg run and
  python run.py clips gpu    by both patched engines (check 11) -> check10/clips.json
  python run.py selfcheck

Every run is below normal priority and continues where it stopped: a finished variant is kept, delete
measure.json or clips.json to measure anew.

Needs numpy (through check09_frame/scene.py): use the python of the OpenShorts environment, as check 9 does.
Run one at a time with nothing else heavy on the PC; the result records the processor load before the run.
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
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "check09_frame"))
from common.paths import DATA, TOOLS  # noqa: E402

import scene as sc  # noqa: E402

OUT = DATA / "check10"
MATERIAL = DATA / "check11" / "material" / "material.mp4"
PLAN = DATA / "check11" / "material" / "plan.json"
SECONDS = 90
AUDIO = ["-c:a", "aac", "-b:a", "160k"]
VARIANTS = {
    "cpu": {
        "x264_veryfast_60": ["-c:v", "libx264", "-preset", "veryfast", "-crf", "20"],
        "x264_medium_60": ["-c:v", "libx264", "-preset", "medium", "-crf", "20"],
        "x264_veryfast_30": ["-r", "30", "-c:v", "libx264", "-preset", "veryfast", "-crf", "20"],
    },
    "gpu": {
        "nvenc_p4_60": ["-c:v", "h264_nvenc", "-preset", "p4", "-rc", "vbr", "-cq", "23", "-b:v", "0"],
        "nvenc_p6_60": ["-c:v", "h264_nvenc", "-preset", "p6", "-rc", "vbr", "-cq", "23", "-b:v", "0"],
        "nvenc_p4_30": ["-r", "30", "-c:v", "h264_nvenc", "-preset", "p4", "-rc", "vbr", "-cq", "23", "-b:v", "0"],
    },
}


def _stamp(t):
    return f"{int(t // 3600)}:{int(t // 60 % 60):02d}:{t % 60:05.2f}"


def ass(seconds, step=0.4):
    """Word subtitles for a 1080x1920 frame: one word at a time, in the lower third."""
    head = ("[Script Info]\nScriptType: v4.00+\nPlayResX: 1080\nPlayResY: 1920\n\n[V4+ Styles]\n"
            "Format: Name, Fontname, Fontsize, PrimaryColour, OutlineColour, Bold, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV\n"
            "Style: W,Arial,96,&H00FFFFFF,&H00000000,-1,1,6,0,2,60,60,480\n\n[Events]\n"
            "Format: Layer, Start, End, Style, Text\n")
    words = ["проверка", "скорости", "рендера", "субтитры", "по", "словам"]
    n = round(seconds / step)
    return head + "".join(f"Dialogue: 0,{_stamp(k * step)},{_stamp((k + 1) * step)},W,{words[k % len(words)]}\n" for k in range(n))


BELOW_NORMAL = getattr(subprocess, "BELOW_NORMAL_PRIORITY_CLASS", 0)  # child processes inherit it; the user works at the PC
REPEATS = 3
SEGMENTS = [f"{k:02d}" for k in range(1, 16)]  # step 10.2: the 15 segments of check 9, 30 s each, cut straight from the recordings
OWN = {"own_x264": VARIANTS["cpu"]["x264_veryfast_60"], "own_nvenc": VARIANTS["gpu"]["nvenc_p4_60"]}
ENGINE_ENV = {
    "x264": {"CUDA_VISIBLE_DEVICES": "-1", "GPU_DECODE": "0", "FFMPEG_ENCODER": "x264", "AUTOCLIP_VIDEO_ENCODER": "x264"},
    "nvenc": {"FFMPEG_ENCODER": "nvenc"},  # AutoClip picks the hardware encoder itself
}
CLIP_VARIANTS = {"cpu": ["own_x264", "openshorts_x264", "autoclip_x264"], "gpu": ["own_nvenc", "openshorts_nvenc", "autoclip_nvenc"]}

OPENSHORTS_CLIPS = """
import json, os, sys, time
import recut
out = []
for job in json.loads(open(sys.argv[1], encoding="utf-8").read()):
    t0 = time.perf_counter()
    served, _ = recut.perform_recut(input_path=job["src"], segments=job["segments"], output_dir=job["dir"],
                                    clean_name=job["name"], layout_plan=job["plan"])
    os.replace(os.path.join(job["dir"], served), os.path.join(job["dir"], job["name"]))
    out.append(round(time.perf_counter() - t0, 2))
print("SECONDS", json.dumps(out), "main imported:", "main" in sys.modules)
"""


def state():
    """Load of the PC before a run: the measurement is honest only together with it."""
    cpu = subprocess.run(["powershell", "-NoProfile", "-Command", "(Get-CimInstance Win32_Processor).LoadPercentage"],
                         capture_output=True, text=True).stdout.split()
    gpu = subprocess.run(["nvidia-smi", "--query-gpu=utilization.gpu,memory.used", "--format=csv,noheader,nounits"],
                         capture_output=True, text=True).stdout.strip().split(", ")
    return {"cpu_percent": int(cpu[0]) if cpu else None, "gpu_percent": int(gpu[0]) if len(gpu) == 2 else None,
            "gpu_memory_mb": int(gpu[1]) if len(gpu) == 2 else None}


def median(values):
    return sorted(values)[len(values) // 2]


def load_result(name):
    f = OUT / name
    return f, (json.loads(f.read_text(encoding="utf-8")) if f.exists() else {})


def save(f, result):
    f.write_text(json.dumps(result, ensure_ascii=False, indent=1), encoding="utf-8")


def run(kind):
    """Step 10.1. A variant already in measure.json is not run again: delete the file to measure anew."""
    OUT.mkdir(exist_ok=True)
    (OUT / "subs.ass").write_text(ass(SECONDS), encoding="utf-8")
    pieces = json.loads(PLAN.read_text(encoding="utf-8"))
    pieces[-1]["end"] = SECONDS + 1  # as in check 9: the last frames are not lost to rounding
    plain = sc.filtergraph(pieces)
    graph = plain + ";[v]subtitles=subs.ass[vs]"  # a bare file name: ffmpeg runs in OUT
    variants = {name: (graph, "[vs]", codec) for name, codec in VARIANTS[kind].items()}
    first = next(iter(VARIANTS[kind]))
    variants[first + "_no_subtitles"] = (plain, "[v]", VARIANTS[kind][first])  # what the subtitles cost
    result_file, result = load_result("measure.json")
    for name, (g, label, codec) in variants.items():
        if name in result:
            print(name, "kept", flush=True)
            continue
        clip = OUT / f"{name}.mp4"
        before, times = state(), []
        for _ in range(REPEATS):
            t0 = time.perf_counter()
            subprocess.run(["ffmpeg", "-v", "error", "-y", "-i", str(MATERIAL), "-filter_complex", g, "-map", label, "-map", "0:a",
                            *codec, *AUDIO, clip.name], cwd=OUT, check=True, creationflags=BELOW_NORMAL)
            times.append(round(time.perf_counter() - t0, 1))
        spent = median(times)
        result[name] = {"seconds_runs": times, "seconds": spent, "seconds_per_clip_minute": round(spent / SECONDS * 60, 1),
                        "megabytes_per_clip_minute": round(clip.stat().st_size / 1e6 / SECONDS * 60, 1),
                        "before": before, "priority": "below normal", "when": time.strftime("%Y-%m-%d %H:%M")}
        print(name, result[name], flush=True)
        save(result_file, result)


def clip_jobs(folder):
    """The segments of check 9 as clips of their recordings: boundaries and the layout plan in recording seconds."""
    detected = json.loads((DATA / "check09" / "detect.json").read_text(encoding="utf-8"))
    jobs = []
    for seg in detected:
        if seg["id"] not in SEGMENTS:
            continue
        plan = [{**s, "start": s["start"] + seg["start"], "end": s["end"] + seg["start"]} for s in seg["scenes"]]
        jobs.append({"id": seg["id"], "rec": seg["rec"], "src": str(DATA / "check05" / seg["rec"] / f"{seg['rec']}_full.mp4"),
                     "start": seg["start"], "dur": seg["dur"], "scenes": seg["scenes"], "plan": plan,
                     "segments": [{"start": seg["start"], "end": seg["start"] + seg["dur"]}],
                     "dir": str(folder), "name": f"{seg['id']}.mp4"})
    return jobs


def clips_own(jobs, codec):
    times = []
    for job in jobs:
        pieces = [dict(s) for s in job["scenes"]]
        pieces[-1]["end"] = job["dur"] + 1
        t0 = time.perf_counter()
        subprocess.run(["ffmpeg", "-v", "error", "-y", "-ss", str(job["start"]), "-t", str(job["dur"]), "-i", job["src"],
                        "-filter_complex", sc.filtergraph(pieces), "-map", "[v]", "-map", "0:a", "-map_chapters", "-1",
                        "-map_metadata", "-1", *codec, *AUDIO,  # chapters and tags of the recording stay out of the clip
                        str(Path(job["dir"]) / job["name"])], check=True, creationflags=BELOW_NORMAL)
        times.append(round(time.perf_counter() - t0, 2))
    return {"clip_seconds": times}


def clips_openshorts(jobs, env):
    jobs_file = OUT / "openshorts_jobs.json"
    jobs_file.write_text(json.dumps(jobs), encoding="utf-8")
    t0 = time.perf_counter()
    res = subprocess.run([str(TOOLS / "openshorts-venv" / "Scripts" / "python.exe"), "-c", OPENSHORTS_CLIPS, str(jobs_file)],
                         cwd=TOOLS / "openshorts", env=env, capture_output=True, text=True, encoding="utf-8", errors="replace",
                         creationflags=BELOW_NORMAL)
    line = next((x for x in res.stdout.splitlines() if x.startswith("SECONDS ")), None)
    if res.returncode or not line:
        sys.exit(f"openshorts failed: {res.stdout[-600:]} {res.stderr[-600:]}")
    encoder = next((x.split("video encoder:")[1].strip() for x in res.stdout.splitlines() if "video encoder:" in x), None)
    return {"clip_seconds": json.loads(line.split(" ", 1)[1].split("]")[0] + "]"), "process_seconds": round(time.perf_counter() - t0, 1),
            "encoder": encoder}


def clips_autoclip(jobs, env, folder):
    env = {**env, "AUTOCLIP_DATA_DIR": str(OUT / "autoclip_data")}  # one data folder: a recording is brought in once
    exe = str(TOOLS / "autoclip-venv" / "Scripts" / "autoclip.exe")

    def call(*args):
        t0 = time.perf_counter()
        res = subprocess.run([exe, *args], env=env, capture_output=True, text=True, encoding="utf-8", errors="replace",
                             creationflags=BELOW_NORMAL)
        found = re.search(r"\{.*\}", res.stdout, re.S)
        answer = json.loads(found.group(0)) if found else {}
        if not answer.get("ok"):
            sys.exit(f"autoclip {args[0]} failed: {res.stdout[-600:]} {res.stderr[-600:]}")
        return answer, round(time.perf_counter() - t0, 1)

    projects_file, projects = load_result("autoclip_projects.json")
    out = {"ingest_seconds": {}, "render_seconds": {}}  # ingest is reported apart: it happens once per recording
    for rec in sorted({j["rec"] for j in jobs}):
        mine = [j for j in jobs if j["rec"] == rec]
        if rec not in projects:
            answer, seconds = call("ingest", mine[0]["src"], "--no-transcribe")
            projects[rec] = {"project_id": answer["project_id"], "ingest_seconds": seconds}
            save(projects_file, projects)
        out["ingest_seconds"][rec] = projects[rec]["ingest_seconds"]
        plan_file = OUT / f"autoclip_plan_{rec}.json"
        plan_file.write_text(json.dumps({
            "clips": [{"id": f"c{j['id']}", "title": j["id"], "start": j["start"], "end": j["start"] + j["dur"]} for j in mine],
            "platforms": ["tiktok"], "subtitles": False,
            "layout_plan": sorted((p for j in mine for p in j["plan"]), key=lambda p: p["start"])}), encoding="utf-8")
        answer, seconds = call("render", projects[rec]["project_id"], "--plan", str(plan_file), "--no-kits")
        out["render_seconds"][rec] = seconds
        for j, made in zip(mine, answer["outputs"]):
            shutil.copyfile(made["video_path"], folder / j["name"])
    cache = OUT / "autoclip_data" / "encoder_probe_cache.json"
    forced = env.get("AUTOCLIP_VIDEO_ENCODER") == "x264"
    probed = json.loads(cache.read_text(encoding="utf-8")).get("encoder") if cache.exists() else "unknown: no probe file"
    out["encoder"] = "libx264 (forced by AUTOCLIP_VIDEO_ENCODER)" if forced else probed
    out["seconds"] = round(sum(out["render_seconds"].values()), 1)  # renders only, the same in both variants
    return out


def clips(kind):
    """Step 10.2. A variant already in clips.json is not run again."""
    OUT.mkdir(exist_ok=True)
    result_file, result = load_result("clips.json")
    for name in CLIP_VARIANTS[kind]:
        if name in result:
            print(name, "kept", flush=True)
            continue
        folder = OUT / f"clips_{name}"
        folder.mkdir(exist_ok=True)
        jobs = clip_jobs(folder)
        env = {**os.environ, "PYTHONIOENCODING": "utf-8", "PYTHONUTF8": "1", **ENGINE_ENV[name.split("_")[1]]}
        before, t0 = state(), time.perf_counter()
        if name.startswith("own"):
            row = clips_own(jobs, OWN[name])
        elif name.startswith("openshorts"):
            row = clips_openshorts(jobs, env)
        else:
            row = clips_autoclip(jobs, env, folder)
        spent = row.pop("seconds", time.perf_counter() - t0)
        minutes = sum(j["dur"] for j in jobs) / 60
        made = [folder / j["name"] for j in jobs]
        assert all(m.exists() and m.stat().st_size > 100000 for m in made), name
        row.update({"clips": len(jobs), "clip_minutes": minutes, "seconds": round(spent, 1),
                    "seconds_per_clip_minute": round(spent / minutes, 1),
                    "megabytes_per_clip_minute": round(sum(m.stat().st_size for m in made) / 1e6 / minutes, 1),
                    "before": before, "priority": "below normal", "when": time.strftime("%Y-%m-%d %H:%M")})
        result[name] = row
        print(name, row, flush=True)
        save(result_file, result)


def _selfcheck():
    text = ass(1.2)
    assert text.count("Dialogue:") == 3 and "0:00:00.40,0:00:00.80,W,скорости" in text, text
    assert _stamp(3725.5) == "1:02:05.50"
    assert not set(VARIANTS["cpu"]) & set(VARIANTS["gpu"]) and all("nvenc" not in " ".join(v) for v in VARIANTS["cpu"].values())
    assert median([3.0, 1.0, 2.0]) == 2.0 and set(OWN) | {"openshorts_x264"} <= {v for vs in CLIP_VARIANTS.values() for v in vs}
    print("run: ok")


if __name__ == "__main__":
    cmd = sys.argv[1] if len(sys.argv) in (2, 3) else ""
    if cmd in VARIANTS and len(sys.argv) == 2:
        run(cmd)
    elif cmd == "clips" and sys.argv[2:] and sys.argv[2] in CLIP_VARIANTS:
        clips(sys.argv[2])
    elif cmd == "selfcheck":
        _selfcheck()
    else:
        sys.exit(__doc__)
