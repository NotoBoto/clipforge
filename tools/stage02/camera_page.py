"""The page where the user confirms the camera windows of К1 (docs/PIPELINE_SPEC.md, CH-4): right - the frame is right, left - it is not.

  python camera_page.py make     cards from the segments of stage 1: a frame with the window outlined, then the same place enlarged
  python camera_page.py serve    the page on http://127.0.0.1:8731, this PC only; Ctrl+C to stop

Everything lies in app-dev/camera: camera.json (the windows shown), clips, answers.json. An answer changes no profile:
a window is confirmed only when there is "ok": true for it here and the session that writes the profile takes it from camera.json.
"""
import json
import subprocess
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "stage01"))
from common import swipe  # noqa: E402
from common.paths import BASE  # noqa: E402

OUT = BASE.parent / "app-dev" / "camera"
SAVED = BASE / "check09_place"
PORT = 8731
FORM = {"title": "Рамки камеры", "group": "Канал", "right": "рамка верная", "left": "рамка неверная",
        "groups": [{"key": "wrong", "title": "Что не так", "multi": True, "when": False, "need": True,
                    "options": [["cuts", "обрезает камеру"], ["extra", "захватывает лишнее"], ["shifted", "сдвинута в сторону"],
                                ["not_camera", "здесь не камера"], ["old", "окошко теперь в другом месте"]]}]}


def read(name, otherwise):
    path = OUT / name
    return json.loads(path.read_text(encoding="utf-8")) if path.exists() else otherwise


def make():
    if (OUT / "answers.json").exists():
        sys.exit(f"there are answers already, the cards stay as they are: {OUT}")
    (OUT / "clips").mkdir(parents=True, exist_ok=True)
    windows = json.loads((SAVED / "place.json").read_text(encoding="utf-8"))["cams"]
    segs = json.loads((SAVED / "detect.json").read_text(encoding="utf-8"))
    cards = []
    for n, (x, y, w, h) in enumerate(windows):
        seg, scene = next((g, s) for g in segs for s in g["scenes"] if s.get("cam_box") == [x, y, w, h])
        at = seg["start"] + (scene["start"] + scene["end"]) / 2
        # the outline is drawn outside the window: its own border stays visible
        box = f"{w + 8}:{h + 8}:yellow:4"
        # enlarged with 60 pixels around it; pad: the window may touch the edge of the frame
        near = (f"pad=iw+120:ih+120:60:60:0x303030,drawbox={x + 56}:{y + 56}:{box},crop={w + 120}:{h + 120}:{x}:{y},"
                "scale=1920:1080:force_original_aspect_ratio=decrease,pad=1920:1080:-1:-1,setsar=1")
        graph = (f"[0:v]trim=end_frame=1,split[a][b];[a]drawbox={x - 4}:{y - 4}:{box},loop=119:1,setpts=N/30/TB[whole];"
                 f"[b]{near},loop=119:1,setpts=N/30/TB[near];[whole][near]concat,format=yuv420p")
        subprocess.run(["ffmpeg", "-nostdin", "-v", "error", "-y", "-ss", str(at), "-i", str(BASE / "check05" / seg["rec"] / f"{seg['rec']}_full.mp4"),
                        "-filter_complex", graph, "-an", "-r", "30", "-c:v", "libx264", "-movflags", "+faststart", str(OUT / "clips" / f"window{n}.mp4")],
                       check=True)
        cards.append({"id": f"window{n}", "group": "К1", "video": True, "window": [x, y, w, h],
                      "lines": [["Окошко камеры", f"{n + 1}: весь кадр, потом оно же крупно. Камера должна быть внутри жёлтой рамки целиком и без лишнего."]]})
    swipe.write_json(OUT / "camera.json", cards)
    print(len(cards), "cards:", OUT)


def save(card, answer):
    swipe.write_json(OUT / "answers.json", {**read("answers.json", {}), card: answer})


if __name__ == "__main__":
    if sys.argv[1:] == ["make"]:
        make()
    elif sys.argv[1:] == ["serve"]:
        swipe.serve(PORT, FORM, lambda: read("camera.json", []), lambda: read("answers.json", {}), save, lambda card: OUT / "clips" / f"{card}.mp4")
    else:
        sys.exit(__doc__)
