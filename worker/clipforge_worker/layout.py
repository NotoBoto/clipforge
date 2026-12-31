"""The step "layout": scenes and crops of one clip, written as its edit list (LAY-1...LAY-6, LAY-9, ZOOM-1...ZOOM-6, BAN-2, BAN-6, EDL-1).

job: video; ffmpeg - the program; width, height, fps - of the video; cameras - the marked camera windows in its pixels,
[[x, y, width, height]]; sheet - the edit list without the scenes; zoom - whether to put zooms into it; banners - places to
blur in every kind of scene, {label of scene.py: [[x, y, width, height]]}, or nothing; out - the edit list. Times are seconds of the recording. Only the processor is used.
"""

import json
import subprocess
import sys
from itertools import pairwise
from pathlib import Path

import cv2
import numpy as np

from clipforge_worker import scene as sc
from clipforge_worker import zoom

STEP = 0.5  # seconds between the frames the detector looks at
# The filter "fps" gives as the frame number i the last one before (i + 0.5) * STEP, not the one at i * STEP.
LATE = STEP / 2
# BAN-2. Scenes change by a fade of 0.2 s around the found cut; where the kind of the scene was told too late or too early,
# the fade began up to 0.97 s before it and ended up to 0.87 s after it.
FADE = 1.1
SIGMA = 30 / 1920  # of the width of the frame, as on the page where the places were confirmed


def frames(job, start, length, rate, size=None):
    """Frames of a piece as BGR arrays, `rate` a second."""
    width, height = size or (job["width"], job["height"])
    program = [job["ffmpeg"], "-nostdin", "-v", "error", "-ss", f"{start:.3f}", "-t", f"{length:.3f}"]
    program += ["-i", job["video"], "-an", "-vf", f"fps={rate:g}" + (f",scale={width}:{height}" if size else "")]
    program += ["-f", "rawvideo", "-pix_fmt", "bgr24", "-"]
    with subprocess.Popen(program, stdout=subprocess.PIPE) as process:
        while len(raw := process.stdout.read(width * height * 3)) == width * height * 3:
            yield np.frombuffer(raw, np.uint8).reshape(height, width, 3)
    if process.returncode:
        raise subprocess.CalledProcessError(process.returncode, "ffmpeg")


def detector():
    """image -> faces in the whole frame and in its quarters: in the whole one a small face of a window is missed."""
    # shortcut: a small face on the middle lines of the frame is missed, add overlapping tiles if a window sits there
    import mediapipe as mp

    model = mp.solutions.face_detection.FaceDetection(model_selection=1, min_detection_confidence=0.5)

    def faces(image):
        height, width = image.shape[:2]
        half_w, half_h = width // 2, height // 2
        quarters = [(x, y, half_w, half_h) for y in (0, half_h) for x in (0, half_w)]
        found = []
        for x, y, w, h in [(0, 0, width, height), *quarters]:
            part = cv2.cvtColor(image[y : y + h, x : x + w], cv2.COLOR_BGR2RGB)
            for face in model.process(part).detections or []:
                b = face.location_data.relative_bounding_box
                found.append((int(x + b.xmin * w), int(y + b.ymin * h), int(b.width * w), int(b.height * h)))
        return found

    return faces


def cut_time(job, start):
    """The first frame of the STEP seconds after `start` that is more like the last of them than like the first: the cut
    itself or the middle of a fade. The biggest jump between two frames may be a movement before the fade."""
    small = [f.astype(np.int16) for f in frames(job, start, STEP + 2 / job["fps"], job["fps"], (320, 180))]
    if len(small) < 2:
        return start + STEP / 2
    first, last = small[0], small[-1]
    number = next(i for i, f in enumerate(small) if np.abs(f - last).mean() <= np.abs(f - first).mean())
    return start + number / job["fps"]


def middle(faces):
    return tuple(int(v) for v in np.median(np.array(faces), axis=0))


