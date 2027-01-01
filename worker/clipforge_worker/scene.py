"""What is on the screen and which part of it goes into the clip (LAY-1...LAY-3, LAY-9). Pure functions.

A port of stage01/check09_frame/scene.py for a channel with marked camera windows; follow() is new.
Faces and boxes are (x, y, width, height) in pixels of the recording. A label of a frame: "face" (the camera fills
the frame), "screen_cam<number of the window>" (a screen with a camera window) or "screen".
"""

from statistics import median

import numpy as np

OUT_W, OUT_H = 1080, 1920
TOP_H = 768  # the face block of a screen with a camera; the screen block gets the remaining 1152
BIG = 0.08  # face width / frame width from which the camera is taken to fill the frame
SMALL = 0.035  # smaller "faces" are emoji and avatars
MARK_OFF = 14  # points of a frame 1920 wide: how far a marked side may be from the border of the window (CAM-7, CAM-10)
FAINT = 0.2  # of the side: a border that shows less is not there
MIN_SCENE = 1.5  # seconds; shorter runs of a label are detection misses, not scenes
SLACK = 0.15  # of the width of the crop: how far the face may go from its centre before the crop moves
ALIKE = 0.7  # of the width of the biggest face: a face this wide may be the streamer as well
AWAY = 4  # samples without a face near the last place before a face further away is taken for the same one
RIDE = 1.0  # seconds in which the crop comes to the face


def big_face(faces, frame_w):
    return max((f for f in faces if f[2] >= BIG * frame_w), key=lambda f: f[2], default=None)


def face_in(faces, box, frame_w):
    """The small face whose centre is inside the marked camera window, or None."""
    x, y, w, h = box
    return max(
        (
            f
            for f in faces
            if SMALL * frame_w <= f[2] < BIG * frame_w and x <= centre(f)[0] < x + w and y <= centre(f)[1] < y + h
        ),
        key=lambda f: f[2],
        default=None,
    )


