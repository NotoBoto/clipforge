"""PROBE-1: can the program itself propose the camera window in every kind of scene of a recording.

  C:\\dev\\clipforge-data\\tools\\worker-venv\\Scripts\\python.exe -X utf8 tools/stage03/camera_probe.py COMMAND PART

  propose  every recording of the part -> PART/proposals.json
  cards    proposals.json -> PART/cards.json and PART/clips
  serve    the swipe page on http://127.0.0.1:8737, this PC only; Ctrl+C to stop
  count    the numbers, only when every card is answered
  known    proposals.json against the windows confirmed earlier (known.json); only for "tune", "tune2"

PART is "tune" (the recordings the rules and the numbers below were chosen on) or "check" (never looked at). After the first
check the rules were corrected once: "tune2" is all the recordings seen by then, "check2" is new ones. A check does not start
without bar.json: the bar is approved by the user before the first run. Everything lies in app-dev/probe_camera:
  sets.json   {"tune": [{"id", "video"}], "check": [...]}; for the other parts PART/sets.json: [{"id", "video"}]
  bar.json    {"text": the bar, "approved": the words of the user and the date}
  known.json  {"windows": [[x, y, width, height]], "recordings": {id: [numbers of the windows in it]}}
Only the processor, below the normal priority. The recordings are only read.
"""

import argparse
import ctypes
import json
import random
import subprocess
import sys
import time
from itertools import product
from pathlib import Path

import cv2
import numpy as np

ROOT = Path(__file__).resolve().parents[2]
sys.path[:0] = [str(ROOT / "stage01" / "check09_frame"), str(ROOT / "stage01"), str(ROOT / "worker")]
import scene as old  # noqa: E402  where a small face stays, of stage 1
from clipforge_worker import scene as sc  # noqa: E402
from common import swipe  # noqa: E402
from common.paths import BASE  # noqa: E402

OUT = BASE.parent / "app-dev" / "probe_camera"
PORT = 8737  # 8731-8736 are the pages of stage 2
W, H = 1920, 1080
# shortcut: 0.8 GB of memory, and a scene shorter than about 3 of 400 parts of a recording is missed; look closer around rare faces if it matters
SAMPLES = 400
LEAST = 3  # samples; a rarer window is not proposed
SHARE = 0.01  # of all samples: how often a small face is at one place to ask about it
WINDOW_SHARE = 0.02  # of all samples: a rarer "window" is a photo or a video on the screen; the program asks
STEP = 10  # of brightness between two neighbouring pixels: a border
CLEAR = 0.5  # how often every side of a window has to show, mean over its length and the samples
FIRM = 0.65  # a side seen less often than this is found, but doubtful
LINES = 12  # candidates for one side
REACH = 5  # sizes of the face: a side is no further from it
SAME = 12  # pixels: a side no further than this is the same side (PROBE-1)
PLAIN = 4  # cards of every kind without a frame, the most different ones: they show what was missed

BOX = {"groups": [{"key": "answer", "title": "Окошко с камерой в рамке?", "need": True,
                   "options": [["away", "Не там"], ["right", "Верно"], ["none", "Окошка нет"]]}], "sides": True}
NO_BOX = {"groups": [{"key": "answer", "title": "Есть ли здесь маленькое окошко с камерой стримера?", "need": True,
                      "options": [["window", "Окошко есть"], ["none", "Окошка нет"]]}], "sides": True}
FORM = {"title": "Окошко камеры", "group": "", "tap": True, **BOX}


def read(path, otherwise=None):
    return otherwise if otherwise is not None and not path.exists() else json.loads(path.read_text(encoding="utf-8"))


def same(a, b):
    return all(abs(p - q) <= SAME for p, q in zip(sides(a), sides(b), strict=True))


def sides(box):
    x, y, w, h = box
    return x, y, x + w, y + h


