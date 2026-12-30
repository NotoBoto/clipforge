"""The page where the user confirms the places of the streamer's banners, a set for every kind of scene.

  python tools/stage02/banner_page.py make      cards from the recordings named in places.json
  python tools/stage02/banner_page.py           serves http://127.0.0.1:8736, this PC only; Ctrl+C to stop
  python tools/stage02/banner_page.py selftest
  --out FOLDER   another folder (a copy for trying the page)

Everything lies in app-dev/banner_places, not here: the places belong to a channel. places.json is written by the session:
  scenes  {scene: [{"name", "place": [x, y, width, height], "on"}]}, the scenes are the labels of worker/clipforge_worker/scene.py:
          face, screen, screen_cam0, screen_cam1; points of a 1920x1080 frame, even numbers; "on": false - kept, but not blurred
  shots   [{"id", "scene", "video", "at", "line"}]: a card each, SECONDS of the recording from "at"
cards.json and clips are made from it, answers.json is written by the page. An answer changes no profile.
"""
import argparse
import json
import subprocess
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "stage01"))
from common import swipe  # noqa: E402
from common.paths import BASE  # noqa: E402

PORT = 8736  # 8731-8735 are the other pages of stage 2
SECONDS = 6
NAMES = {"face": "Камера на весь кадр", "screen": "Общий план и заставка", "screen_cam0": "Браузер и видео", "screen_cam1": "Игра"}
FORM = {"title": "Размытие баннеров", "group": "Канал", "right": "да, так размывать", "left": "нет",
        "groups": [{"key": "wrong", "title": "Что не так", "multi": True, "when": False, "need": True,
                    "options": [["small", "рамка мала"], ["big", "рамка велика"], ["extra", "лишняя рамка"], ["missed", "баннер пропущен"],
                                ["other", "другое: раскройте «Другое» ниже"]]}]}


def read(path: Path, otherwise=None):
    return otherwise if otherwise is not None and not path.exists() else json.loads(path.read_text(encoding="utf-8"))


def blur(places: list[list[int]], source: str, out: str) -> str:
    """The places blurred, the rest of the frame as it was."""
    parts = [f"[{source}]split={len(places) + 1}[{out}0]" + "".join(f"[{out}c{n}]" for n in range(len(places)))]
    for n, (x, y, w, h) in enumerate(places):
        last = out if n + 1 == len(places) else f"{out}{n + 1}"
        parts += [f"[{out}c{n}]crop={w}:{h}:{x}:{y},gblur=sigma=30:steps=3[{out}b{n}]", f"[{out}{n}][{out}b{n}]overlay={x}:{y}[{last}]"]
    return ";".join(parts)


def graph(places: list[list[int]]) -> str:
    """Left with the frames drawn, right blurred: the whole picture first, then every place near."""
    count = len(places) + 1
    boxes = ",".join(f"drawbox={x}:{y}:{w}:{h}:yellow:4" for x, y, w, h in places)
    parts = ["[0:v]fps=30,setsar=1,split[in][raw]", f"[in]{boxes},split={count}" + "".join(f"[l{n}]" for n in range(count)),
             blur(places, "raw", "soft"), f"[soft]split={count}" + "".join(f"[r{n}]" for n in range(count))]
    for n in range(count):
        near = ""
        if n:
            x, y, w, h = places[n - 1]
            left, top = max(0, x - 100), max(0, y - 100)
            near = f"crop={min(1920, x + w + 100) - left}:{min(1080, y + h + 100) - top}:{left}:{top},"
        fit = f"{near}scale=950:540:force_original_aspect_ratio=decrease,pad=950:540:-1:-1:0x303030,setsar=1"
        parts.append(f"[l{n}]{fit}[a{n}];[r{n}]{fit}[b{n}];[a{n}][b{n}]hstack[p{n}]")
    return ";".join(parts) + ";" + "".join(f"[p{n}]" for n in range(count)) + f"concat=n={count},format=yuv420p[v]"


def check(asked: dict) -> None:
    for scene, places in asked["scenes"].items():
        for x, y, w, h in (p["place"] for p in places):
            if scene not in NAMES or min(x, y) < 0 or min(w, h) <= 0 or x + w > 1920 or y + h > 1080 or any(v % 2 for v in (x, y, w, h)):
                raise SystemExit(f"a wrong place in {scene}: {[x, y, w, h]}")


