"""Smooth zooms on the face: where, how much, around which point (ZOOM-1...ZOOM-5). Pure functions.

The numbers and the way of choosing are those of the trial the user rated (tools/stage02/zoom_pairs.py, "smooth");
new is only the rule about samples without a face (UNSEEN). Times are seconds of the recording.
"""

from itertools import groupby, pairwise
from statistics import median

from clipforge_worker.scene import OUT_H, OUT_W

SCALE = 1.12
SHORTEST, LONGEST = 3.0, 8.0  # seconds in which the picture grows
BACK = 0.6  # seconds of the way back
APART = 6.0  # seconds between the end of a zoom and the start of the next one
FIRST = 1.0  # seconds at the start of a clip without a zoom: the usual frame is seen first
PAUSE = 0.7  # as in the subtitles: a longer pause ends a phrase
HEAD = (0.15, 0.35, 0.1)  # the head around the box: of its width at each side, of its height above and below
SEEN = 0.8  # part of the samples in which the face must be found
UNSEEN = 2  # samples in a row without a face; more, and nobody knows where the head was
AROUND = 0.5  # seconds before and after a zoom that are looked at too: the samples are that far from each other


def phrases(words):
    """[(start, end)]: a phrase ends with its mark or at a pause."""
    found, start = [], None
    for i, word in enumerate(words):
        start = word["start"] if start is None else start
        last = i + 1 == len(words) or words[i + 1]["start"] - word["end"] > PAUSE
        if last or word["text"].rstrip().endswith((".", "!", "?", "…")):
            found.append((start, word["end"]))
            start = None
    return found


def stills(scenes, follows):
    """Stretches of the face scenes where the crop stands (LAY-9). follows: the style moves the crop."""
    found = []
    for scene in scenes:
        if scene["kind"] == "face":
            points = scene["path"] if follows else [{"time": scene["start"], "x": scene["crop"]["x"]}]
            for a, b in pairwise([*points, None]):
                if b is None or a["x"] == b["x"]:
                    end = scene["end"] if b is None else min(b["time"], scene["end"])
                    found.append({"start": a["time"], "end": end, "x": a["x"], "crop": scene["crop"]})
    return found


def anchor(faces, still):
    """The point of the clip that stays in its place: the middle of the face, its chin, so the face grows away from the
    subtitles. None: the face is not seen well enough, or the zoom would cut the head."""
    seen = [face for face in faces if face]
    if not seen or not faces[0] or not faces[-1] or len(seen) < SEEN * len(faces):
        return None
    # Between two samples whose heads fit the head fits too, if it did not go far and come back.
    if any(not face and len(list(run)) > UNSEEN for face, run in groupby(faces, key=bool)):
        return None
    k = OUT_W / still["crop"]["width"]
    boxes = [((x - still["x"]) * k, (y - still["crop"]["y"]) * k, w * k, h * k) for x, y, w, h in seen]
    ax = min(max(median(x + w / 2 for x, _, w, _ in boxes), 0), OUT_W)
    ay = min(max(median(y + h for _, y, _, h in boxes), 0), OUT_H)
    side, above, below = HEAD
    left, top = ax * (1 - 1 / SCALE), ay * (1 - 1 / SCALE)
    right, bottom = left + OUT_W / SCALE, top + OUT_H / SCALE
    fits = all(
        x - side * w >= left and x + (1 + side) * w <= right and y - above * h >= top and y + (1 + below) * h <= bottom
        for x, y, w, h in boxes
    )
    return (round(ax, 1), round(ay, 1)) if fits else None


def zooms(sheet, faces):
    """The zooms of an edit list. faces: [(time, box of the face the crop goes with, or None)] of the face scenes."""
    found, free, said = [], sheet["start"] + FIRST, phrases(sheet["words"])
    places = stills(sheet["scenes"], sheet["style"]["face_tracking"])
    for i, (start, _) in enumerate(said):
        still = next((s for s in places if s["start"] <= start < s["end"]), None)
        if start < free or not still:
            continue
        for end in reversed([e for _, e in said[i:] if SHORTEST <= e - start <= LONGEST]):  # the longest that fits
            back = round(end + BACK, 3)
            if back > still["end"]:
                continue
            first, last = max(start - AROUND, still["start"]), min(back + AROUND, still["end"])
            if at := anchor([face for time, face in faces if first <= time <= last], still):
                found.append({"start": start, "end": end, "back": back, "scale": SCALE, "x": at[0], "y": at[1]})
                free = back + APART
                break
    return found