def face_scene(job, start, faces, times):
    big = [face for f in faces if (face := sc.big_face(f, job["width"]))]
    crop = sc.crop_face(middle(big), job["width"], job["height"])
    still = crop[0] + crop[2] / 2
    one = sc.one_face(faces, still, job["width"])
    seen = [(time, sc.centre(face)[0]) for time, face in zip(times, one, strict=True) if face]
    path = sc.follow(seen or [(start, still)], start, crop[2], job["width"])
    return {"kind": "face", "crop": named(crop), "path": [{"time": time, "x": x} for time, x in path]}


def window_scene(job, box, faces, grays):
    inside = [face for f in faces if (face := sc.face_in(f, box, job["width"]))]
    face = middle(inside) if inside else box  # no face in the window all the scene: its middle
    grays = grays[:: max(1, len(grays) // 30)]
    energy = sum((cv2.absdiff(a, b).sum(axis=0) for a, b in pairwise(grays)), np.zeros(job["width"]))
    energy[box[0] : box[0] + box[2]] = 0  # the camera column and the chat under it are not the screen
    return {
        "kind": "screen_cam",
        "cam_crop": named(sc.fit(box, sc.centre(face), sc.OUT_W / sc.TOP_H)),
        "screen_crop": named(sc.crop_screen(energy, job["width"], job["height"])),
    }


def named(crop):
    return dict(zip(("x", "y", "width", "height"), crop, strict=True))


def look(job, progress):
    """Faces and the gray picture of every sample of the clip."""
    # shortcut: 2 MB of memory a sample, 0.75 GB for a clip of 3 minutes; keep only what crop_screen takes if clips grow
    start, length = job["sheet"]["start"], job["sheet"]["end"] - job["sheet"]["start"]
    faces, grays, find = [], [], detector()
    for image in frames(job, start, length, 1 / STEP):
        faces.append(find(image))
        grays.append(cv2.cvtColor(image, cv2.COLOR_BGR2GRAY))
        progress(int(len(faces) * STEP), int(length))
    return faces, grays


def lay_out(job, faces, grays):
    """The scenes of the edit list, each with its label."""
    start, end = job["sheet"]["start"], job["sheet"]["end"]
    boxes = job["cameras"]
    labels = [
        sc.label_at(f, [sc.edges_seen(g, b) for b in boxes], boxes, job["width"])
        for f, g in zip(faces, grays, strict=True)
    ]
    times = [start + i * STEP + LATE for i in range(len(faces))]
    result = []
    for a, b, label in sc.scenes(labels, STEP):
        part = slice(round(a / STEP), round(b / STEP))
        # The scene changed between the last sample of the old one and the first of the new one.
        begin = round(cut_time(job, times[part.start - 1] - 1 / job["fps"]), 3) if result else start
        if label == "face":
            scene = face_scene(job, begin, faces[part], times[part])
        elif label == "screen":
            scene = {"kind": "screen"}
        else:
            scene = window_scene(job, boxes[int(label.removeprefix("screen_cam"))], faces[part], grays[part])
        if result:
            result[-1]["end"] = begin
        result.append({"start": begin, "end": end, "label": label, **scene})
    return result


def followed(job, scenes, faces):
    """[(time, box or None)]: the face the crop goes with (LAY-9) in every sample of the face scenes."""
    times = [job["sheet"]["start"] + i * STEP + LATE for i in range(len(faces))]
    result = []
    for scene in scenes:
        if scene["kind"] == "face":
            part = [(t, f) for t, f in zip(times, faces, strict=True) if scene["start"] <= t < scene["end"]]
            still = scene["crop"]["x"] + scene["crop"]["width"] / 2
            one = sc.one_face([f for _, f in part], still, job["width"])
            result += [(t, face) for (t, _), face in zip(part, one, strict=True)]
    return result


def on_place(face, place, frame_w):
    """Any overlap counts."""
    x, y, w, h = place
    return face[2] >= sc.SMALL * frame_w and x - face[2] < face[0] < x + w and y - face[3] < face[1] < y + h


def uncovered(job, scenes, labels, faces, banners):
    """BAN-6: {place: [(start, end)]}, when the face of the streamer is on the place: this layout is not in the profile.

    With a camera window its own places are measured by the face in the window: another face on them is a part of the
    screen. Everywhere else a face is taken for the streamer after AWAY samples with gaps of no more than AWAY."""
    times = [scenes[0]["start"] + i * STEP + LATE for i in range(len(faces))]
    where = [max(n for n, s in enumerate(scenes) if s["start"] <= t) for t in times]  # the scene of every sample
    stays = []  # (place, numbers of the samples where the face is on it)
    for place in {p for places in banners.values() for p in places}:
        runs = [[]]
        for i, (found, n) in enumerate(zip(faces, where, strict=True)):
            label = labels[n]
            if label.startswith("screen_cam") and place in banners.get(label, []):
                face = sc.face_in(found, job["cameras"][int(label.removeprefix("screen_cam"))], job["width"])
                found = [face] if face else []
            if any(on_place(face, place, job["width"]) for face in found):
                if runs[-1] and i - runs[-1][-1] > sc.AWAY + 1:
                    runs.append([])
                runs[-1].append(i)
        stays += [(place, run) for run in runs if len(run) >= sc.AWAY]
    result = {}
    for place, run in stays:
        # The streamer is one: if a face is seen twice as often on another place all this time, this one is a logo.
        if any(p != place and r[0] <= run[0] and run[-1] <= r[-1] and len(r) >= 2 * len(run) for p, r in stays):
            continue
        # A hand may hide the face before the first sample and after the last one, but the next scene is another matter.
        start = max(times[run[0]] - sc.AWAY * STEP, scenes[where[run[0]]]["start"])
        end = min(times[run[-1]] + sc.AWAY * STEP, scenes[where[run[-1]]]["end"])
        result.setdefault(place, []).append((round(start, 3), round(end, 3)))
    return result


def blurs(job, scenes, labels, faces):
    """BAN-2: when each place is blurred: in its scenes and FADE seconds around them, within the clip, but not while the
    face of the streamer is on it (BAN-6)."""

    def even(x, y, w, h):
        # The colours of a video have half its points: an odd edge goes outwards.
        left, top = x // 2 * 2, y // 2 * 2
        return left, top, min(x + w + 1, job["width"]) // 2 * 2 - left, min(y + h + 1, job["height"]) // 2 * 2 - top

    banners = {label: [even(*place) for place in places] for label, places in job["banners"].items()}
    times = {}  # place -> [(start, end)]
    for scene, label in zip(scenes, labels, strict=True):
        start = max(round(scene["start"] - FADE, 3), scenes[0]["start"])
        end = min(round(scene["end"] + FADE, 3), scenes[-1]["end"])
        for place in banners.get(label, []):
            spans = times.setdefault(place, [])
            if spans and start <= spans[-1][1]:
                spans[-1] = (spans[-1][0], end)
            else:
                spans.append((start, end))
    for place, holes in uncovered(job, scenes, labels, faces, banners).items():
        for a, b in holes:
            before = times.get(place, [])
            times[place] = [s for x, y in before for s in ((x, min(y, a)), (max(x, b), y)) if s[0] < s[1]]
            if times[place] != before:
                print(f"BAN-6: no blur {a}-{b} s, the face is there: is this layout in the profile?", file=sys.stderr)
    sigma = round(SIGMA * job["width"], 2)
    return [
        {"place": named(place), "start": start, "end": end, "sigma": sigma}
        for place, spans in times.items()
        for start, end in spans
    ]


def run(job: dict, progress) -> None:
    faces, grays = look(job, progress)
    if not faces:
        raise ValueError("no frames")
    scenes = lay_out(job, faces, grays)
    labels = [scene.pop("label") for scene in scenes]
    sheet = {**job["sheet"], "scenes": scenes}
    if job["zoom"]:
        sheet["zooms"] = zoom.zooms(sheet, followed(job, sheet["scenes"], faces))
    if job.get("banners"):
        sheet["blurs"] = blurs(job, scenes, labels, faces)
    Path(job["out"]).write_text(json.dumps(sheet, ensure_ascii=False, indent=1), encoding="utf-8", newline="\n")