def make(out: Path) -> None:
    if (out / "answers.json").exists():
        raise SystemExit(f"there are answers already, the cards stay as they are: {out}")
    asked = read(out / "places.json")
    check(asked)
    for shot in asked["shots"]:
        if not any(p["on"] for p in asked["scenes"][shot["scene"]]):
            raise SystemExit(f"no place is on in {shot['scene']}: turn one on or remove the card {shot['id']}")
    (out / "clips").mkdir(exist_ok=True)
    cards = []
    for shot in asked["shots"]:
        on = [p for p in asked["scenes"][shot["scene"]] if p["on"]]
        subprocess.run(["ffmpeg", "-nostdin", "-v", "error", "-y", "-ss", str(shot["at"]), "-t", str(SECONDS), "-i", shot["video"],
                        "-filter_complex", graph([p["place"] for p in on]), "-map", "[v]", "-an", "-c:v", "libx264", "-preset", "veryfast", "-crf", "20",
                        "-movflags", "+faststart", str(out / "clips" / f"{shot['id']}.mp4")],
                       check=True, creationflags=getattr(subprocess, "BELOW_NORMAL_PRIORITY_CLASS", 0))
        cards.append({"id": shot["id"], "group": "К1", "video": True, "lines": [
            [NAMES[shot["scene"]] + ".", "Слева рамки, справа как будет в клипе: сначала весь кадр, потом каждое место крупно."], ["", shot["line"]]]})
    swipe.write_json(out / "cards.json", cards)
    print(len(cards), "cards:", out)


def save(out: Path, card: str, answer: dict) -> None:
    swipe.write_json(out / "answers.json", {**read(out / "answers.json", {}), card: answer})


def selftest() -> None:
    import tempfile
    places = [[200, 100, 400, 200], [1500, 900, 420, 180]]
    with tempfile.TemporaryDirectory() as tmp:
        out = Path(tmp)
        video = out / "drawn.mp4"
        # black and white squares: a blurred place is gray, the rest stays black and white
        subprocess.run(["ffmpeg", "-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=s=1920x1080:r=30:d=7,format=gray,geq=lum='255*mod(floor(X/10)+floor(Y/10),2)'",
                        "-c:v", "libx264", "-preset", "ultrafast", "-crf", "10", "-pix_fmt", "yuv420p", str(video)], check=True)
        raw = subprocess.run(["ffmpeg", "-nostdin", "-v", "error", "-i", str(video), "-filter_complex", blur(places, "0:v", "s"), "-map", "[s]", "-frames:v", "1",
                              "-f", "rawvideo", "-pix_fmt", "gray", "-"], check=True, capture_output=True).stdout

        assert len(raw) == 1920 * 1080

        def spread(x: int, y: int) -> int:
            part = [raw[(y + j) * 1920 + x + i] for j in range(40) for i in range(40)]
            return max(part) - min(part)
        for x, y, w, h in places:
            assert max(near := [spread(*at) for at in ((x, y), (x + w - 40, y), (x, y + h - 40), (x + w // 2, y + h // 2))]) < 40, near
            assert spread(x - 40, y) > 200 and spread(x, y - 40) > 200
        assert spread(600, 100) > 200 and spread(200, 300) > 200

        asked = {"scenes": {"face": [{"name": "a", "place": p, "on": True} for p in places] + [{"name": "b", "place": [0, 0, 10, 10], "on": False}]},
                 "shots": [{"id": "face1", "scene": "face", "video": str(video), "at": 0, "line": "x"}]}
        swipe.write_json(out / "places.json", asked)
        make(out)
        got = subprocess.run(["ffprobe", "-v", "error", "-select_streams", "v", "-show_entries", "stream=width,height,nb_frames", "-of", "csv=p=0",
                              str(out / "clips" / "face1.mp4")], check=True, capture_output=True, text=True).stdout.strip()
        assert got == f"1900,540,{3 * SECONDS * 30}", got  # the whole frame and the two places that are on
        save(out, "face1", {"ok": False, "wrong": ["small"]})
        assert read(out / "answers.json") == {"face1": {"ok": False, "wrong": ["small"]}}
        (off := out / "off").mkdir()
        swipe.write_json(off / "places.json", {**asked, "scenes": {"face": [{"name": "a", "place": places[0], "on": False}]}})
        for call in (lambda: make(out), lambda: make(off), lambda: check({"scenes": {"face": [{"place": [1900, 0, 40, 40]}]}}), lambda: check({"scenes": {"x": [{"place": [0, 0, 4, 4]}]}})):
            try:
                call()
            except SystemExit:
                continue
            raise AssertionError("must be refused")
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", nargs="?", default="serve", choices=["serve", "make", "selftest"])
    ap.add_argument("--out", type=Path, default=BASE.parent / "app-dev" / "banner_places")
    a = ap.parse_args()
    if a.cmd == "selftest":
        selftest()
    elif a.cmd == "make":
        make(a.out)
    else:
        swipe.serve(PORT, FORM, lambda: read(a.out / "cards.json"), lambda: read(a.out / "answers.json", {}),
                    lambda card, answer: save(a.out, card, answer), lambda card: a.out / "clips" / f"{card}.mp4")
