"""Check 9: scene type, face and screen regions, vertical layout. Plain code, pure functions.

Scene types: "face" (camera fills the frame), "screen_cam" (screen with a small camera window),
"screen" (no face found). Faces are (x, y, w, h) in pixels. Self-check: python scene.py
"""
import numpy as np

OUT_W, OUT_H = 1080, 1920
TOP_H = 768  # face block of "face on top, screen below"; the screen block gets the remaining 1152
BIG = 0.08  # face width / frame width from which the camera is taken to fill the frame
SMALL = 0.035  # smaller "faces" are emoji and avatars
NEAR = 0.09  # how far (in frame widths) the camera face may move from its spot
MIN_SCENE = 1.5  # seconds; shorter runs of a label are detection misses, not scenes


def _small(f, W):
    return SMALL * W <= f[2] < BIG * W


def spot(frames, W, min_share=0.05):
    """Centre of the place where a small face stays longest: the camera window. None if nothing stays."""
    cell = 0.06 * W
    count = {}
    for faces in frames:
        for key in {(round((x + w / 2) / cell), round((y + h / 2) / cell)) for x, y, w, h in faces if _small((x, y, w, h), W)}:
            count[key] = count.get(key, 0) + 1
    if not count:
        return None
    # a face on a cell border falls into two cells: count each cell with its neighbours
    total = {k: sum(count.get((k[0] + dx, k[1] + dy), 0) for dx in (-1, 0, 1) for dy in (-1, 0, 1)) for k in count}
    key = max(total, key=lambda k: (total[k], count[k]))
    return (key[0] * cell, key[1] * cell) if total[key] >= max(3, min_share * len(frames)) else None


def cam_face(faces, sp, W):
    """The small face at the camera spot, or None."""
    if not sp:
        return None
    near = [f for f in faces if _small(f, W) and abs(f[0] + f[2] / 2 - sp[0]) <= NEAR * W and abs(f[1] + f[3] / 2 - sp[1]) <= NEAR * W]
    return max(near, key=lambda f: f[2]) if near else None


def big_face(faces, W):
    big = [f for f in faces if f[2] >= BIG * W]
    return max(big, key=lambda f: f[2]) if big else None


def label(faces, sp, W):
    # the camera window wins over a big face: a big face next to it is a face in the watched video
    if cam_face(faces, sp, W):
        return "screen_cam"
    return "face" if big_face(faces, W) else "screen"


def scenes(labels, step, min_len=MIN_SCENE):
    """Labels of samples taken every `step` seconds -> [[start_s, end_s, label]]; short runs join a neighbour."""
    runs = []
    for i, lab in enumerate(labels):
        if runs and runs[-1][2] == lab:
            runs[-1][1] = (i + 1) * step
        else:
            runs.append([i * step, (i + 1) * step, lab])
    while len(runs) > 1:
        i = next((k for k, r in enumerate(runs) if r[1] - r[0] < min_len), None)
        if i is None:
            break
        if i == 0:
            runs[1][0] = runs[0][0]
        else:
            runs[i - 1][1] = runs[i][1]
        del runs[i]
        merged = [runs[0]]
        for r in runs[1:]:
            if merged[-1][2] == r[2]:
                merged[-1][1] = r[1]
            else:
                merged.append(r)
        runs = merged
    return runs


