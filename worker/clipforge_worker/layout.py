"""The step "layout": scenes and crops of one clip, written as its edit list (LAY-1...LAY-7, LAY-9, LAY-10, ZOOM-1...ZOOM-6, BAN-2, BAN-6, EDL-1).

job: video; ffmpeg - the program; width, height, fps - of the video; cameras - the marked camera windows in its pixels,
[[x, y, width, height]], none on a channel without them (LAY-7); faces - whether to look for them, on a channel without a
camera they are not the streamer's; sheet - the edit list without the scenes; zoom - whether to put zooms into it;
banners - places to blur in every kind of scene, {label of scene.py: [[x, y, width, height]]}, or nothing; out - the edit
list. Times are seconds of the recording. Only the processor is used.
"""

import json
import subprocess
import sys
from itertools import groupby, pairwise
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
# LAY-10. A point is another one from CHANGED of 255 on; the picture is another one when less than SAME of its points stay.
CHANGED = 8
SAME = 0.3
LONG = 10  # seconds; the streamer got up or came back: another kind of scene in the same picture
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
    faces, grays, find = [], [], detector() if job["faces"] else lambda _: []
    for image in frames(job, start, length, 1 / STEP):
        faces.append(find(image))
        grays.append(cv2.cvtColor(image, cv2.COLOR_BGR2GRAY))
        progress(int(len(faces) * STEP), int(length))
    return faces, grays


def another(job, before, after, labels):
    """LAY-10: whether the picture is another one. A window that comes up over the same game is a small part of the frame,
    so the windows of the two labels are looked at by themselves too."""
    stays = cv2.absdiff(before, after) < CHANGED
    height, width = stays.shape
    parts = [(0, 0, job["width"], job["height"])]
    parts += [job["cameras"][int(label.removeprefix("screen_cam"))] for label in labels if "_cam" in label]
    return any(
        stays[
            y * height // job["height"] : (y + h) * height // job["height"],
            x * width // job["width"] : (x + w) * width // job["width"],
        ].mean()
        < SAME
        for x, y, w, h in parts
    )


def most(labels):
    """The most frequent of them; of equal ones the first met."""
    return max(labels, key=labels.count)


def longest(labels, label):
    """Seconds of the longest part that is steadily `label`: misses shorter than MIN_SCENE do not break it."""
    best, start, end, at = 0, 0, float("-inf"), 0
    for kind, run in groupby(labels):
        length = len(list(run))
        if kind == label and length * STEP >= sc.MIN_SCENE:
            if (at - end) * STEP >= sc.MIN_SCENE:
                start = at
            end = at + length
            best = max(best, end - start)
        at += length
    return best * STEP


def hold(job, labels, grays):
    """LAY-10: while the picture stays, so does the kind of the scene: a sample gets the most frequent label of its picture,
    or of its part of the picture, if that part lasts LONG."""
    small = [cv2.resize(gray, (320, 180), interpolation=cv2.INTER_AREA) for gray in grays]
    result, begin = [], 0
    for i in range(1, len(labels) + 1):
        if i == len(labels) or another(job, small[i - 1], small[i], labels[i - 1 : i + 1]):
            picture, steady = labels[begin:i], []
            # Short misses go first: a long part full of them is still one part.
            for a, b, label in sc.scenes(picture, STEP):
                part = picture[round(a / STEP) : round(b / STEP)]
                steady += [label if longest(part, label) >= LONG else most(part)] * len(part)
            for a, b, label in sc.scenes(steady, STEP, LONG):
                part = slice(round(a / STEP), round(b / STEP))
                # A long run never joins another one, so all the long runs of a part have its label. Without one they vote.
                if longest(steady[part], label) < LONG:
                    label = most(picture[part])
                result += [label] * (part.stop - part.start)
            begin = i
    return result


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
    for a, b, label in sc.scenes(hold(job, labels, grays), STEP):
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