def often(grays):
    """How often a brightness step shows at every pixel, as sums from the corner: across columns, across rows."""
    part = grays[:: -(-len(grays) // 60)]
    gx, gy = np.zeros((H + 1, W + 1)), np.zeros((H + 1, W + 1))
    for gray in part:
        gray = gray.astype(np.int16)
        gx[1:, 2:] += np.abs(np.diff(gray, axis=1)) > STEP
        gy[2:, 1:] += np.abs(np.diff(gray, axis=0)) > STEP
    return gx.cumsum(axis=0) / len(part), gy.cumsum(axis=1) / len(part)


def doubts(grays, box):
    """The names of the sides that may be wrong: hardly seen, or the lines beside them go on past the corner.

    The outline of a window ends at its corners. A line that goes on belongs to something larger, a panel beside a camera that
    fades out, or there is a second possible side further out. A side on the edge of the frame has no border to judge."""
    gx, gy = often(grays)
    left, top, right, bottom = sides(box)

    def seen(v, a, b, size, sums):  # the strongest of the lines at v, between a and b
        return max((sums(u, a, b) for u in range(max(1, v - 2), min(size, v + 3))), default=0) if 0 < v < size and b > a else 0

    def across(u, a, b):
        return (gx[b, u + 1] - gx[a, u + 1]) / (b - a)

    def along(u, a, b):
        return (gy[u + 1, b] - gy[u + 1, a]) / (b - a)

    dx, dy = (right - left) // 5, (bottom - top) // 5
    past = {"left": (max(0, left - dx), left - 5), "right": (right + 5, min(W, right + dx)),
            "top": (max(0, top - dy), top - 5), "bottom": (bottom + 5, min(H, bottom + dy))}
    found = []
    for name, v in zip(("left", "top", "right", "bottom"), sides(box), strict=True):
        upright = name in ("left", "right")
        if v in (0, W if upright else H):
            continue
        own = seen(v, top, bottom, W, across) if upright else seen(v, left, right, H, along)
        ends = [seen(e, *past[name], H, along) for e in (top, bottom)] if upright else [seen(e, *past[name], W, across) for e in (left, right)]
        if own < FIRM or max(ends) >= CLEAR:
            found.append(name)
    return found


def window_at(grays, faces):
    """The smallest rectangle around a face that stays at one place, all four sides of which show often enough, or None.

    Not cam_box of stage 1: it takes the nearest line, and in a whole recording the scenes behind the window change."""
    x, y, w, h = (int(v) for v in np.median(np.array(faces), axis=0))
    gx, gy = often(grays)

    def across(v, top, bottom):  # a side on the edge of the frame has no border to see
        return 1.0 if v in (0, W) else (gx[bottom, v + 1] - gx[top, v + 1]) / (bottom - top)

    def along(v, left, right):
        return 1.0 if v in (0, H) else (gy[v + 1, right] - gy[v + 1, left]) / (right - left)

    def lines(values, seen):  # the strongest first: a border is one or two pixels wide
        return sorted((v for v in values if seen(v) >= CLEAR), key=lambda v: -seen(v))[:LINES]

    top, bottom, a, b = max(0, y - h // 3), min(H, y + h + h // 3), max(0, x - w // 3), min(W, x + w + w // 3)
    lefts = lines(range(max(0, x - REACH * w), a + 1), lambda v: across(v, top, bottom))
    rights = lines(range(b, min(W, x + w + REACH * w) + 1), lambda v: across(v, top, bottom))
    tops = lines(range(max(0, y - REACH * h), top + 1), lambda v: along(v, a, b))
    bottoms = lines(range(bottom, min(H, y + h + REACH * h) + 1), lambda v: along(v, a, b))
    good = []
    for left, right, up, down in product(lefts, rights, tops, bottoms):
        weakest = min(across(left, up, down), across(right, up, down), along(up, left, right), along(down, left, right))
        if weakest >= CLEAR and right - left >= 2 * w and (right - left, down - up) != (W, H):
            # of nearly equal ones a border that is seen wins over the edge of the frame, where there is nothing to see
            edges = (left == 0) + (right == W) + (up == 0) + (down == H)
            good.append(((right - left) * (down - up), (edges, -weakest), (left, up, right - left, down - up)))
    if not good:
        return None
    smallest = min(good)[0]
    return min((g for g in good if g[0] <= 1.05 * smallest), key=lambda g: g[1])[2]


def propose(faces, grays):
    """Faces and the gray picture of every sample -> ([windows], [label of the sample]).

    A label is one of clipforge_worker.scene.label_at, or "unsure": a small face stays at a place, but no window was found."""
    boxes, asked = [], []
    left = [[f for f in found if sc.SMALL * W <= f[2] < sc.BIG * W] for found in faces]
    while spot := old.spot(left, W, min_share=SHARE):
        at = {i: face for i, found in enumerate(left) if (face := old.cam_face(found, spot, W))}
        box = window_at([grays[i] for i in at], list(at.values()))
        # two windows may be so near that their faces are at one place: only the samples that show this one are explained by it
        shows = {i for i in at if box and sc.edges_seen(grays[i], box) >= 0.5}
        if len(shows) >= max(LEAST, WINDOW_SHARE * len(grays)) and not any(same(box, b) for b in boxes):
            boxes.append(box)
        else:
            shows = set(at)
            asked.append(spot)
        left = [[f for f in fs if not (i in shows and f == at[i])] for i, fs in enumerate(left)]
    labels = []
    for fs, gray in zip(faces, grays, strict=True):
        label = sc.label_at(fs, [sc.edges_seen(gray, b) for b in boxes], boxes, W)
        if label in ("face", "screen") and any(old.cam_face(fs, spot, W) for spot in asked):
            label = "unsure"
        labels.append(label)
    return boxes, labels


def different(numbers, grays, count):
    """The samples that look least alike, the first of them the middle one."""
    small = {i: cv2.resize(grays[i], (32, 18), interpolation=cv2.INTER_AREA).astype(np.int16) for i in numbers}
    chosen = [numbers[len(numbers) // 2]]
    while len(chosen) < min(count, len(numbers)):
        chosen.append(max((i for i in numbers if i not in chosen), key=lambda i: min(np.abs(small[i] - small[c]).mean() for c in chosen)))
    return chosen


def kinds(boxes, labels, grays):
    """[{"kind", "box" or None, "samples", "show": [numbers of the samples for the cards]}]; with a box also "doubt": [sides]"""
    result = []
    for label in sorted(set(labels)):
        numbers = [i for i, one in enumerate(labels) if one == label]
        box = boxes[int(label.removeprefix("screen_cam"))] if label.startswith("screen_cam") else None
        kind = {"kind": label, "box": box, "samples": len(numbers)}
        if box:  # a face without the border is enough for the label, not for a picture that has to show the window
            seen = {i: sc.edges_seen(grays[i], box) for i in numbers}
            numbers = [i for i in numbers if seen[i] >= CLEAR] or [max(seen, key=seen.get)]
            kind["doubt"] = doubts([grays[i] for i in numbers], box)
        result.append({**kind, "show": different(numbers, grays, 1 if box else PLAIN)})
    return result


def picture(video, at):
    """The first key frame from `at` on, or None at the very end."""
    raw = subprocess.run(["ffmpeg", "-nostdin", "-v", "error", "-skip_frame", "nokey", "-threads", "2", "-ss", f"{at:.3f}", "-i", str(video), "-an",
                          "-frames:v", "1", "-vf", f"scale={W}:{H}", "-f", "rawvideo", "-pix_fmt", "bgr24", "-"], check=True, stdout=subprocess.PIPE).stdout
    return np.frombuffer(raw, np.uint8).reshape(H, W, 3) if len(raw) == W * H * 3 else None


def look(recording):
    from clipforge_worker.layout import detector
    began, busy = time.monotonic(), time.process_time()
    length = float(subprocess.run(["ffprobe", "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", recording["video"]],
                                  check=True, capture_output=True, text=True).stdout)
    find, times, faces, grays = detector(), [], [], []
    for i in range(SAMPLES):
        image = picture(recording["video"], at := (i + 0.5) * length / SAMPLES)
        if image is not None:
            times.append(at)
            faces.append(find(image))
            grays.append(cv2.cvtColor(image, cv2.COLOR_BGR2GRAY))
    boxes, labels = propose(faces, grays)
    found = kinds(boxes, labels, grays)
    for kind in found:
        kind["show"] = [round(times[i], 3) for i in kind["show"]]
    return {"id": recording["id"], "video": recording["video"], "hours": round(length / 3600, 2), "samples": len(times), "kinds": found,
            "seconds": round(time.monotonic() - began), "own_cpu_seconds": round(time.process_time() - busy)}


def card(image, box, path):
    """The whole frame; with a window: its outline, and the same place enlarged on the right."""
    shown = image.copy()
    if box:
        x, y, w, h = box
        # around the window, 60 points more on every side; the outline is outside it, its own border stays visible
        shown = cv2.copyMakeBorder(shown, 60, 60, 60, 60, cv2.BORDER_CONSTANT, value=(48, 48, 48))
        cv2.rectangle(shown, (x + 57, y + 57), (x + w + 62, y + h + 62), (0, 255, 255), 3)
        near = shown[y : y + h + 120, x : x + w + 120]
        scale = min(950 / near.shape[1], 540 / near.shape[0])
        near = cv2.resize(near, None, fx=scale, fy=scale)
        whole = cv2.resize(shown[60:-60, 60:-60], (950, 540))
        shown = np.full((540, 1900, 3), 48, np.uint8)
        shown[:, :950] = whole
        shown[: near.shape[0], 950 : 950 + near.shape[1]] = near[:, :950]
    height, width = shown.shape[:2]
    subprocess.run(["ffmpeg", "-nostdin", "-v", "error", "-y", "-f", "rawvideo", "-pix_fmt", "bgr24", "-s", f"{width}x{height}", "-r", "1", "-i", "-",
                    "-vf", "format=yuv420p", "-c:v", "libx264", "-crf", "16", "-movflags", "+faststart", str(path)], input=shown.tobytes(), check=True)


def count(cards, answers):
    """By kinds of scenes, not by cards: a kind without a frame has up to PLAIN cards, one with a window is enough.

    A window seen on such a card may stand where a frame is proposed on another card (a dark frame hides its border): that is
    not a missed place. The page cannot tell, so these cards are named and looked at once more."""
    left = sum(c["id"] not in answers for c in cards)
    if left or not cards:
        return [f"cards {len(cards)}, not answered yet {left}: the numbers come when all are answered"]
    said = [answers[c["id"]]["answer"] for c in cards if c["box"]]
    lines = [f"frames proposed {len(said)}: right {said.count('right')}, not there {said.count('away')}, no window at all {said.count('none')}"]
    for text, asks in (("asked instead of a frame", True), ("silent, said there is no window", False)):
        plain = [c for c in cards if not c["box"] and (c["kind"] == "unsure") == asks]
        seen = [c for c in plain if answers[c["id"]]["answer"] == "window"]
        scenes, wrong = ({(c["recording"], c["kind"]) for c in part} for part in (plain, seen))
        lines.append(f"{text}: kinds of scenes {len(scenes)}, with a window {len(wrong)}, look at {[c['id'] for c in seen]}")
    return lines


def make(folder):
    if (folder / "answers.json").exists():
        raise SystemExit(f"there are answers already, the cards stay as they are: {folder}")
    (folder / "clips").mkdir(exist_ok=True)
    asked = [(r, kind, at) for r in read(folder / "proposals.json") for kind in r["kinds"] for at in kind["show"]]
    random.Random("PROBE-1").shuffle(asked)  # neither the recording nor what the program thought shows in the order
    cards = []
    for n, (recording, kind, at) in enumerate(asked):
        cards.append({"id": f"c{n:03}", "recording": recording["id"], "kind": kind["kind"], "box": kind["box"]})
        card(picture(recording["video"], at), kind["box"], folder / "clips" / f"c{n:03}.mp4")
    swipe.write_json(folder / "cards.json", cards)
    print(len(cards), "cards:", folder)


def shown(cards):
    """What the page gets: no kind, no recording, no numbers."""
    lines = {True: [["", "Слева весь кадр, справа то же место крупно. Верно — камера в рамке целиком и без лишнего."]], False: []}
    return [{"id": c["id"], "group": "Кадр", "video": True, "lines": lines[bool(c["box"])], "form": BOX if c["box"] else NO_BOX} for c in cards]


def save(folder, cid, answer):
    if not answer.get("answer"):
        raise ValueError("no answer")
    swipe.write_json(folder / "answers.json", {**read(folder / "answers.json", {}), cid: answer})


def known(proposals, truth):
    """How far the sides of the proposed windows are from the confirmed ones."""
    lines = []
    for r in proposals:
        want = {n: truth["windows"][n] for n in truth["recordings"][r["id"]]}
        for kind in r["kinds"]:
            if kind["box"]:
                far = {n: max(abs(a - b) for a, b in zip(sides(kind["box"]), sides(w), strict=True)) for n, w in want.items()}
                n = min(far, key=far.get)
                right = far[n] <= SAME
                lines.append(f"{r['id']}: {'right' if right else 'WRONG'}, window {n}, the worst side is {far[n]} away, {kind['samples']} samples, "
                             f"doubtful sides {kind.get('doubt', [])}")
                if right:
                    del want[n]
            else:
                lines.append(f"{r['id']}: {kind['kind']}, {kind['samples']} samples")
        lines += [f"{r['id']}: MISSED window {n}" for n in want]
    return lines


def recordings(part):
    own = OUT / part / "sets.json"
    return read(own) if own.exists() else read(OUT / "sets.json")[part]


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=["propose", "cards", "serve", "count", "known"])
    ap.add_argument("part", choices=["tune", "check", "tune2", "check2"])
    a = ap.parse_args()
    folder = OUT / a.part
    checked = a.part.startswith("check")
    if checked and not (read(OUT / "bar.json", {}).get("text") and read(OUT / "bar.json", {}).get("approved")):
        raise SystemExit("the bar is not approved by the user yet (bar.json): the check part is not touched")
    ctypes.windll.kernel32.SetPriorityClass(ctypes.c_void_p(-1), 0x4000)  # below normal; the programs started from here too
    if a.cmd == "propose":
        if checked and (folder / "proposals.json").exists():
            raise SystemExit("the check part is measured once")
        folder.mkdir(exist_ok=True)
        result = []
        for recording in recordings(a.part):
            result.append(look(recording))
            print(recording["id"], result[-1]["seconds"], "s", flush=True)
        swipe.write_json(folder / "proposals.json", result)
    elif a.cmd == "cards":
        make(folder)
    elif a.cmd == "known":
        if checked:
            raise SystemExit("the check part is judged by a person")
        print("\n".join(known(read(folder / "proposals.json"), read(OUT / "known.json"))))
    elif a.cmd == "count":
        print("\n".join(count(read(folder / "cards.json"), read(folder / "answers.json", {}))))
    else:
        cards = read(folder / "cards.json")
        swipe.serve(PORT, FORM, lambda: shown(cards), lambda: read(folder / "answers.json", {}), lambda cid, answer: save(folder, cid, answer),
                    lambda cid: folder / "clips" / f"{cid}.mp4")


if __name__ == "__main__":
    main()