def cam_box(gx, gy, face, thr=10, fill=0.75, reach=5):
    """Camera window around its face: the nearest straight edges that stay in place in every frame.

    gx, gy: per pixel, a low percentile over time of |horizontal| and |vertical| brightness step.
    -> ((x, y, w, h), found). Not found: a box guessed from the face size."""
    H, W = gx.shape
    x, y, w, h = face

    def line(profile, start, stop, step, edge):
        for i in range(start, stop, step):
            if profile[i] >= fill:
                return i
        return edge if stop in (-1, len(profile)) else None

    rows = slice(max(0, y - h // 2), min(H, y + h + h // 2))
    col = (gx[rows] > thr).mean(axis=0)
    left = line(col, max(0, x - w // 3), max(-1, x - reach * w), -1, 0)
    right = line(col, min(W - 1, x + w + w // 3), min(W, x + w + reach * w), 1, W)
    if left is None or right is None:
        gw, gh = 4 * w, 3 * h
        gx0, gy0 = max(0, min(W - gw, x + w // 2 - gw // 2)), max(0, min(H - gh, y + h // 2 - gh // 2))
        return (gx0, gy0, min(gw, W), min(gh, H)), False
    row = (gy[:, left:right] > thr).mean(axis=1)
    top = line(row, max(0, y - h // 3), max(-1, y - reach * h), -1, 0)
    bottom = line(row, min(H - 1, y + h + h // 3), min(H, y + h + reach * h), 1, H)
    if top is None or bottom is None:
        gh = 3 * h
        top = max(0, min(H - gh, y + h // 2 - gh // 2))
        return (left, top, right - left, min(gh, H)), False
    return (left, top, right - left, bottom - top), True


def _even(v):
    return int(v) // 2 * 2


def fit(box, centre, aspect):
    """Largest rectangle of `aspect` (w/h) inside `box`, as close to `centre` as the box allows."""
    bx, by, bw, bh = box
    w = min(bw, bh * aspect)
    h = w / aspect
    x = min(max(centre[0] - w / 2, bx), bx + bw - w)
    y = min(max(centre[1] - h / 2, by), by + bh - h)
    return (_even(x), _even(y), _even(w), _even(h))


def centre(face):
    return (face[0] + face[2] / 2, face[1] + face[3] / 2)


def crop_face(face, W, H):
    """9:16 crop of the full height around the face."""
    return fit((0, 0, W, H), centre(face), OUT_W / OUT_H)


def crop_screen(energy, W, H):
    """Screen block: full height, the columns where the picture moves most; the middle if nothing stands out."""
    w = _even(min(W, H * OUT_W / (OUT_H - TOP_H)))
    sums = np.convolve(energy, np.ones(w), "valid")
    x = int(sums.argmax()) if sums.max() > 1.3 * sums.mean() else (W - w) // 2
    return (_even(x), 0, w, _even(H))


def inside(face, crop):
    return face[0] >= crop[0] and face[1] >= crop[1] and face[0] + face[2] <= crop[0] + crop[2] and face[1] + face[3] <= crop[1] + crop[3]


def _crop(c):
    return f"crop={c[2]}:{c[3]}:{c[0]}:{c[1]}"


def filtergraph(pieces):
    """pieces: [{"start", "end", "label", "crop" | ("cam_crop", "screen_crop")}], times from the clip start."""
    n = len(pieces)
    out = [f"[0:v]split={n}" + "".join(f"[i{k}]" for k in range(n))]
    for k, p in enumerate(pieces):
        head = f"[i{k}]trim={p['start']:.3f}:{p['end']:.3f},setpts=PTS-STARTPTS"
        if p["label"] == "face":
            out.append(f"{head},{_crop(p['crop'])},scale={OUT_W}:{OUT_H},setsar=1[o{k}]")
        elif p["label"] == "screen_cam":
            out.append(f"{head},split[a{k}][b{k}]")
            out.append(f"[a{k}]{_crop(p['cam_crop'])},scale={OUT_W}:{TOP_H}[t{k}]")
            out.append(f"[b{k}]{_crop(p['screen_crop'])},scale={OUT_W}:{OUT_H - TOP_H}[s{k}]")
            out.append(f"[t{k}][s{k}]vstack,setsar=1[o{k}]")
        else:  # whole screen across the width, nothing cut; a blurred copy fills the rest
            out.append(f"{head},split[a{k}][b{k}]")
            out.append(f"[a{k}]scale={OUT_W}:{OUT_H}:force_original_aspect_ratio=increase,crop={OUT_W}:{OUT_H},boxblur=20[g{k}]")
            out.append(f"[b{k}]scale={OUT_W}:-2[f{k}]")
            out.append(f"[g{k}][f{k}]overlay=(W-w)/2:(H-h)/2,setsar=1[o{k}]")
    out.append("".join(f"[o{k}]" for k in range(n)) + f"concat=n={n}:v=1:a=0[v]")
    return ";".join(out)


def _selfcheck():
    W, H = 1920, 1080
    cam, big, emoji = (140, 120, 90, 90), (1100, 330, 300, 300), (860, 440, 54, 54)
    frames = [[cam]] * 6 + [[cam, big]] * 2 + [[big]] * 10 + [[emoji]] * 2
    sp = spot(frames, W)
    assert sp and abs(sp[0] - 185) < 0.06 * W and abs(sp[1] - 165) < 0.06 * W, sp
    assert spot([[big]] * 5 + [[emoji]] * 5, W) is None  # big and tiny faces make no camera spot
    assert spot([[cam]] * 2 + [[big]] * 50, W) is None  # two frames are not a camera
    labs = [label(f, sp, W) for f in frames]
    assert labs == ["screen_cam"] * 8 + ["face"] * 10 + ["screen"] * 2, labs
    assert label([cam], None, W) == "screen"

    assert scenes(["face"] * 10, 0.5) == [[0, 5.0, "face"]]
    s = scenes(["face"] * 6 + ["screen"] + ["face"] * 4 + ["screen_cam"] * 8, 0.5)  # one missed frame is no scene
    assert s == [[0, 5.5, "face"], [5.5, 9.5, "screen_cam"]], s
    assert scenes(["screen"] + ["face"] * 9, 0.5) == [[0, 5.0, "face"]]
    assert scenes(["face", "screen"], 0.5)[0][:2] == [0, 1.0]  # two short runs still make one scene

    # a camera window 20..460 x 10..390 drawn as lasting edges, a face inside it
    gx, gy = np.zeros((H, W), np.uint8), np.zeros((H, W), np.uint8)
    gx[10:390, 460] = 50
    gy[390, 20:460] = 50
    gx[150:200, 300] = 50  # a short edge of the room behind: too short to be the border
    box, found = cam_box(gx, gy, (180, 130, 90, 90))
    assert found and box == (0, 0, 460, 390), box  # no line to the left and above: the frame edge
    box, found = cam_box(np.zeros((H, W), np.uint8), gy, (900, 500, 90, 90))
    assert not found and box[2] == 360 and box[3] == 270, box

    c = crop_face(big, W, H)
    assert c == (946, 0, 606, 1080) and inside(big, c), c
    assert crop_face((1800, 300, 100, 100), W, H)[0] == 1312  # clamped to the frame
    assert not inside((900, 300, 100, 100), c)
    assert fit((0, 0, 460, 390), centre((180, 130, 90, 90)), OUT_W / TOP_H) == (0, 10, 460, 326)
    energy = np.zeros(W)
    energy[700:1200] = 5
    assert 188 <= crop_screen(energy, W, H)[0] <= 700  # the moving columns are inside the crop
    assert crop_screen(np.ones(W), W, H)[0] == (W - 1012) // 2

    g = filtergraph([{"start": 0, "end": 4.5, "label": "face", "crop": c},
                     {"start": 4.5, "end": 9, "label": "screen_cam", "cam_crop": (0, 10, 460, 326), "screen_crop": (188, 0, 1012, 1080)},
                     {"start": 9, "end": 12, "label": "screen"}])
    assert "split=3[i0][i1][i2]" in g and "crop=606:1080:946:0,scale=1080:1920,setsar=1[o0]" in g
    assert "[t1][s1]vstack,setsar=1[o1]" in g and "trim=9.000:12.000" in g and g.endswith("concat=n=3:v=1:a=0[v]")
    print("scene: ok")


if __name__ == "__main__":
    _selfcheck()