def on_place(face, place):
    """Any overlap counts."""
    x, y, w, h = place
    return x - face[2] < face[0] < x + w and y - face[3] < face[1] < y + h


def streamer_place(job, label, places, faces):
    """BAN-6: the place of a banner where the face of the streamer is in this scene, or None: then this layout is not in
    the profile. Decided once for the whole scene, so the blur does not blink when the detector loses the face.

    faces: of the samples of the scene. The drawing of a banner may pass for a face, so of two places the one with more
    samples is taken. With a camera window only the faces in it count: the others are a part of the screen."""
    if label.startswith("screen_cam"):
        x, y, w, h = job["cameras"][int(label.removeprefix("screen_cam"))]
        faces = [[f for f in found if on_place((*sc.centre(f), 0, 0), (x, y, w, h))] for found in faces]
    width = job["width"]
    seen = {p: sum(any(f[2] >= sc.SMALL * width and on_place(f, p) for f in found) for found in faces) for p in places}
    place = max(seen, key=seen.get, default=None)
    if not place or seen[place] < max(1, min(sc.AWAY, len(faces))):
        return None
    if label == "face":
        # The streamer is the big face, and a small one on the place is a picture; but a face in a game is big as well.
        big = sum(bool(sc.big_face(found, width)) for found in faces)
        if big > 2 * seen[place]:
            return None
    return place


def blurs(job, scenes, labels, faces):
    """BAN-2: when each place is blurred: in its scenes and FADE seconds around them, within the clip, but not in a scene
    where the face of the streamer is on it, and the margin of a neighbour does not go onto the marked camera (BAN-6)."""

    def even(x, y, w, h):
        # The colours of a video have half its points: an odd edge goes outwards.
        left, top = x // 2 * 2, y // 2 * 2
        return left, top, min(x + w + 1, job["width"]) // 2 * 2 - left, min(y + h + 1, job["height"]) // 2 * 2 - top

    banners = {label: [even(*place) for place in places] for label, places in job["banners"].items()}
    times = [scenes[0]["start"] + i * STEP + LATE for i in range(len(faces))]
    spans, holes = {}, []  # place -> [(start, end)]; [(place, start, end)]
    for scene, label in zip(scenes, labels, strict=True):
        places = banners.get(label, [])
        part = [found for time, found in zip(times, faces, strict=True) if scene["start"] <= time < scene["end"]]
        streamer = streamer_place(job, label, places, part)
        if streamer:
            holes.append((streamer, scene["start"], scene["end"]))
            print(
                f"BAN-6: no blur {scene['start']}-{scene['end']} s, the face is there: is this layout in the profile?",
                file=sys.stderr,
            )
        if label.startswith("screen_cam"):
            camera = job["cameras"][int(label.removeprefix("screen_cam"))]
            on_camera = {even(*p) for found in job["banners"].values() for p in found if on_place(camera, p)}
            holes += [(place, scene["start"], scene["end"]) for place in on_camera - set(places)]
        start = max(round(scene["start"] - FADE, 3), scenes[0]["start"])
        end = min(round(scene["end"] + FADE, 3), scenes[-1]["end"])
        for place in places:
            if place == streamer:
                continue  # no margin either: there is no banner to cover in this scene
            before = spans.setdefault(place, [])
            if before and start <= before[-1][1]:
                before[-1] = (before[-1][0], end)
            else:
                before.append((start, end))
    for place, a, b in holes:
        own = [s for s, label in zip(scenes, labels, strict=True) if place in banners.get(label, [])]
        left = [part for x, y in spans.get(place, []) for part in ((x, min(y, a)), (max(x, b), y))]
        # A piece without a scene of this place is a margin that went on behind the hole.
        spans[place] = [(x, y) for x, y in left if x < y and any(x < s["end"] and s["start"] < y for s in own)]
    sigma = round(SIGMA * job["width"], 2)
    return [
        {"place": named(place), "start": start, "end": end, "sigma": sigma}
        for place, found in spans.items()
        for start, end in found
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
