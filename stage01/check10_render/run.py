"""Check 10: render time of a vertical clip with word subtitles, by encoder.

One ffmpeg run per variant: the 90 s material of check 11 (three segments of the recordings), the layout
plan of check 9 as the filter graph of check 9 (scene.filtergraph), subtitles burned by libass.
The subtitles are made up (a word every 0.4 s): the material has no transcript, and the cost of drawing
does not depend on what the words are.

  python run.py cpu    libx264 variants, processor only -> check10/result.json
  python run.py gpu    h264_nvenc variants. ONLY when the video card is free (plan/STAGE_01.md, 2.5)
  python run.py selfcheck

Needs numpy (through check09_frame/scene.py): use the python of the OpenShorts environment, as check 9 does.
Run one at a time with nothing else heavy on the PC; the result records the processor load before the run.
"""
import json
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "check09_frame"))
from common.paths import DATA  # noqa: E402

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


def cpu_load():
    out = subprocess.run(["powershell", "-NoProfile", "-Command", "(Get-CimInstance Win32_Processor).LoadPercentage"],
                         capture_output=True, text=True).stdout.split()
    return int(out[0]) if out else None


def run(kind):
    OUT.mkdir(exist_ok=True)
    (OUT / "subs.ass").write_text(ass(SECONDS), encoding="utf-8")
    pieces = json.loads(PLAN.read_text(encoding="utf-8"))
    pieces[-1]["end"] = SECONDS + 1  # as in check 9: the last frames are not lost to rounding
    graph = sc.filtergraph(pieces) + ";[v]subtitles=subs.ass[vs]"  # a bare file name: ffmpeg runs in OUT
    result_file = OUT / "result.json"
    result = json.loads(result_file.read_text(encoding="utf-8")) if result_file.exists() else {}
    for name, codec in VARIANTS[kind].items():
        clip = OUT / f"{name}.mp4"
        load = cpu_load()
        t0 = time.perf_counter()
        subprocess.run(["ffmpeg", "-v", "error", "-y", "-i", str(MATERIAL), "-filter_complex", graph, "-map", "[vs]", "-map", "0:a",
                        *codec, *AUDIO, clip.name], cwd=OUT, check=True)
        spent = time.perf_counter() - t0
        result[name] = {"seconds": round(spent, 1), "seconds_per_clip_minute": round(spent / SECONDS * 60, 1),
                        "megabytes": round(clip.stat().st_size / 1e6, 1), "megabytes_per_clip_minute": round(clip.stat().st_size / 1e6 / SECONDS * 60, 1),
                        "cpu_load_before_percent": load, "when": time.strftime("%Y-%m-%d %H:%M")}
        print(name, result[name], flush=True)
        result_file.write_text(json.dumps(result, indent=1), encoding="utf-8")


def _selfcheck():
    text = ass(1.2)
    assert text.count("Dialogue:") == 3 and "0:00:00.40,0:00:00.80,W,скорости" in text, text
    assert _stamp(3725.5) == "1:02:05.50"
    assert not set(VARIANTS["cpu"]) & set(VARIANTS["gpu"]) and all("nvenc" not in " ".join(v) for v in VARIANTS["cpu"].values())
    print("run: ok")


if __name__ == "__main__":
    cmd = sys.argv[1] if len(sys.argv) == 2 else ""
    if cmd in VARIANTS:
        run(cmd)
    elif cmd == "selfcheck":
        _selfcheck()
    else:
        sys.exit(__doc__)