def edges_seen(gray, box, thr=10):
    """How much of the border of the window shows, 0..1: the weakest of its sides that lie inside the frame. Of three or
    four sides one may be faint, as against a dark game: then it is the weakest of the others, or all of them on average.

    The box is marked by hand, and a side of it may stand on a line of the page next to the window: the line is looked
    for up to MARK_OFF away. A nearer line is worth more, so of two windows almost alike the one marked there is taken."""
    height, width = gray.shape
    x, y, w, h = box
    reach = MARK_OFF * width // 1920
    # the outer tenth of a side is left out: rounded corners, a chat line over the border
    rows, cols = slice(y + h // 10, y + h - h // 10), slice(x + w // 10, x + w - w // 10)

    def side(lines, at):
        first = max(1, at - reach)
        steps = np.abs(np.diff(lines[first - 1 : at + reach + 1].astype(np.int16), axis=0)) > thr
        far = np.abs(np.arange(first, first + len(steps)) - at)
        return (steps.mean(axis=1) - far * 1920 / width / 400).max()  # the price of CAM-7

    sides = [side(gray[rows].T, v) for v in (x, x + w) if 0 < v < width]
    sides = sorted(sides + [side(gray[:, cols], v) for v in (y, y + h) if 0 < v < height])
    if len(sides) > 2 and sides[0] >= FAINT:
        return float(min(sides[1], sum(sides) / len(sides)))
    return float(min(sides, default=0))  # a window as large as the frame has no border to see


def label_at(faces, seen, boxes, frame_w, min_seen=0.5):
    """seen: edges_seen of each window. A small face outside the windows is not the streamer; a window is there
    without a face too (hands over the face), if its border shows. A dark game hides the border: then the face is
    enough, unless a big face is there as well - with the camera on the whole frame, things on the shelf where the
    window would be pass for a face."""
    big = big_face(faces, frame_w)
    there = [
        i
        for i, box in enumerate(boxes)
        if seen[i] >= min_seen or face_in(faces, box, frame_w) and (seen[i] >= FAINT or not big)
    ]
    if there:
        return f"screen_cam{max(there, key=lambda i: seen[i])}"
    return "face" if big else "screen"


def scenes(labels, step, min_len=MIN_SCENE):
    """Labels of samples taken every `step` seconds -> [[start_s, end_s, label]]; short runs join a neighbour."""
    runs = []

    def add(start, end, label):
        if runs and runs[-1][2] == label:
            runs[-1][1] = end
        else:
            runs.append([start, end, label])

    for i, label in enumerate(labels):
        add(i * step, (i + 1) * step, label)
    while len(runs) > 1:
        i = next((k for k, r in enumerate(runs) if r[1] - r[0] < min_len), None)
        if i is None:
            break
        if i == 0:
            runs[1][0] = runs[0][0]
        else:
            runs[i - 1][1] = runs[i][1]
        del runs[i]
        before, runs = runs, []
        for run in before:
            add(*run)
    return runs


def _even(v):
    return int(v) // 2 * 2


def fit(box, middle, aspect):
    """The largest rectangle of `aspect` (w/h) inside `box`, as close to `middle` as the box allows."""
    bx, by, bw, bh = box
    w = min(bw, bh * aspect)
    h = w / aspect
    x = min(max(middle[0] - w / 2, bx), bx + bw - w)
    y = min(max(middle[1] - h / 2, by), by + bh - h)
    return (_even(x), _even(y), _even(w), _even(h))


def centre(face):
    return (face[0] + face[2] / 2, face[1] + face[3] / 2)


def crop_face(face, frame_w, frame_h):
    """9:16 crop of the full height around the face."""
    return fit((0, 0, frame_w, frame_h), centre(face), OUT_W / OUT_H)


def crop_screen(energy, frame_w, frame_h):
    """LAY-6. The full height, the columns where the picture moves most; the middle if nothing stands out."""
    w = _even(min(frame_w, frame_h * OUT_W / (OUT_H - TOP_H)))
    sums = np.convolve(energy, np.ones(w), "valid")
    x = int(sums.argmax()) if sums.max() > 1.3 * sums.mean() else (frame_w - w) // 2
    return (_even(x), 0, w, _even(frame_h))


def one_face(faces, x, frame_w):
    """The big face of every sample or None: of several alike the one nearest to the last, at first to x. Otherwise the
    crop would go to and fro between two people, or a person and a picture, whichever is found wider.

    A face further than its own width from the last place may be another person while the streamer is not seen. It counts
    as not seen until there are AWAY such samples in a row; then it was the streamer who moved, from the first of them."""
    result = [None] * len(faces)
    far = []  # [(number of the sample, face)] since a face was last seen near x
    for i, found in enumerate(faces):
        biggest = big_face(found, frame_w)
        alike = [f for f in found if biggest and f[2] >= max(ALIKE * biggest[2], BIG * frame_w)]
        if not alike:
            continue
        face = _nearest(alike, x)
        if abs(centre(face)[0] - x) <= face[2]:
            far = []
        else:
            face = _nearest(alike, centre(far[-1][1])[0] if far else x)
            far.append((i, face))
            if len(far) < AWAY:
                continue
        for k, seen in [*far, (i, face)]:
            result[k] = seen
        x, far = centre(face)[0], []
    return result


def _nearest(faces, x):
    return min(faces, key=lambda f: abs(centre(f)[0] - x))


def follow(seen, start, width, frame_w):
    """LAY-9: where the left edge of the crop is, [(time, x)]; between the points it moves evenly.

    seen: [(time, x of the centre of the face)] of the samples of one scene where the face is seen. Every place is the
    median of three of them, so one false face or one lost sample moves nothing."""
    times, xs = zip(*seen, strict=True)
    smooth = [median(xs[max(0, min(i - 1, len(xs) - 3)) :][:3]) for i in range(len(xs))]

    def left(x):
        return round(min(max(x - width / 2, 0), frame_w - width), 1)

    here, free = left(smooth[0]), start
    path = [(start, here)]
    for time, x in zip(times, smooth, strict=True):
        if time < free - 0.01 or abs(left(x) - here) <= SLACK * width:
            continue
        # to where the face will be when the crop arrives, not to where it was: the crop loses it less and moves less often
        there = left(next(x for t, x in zip(reversed(times), reversed(smooth), strict=True) if t <= time + RIDE + 0.01))
        if abs(there - here) <= SLACK * width:
            continue  # the face will be back by then: the crop would come to where it stands already
        if time > path[-1][0] + 0.01:
            path.append((time, here))
        here, free = there, time + RIDE
        path.append((free, here))
    return [(round(time, 3), x) for time, x in path]
