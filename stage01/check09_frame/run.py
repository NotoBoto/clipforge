"""Check 9 runner: scenes, regions and trial vertical clips on segments of the recordings.

Runs on the processor only. Needs mediapipe and OpenCV: use the python of the OpenShorts environment
(docs/stage01/11_engine_setup.md). Everything is written to the data folder, check09/.

  python run.py scan К1-З2   coarse scene timeline of a whole recording -> scan_<recording>.json
  python run.py detect       segments.json -> detect.json and frames/ (regions drawn on a source frame)
  python run.py render       detect.json -> clips/, sheets/ (source frame next to the clip frame), the rating sheet
  python run.py selftest

--data FOLDER: another folder instead of check09. If it has place.json ({"cams": [[x, y, w, h], ...]}, the camera windows
marked once for the channel), detect takes the camera from there instead of looking for it in each segment.

segments.json: [{"id": "01", "rec": "К1-З2", "start": 360, "dur": 30, "truth": ["face"]}], truth is the
order of scene types a person saw in the frames of the segment (absent: not compared).
"""
import csv
import json
import subprocess
import sys
from pathlib import Path

import cv2
import mediapipe as mp
import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from common.paths import DATA  # noqa: E402

import scene as sc  # noqa: E402

OUT = DATA / "check09"
STEP = 0.5  # seconds between the frames the detector looks at
_detector = None


def rec_path(rec):
    return DATA / "check05" / rec / f"{rec}_full.mp4"


def probe(path):
    out = subprocess.run(["ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries",
                          "stream=width,height,r_frame_rate", "-of", "json", str(path)],
                         capture_output=True, text=True, check=True).stdout
    s = json.loads(out)["streams"][0]
    n, d = s["r_frame_rate"].split("/")
    return s["width"], s["height"], int(n) / int(d)


def frames(path, W, H, start=0, dur=None, vf="fps=2", keyonly=False):
    """Frames as BGR arrays of W x H (the size after `vf`)."""
    cmd = (["ffmpeg", "-v", "error"] + (["-skip_frame", "nokey"] if keyonly else []) + ["-ss", str(start)]
           + (["-t", str(dur)] if dur else []) + ["-i", str(path), "-an", "-vf", vf, "-f", "rawvideo", "-pix_fmt", "bgr24", "-"])
    with subprocess.Popen(cmd, stdout=subprocess.PIPE) as p:
        while len(buf := p.stdout.read(W * H * 3)) == W * H * 3:
            yield np.frombuffer(buf, np.uint8).reshape(H, W, 3)


def faces(img):
    """Faces in the whole frame and in its four quarters: in the whole frame the detector misses the small camera-window face."""
    # shortcut: a small face lying on the middle lines of the frame is missed, add overlapping tiles if a camera window sits there
    global _detector
    if _detector is None:
        _detector = mp.solutions.face_detection.FaceDetection(model_selection=1, min_detection_confidence=0.5)
    H, W = img.shape[:2]
    found = []
    for ox, oy, w, h in [(0, 0, W, H), (0, 0, W // 2, H // 2), (W // 2, 0, W // 2, H // 2),
                         (0, H // 2, W // 2, H // 2), (W // 2, H // 2, W // 2, H // 2)]:
        res = _detector.process(cv2.cvtColor(img[oy:oy + h, ox:ox + w], cv2.COLOR_BGR2RGB))
        for d in res.detections or []:
            b = d.location_data.relative_bounding_box
            found.append((int(ox + b.xmin * w), int(oy + b.ymin * h), int(b.width * w), int(b.height * h)))
    return found


def scan(rec):
    path = rec_path(rec)
    W, H, _ = probe(path)
    per = [faces(f) for f in frames(path, W, H, vf="fps=1/5", keyonly=True)]
    if not per:
        sys.exit(f"no frames read from {path}")
    sp = sc.spot(per, W, min_share=0.02)
    labs = [sc.label(f, sp, W) for f in per]
    res = {"rec": rec, "samples": len(labs), "spot": sp,
           "share": {lab: round(labs.count(lab) / len(labs), 3) for lab in sorted(set(labs))},
           "scenes": sc.scenes(labs, 5, min_len=10)}
    (OUT / f"scan_{rec}.json").write_text(json.dumps(res, ensure_ascii=False, indent=1), encoding="utf-8")
    print(rec, res["samples"], "samples", res["share"], len(res["scenes"]), "scenes")


def cut_time(path, fps, t0):
    """The moment of the biggest change between two neighbouring frames in [t0, t0 + STEP]."""
    small = [f.astype(np.int16) for f in frames(path, 320, 180, t0, STEP + 1 / fps, f"fps={fps:g},scale=320:180")]
    if len(small) < 2:
        return t0 + STEP / 2
    diffs = [np.abs(b - a).mean() for a, b in zip(small, small[1:])]
    return t0 + (int(np.argmax(diffs)) + 1) / fps


def median_box(boxes):
    return tuple(int(v) for v in np.median(np.array(boxes), axis=0))


def marked(lab, boxes):
    """The window named by a label of sc.label_at; None for the other scenes and without marked windows."""
    return boxes[int(lab[len("screen_cam"):])] if boxes and lab.startswith("screen_cam") else None


def regions(lab, imgs, per, sp, W, H, place=None):
    """place: the marked camera window; without it the window is looked for around the face."""
    if lab == "face":
        fs = [f for f in (sc.big_face(p, W) for p in per) if f]
        face = median_box(fs)
        crop = sc.crop_face(face, W, H)
        return {"face": face, "crop": crop, "face_inside": round(sum(sc.inside(f, crop) for f in fs) / len(fs), 2)}
    if lab == "screen_cam":
        fs = [f for f in (sc.face_in(p, place, W) if place else sc.cam_face(p, sp, W) for p in per) if f]
        face = median_box(fs) if fs else place  # no face in the marked window all the scene: its middle
        gray = np.array([cv2.cvtColor(i, cv2.COLOR_BGR2GRAY) for i in imgs[::max(1, len(imgs) // 30)]], np.int16)
        gx = np.zeros((H, W), np.float32)
        gy = np.zeros((H, W), np.float32)
        gx[:, 1:] = np.percentile(np.abs(np.diff(gray, axis=2)), 20, axis=0)
        gy[1:, :] = np.percentile(np.abs(np.diff(gray, axis=1)), 20, axis=0)
        box, found = (tuple(place), True) if place else sc.cam_box(gx, gy, face)
        motion = np.abs(np.diff(gray, axis=0)).mean(axis=0) if len(gray) > 1 else np.zeros((H, W))
        energy = motion.sum(axis=0)
        energy[box[0]:box[0] + box[2]] = 0  # the camera column and the chat under it are not the screen
        return {"face": face, "cam_box": box, "cam_found": found,
                "cam_crop": sc.fit(box, sc.centre(face), sc.OUT_W / sc.TOP_H), "screen_crop": sc.crop_screen(energy, W, H)}
    return {}


def draw(img, s):
    img = img.copy()
    for key, colour in (("face", (0, 255, 0)), ("cam_box", (255, 0, 0)), ("crop", (0, 255, 255)),
                        ("cam_crop", (0, 255, 255)), ("screen_crop", (0, 0, 255))):
        if key in s:
            x, y, w, h = s[key]
            cv2.rectangle(img, (x, y), (x + w, y + h), colour, 6)
    return cv2.resize(img, (640, 360))


def detect():
    segs = json.loads((OUT / "segments.json").read_text(encoding="utf-8"))
    boxes = json.loads((OUT / "place.json").read_text(encoding="utf-8"))["cams"] if (OUT / "place.json").exists() else []
    (OUT / "frames").mkdir(exist_ok=True)
    for seg in segs:
        path = rec_path(seg["rec"])
        W, H, fps = probe(path)
        imgs = list(frames(path, W, H, seg["start"], seg["dur"], f"fps={1 / STEP:g}"))
        per = [faces(i) for i in imgs]
        sp = sc.spot(per, W)
        if boxes:
            grays = (cv2.cvtColor(i, cv2.COLOR_BGR2GRAY) for i in imgs)
            labs = [sc.label_at(f, [sc.edges_seen(g, b) for b in boxes], boxes, W) for f, g in zip(per, grays)]
        else:
            labs = [sc.label(f, sp, W) for f in per]
        runs = sc.scenes(labs, STEP)
        seg["scenes"] = []
        for k, (a, b, lab) in enumerate(runs):
            ia, ib = round(a / STEP), round(b / STEP)
            place = marked(lab, boxes)
            lab = "screen_cam" if place else lab
            s = {"start": round(cut_time(path, fps, seg["start"] + a - STEP) - seg["start"], 3) if k else 0, "end": seg["dur"], "label": lab}
            if k:
                seg["scenes"][-1]["end"] = s["start"]
            s.update(regions(lab, imgs[ia:ib], per[ia:ib], sp, W, H, place))
            cv2.imwrite(str(OUT / "frames" / f"{seg['id']}_{k}.jpg"), draw(imgs[(ia + ib) // 2], s))
            seg["scenes"].append(s)
        seg["scene_ok"] = [s["label"] for s in seg["scenes"]] == seg["truth"] if "truth" in seg else None
        print(seg["id"], seg["rec"], "truth", seg.get("truth"), "found", [(s["label"], s["start"]) for s in seg["scenes"]],
              {True: "ok", False: "WRONG", None: "-"}[seg["scene_ok"]], flush=True)
    (OUT / "detect.json").write_text(json.dumps(segs, ensure_ascii=False, indent=1), encoding="utf-8")
    print("scene order right:", sum(s["scene_ok"] is True for s in segs), "of", sum("truth" in s for s in segs))


def clip_frame(clip, t):
    got = list(frames(clip, sc.OUT_W, sc.OUT_H, max(0, t), 0.2, "fps=30"))
    return cv2.resize(got[0], (202, 360)) if got else np.zeros((360, 202, 3), np.uint8)


def render_clip(seg, clip):
    pieces = [dict(s) for s in seg["scenes"]]
    pieces[-1]["end"] = seg["dur"] + 1  # trim past the end: the last frames are not lost to rounding
    # -r 30 and 6 threads: the layout is judged, not the render (check 10), and the PC is shared with other measurements
    subprocess.run(["ffmpeg", "-v", "error", "-y", "-ss", str(seg["start"]), "-t", str(seg["dur"]), "-i", str(rec_path(seg["rec"])),
                    "-filter_complex", sc.filtergraph(pieces), "-map", "[v]", "-map", "0:a", "-r", "30", "-c:v", "libx264",
                    "-preset", "veryfast", "-crf", "20", "-threads", "6", "-c:a", "aac", str(clip)], check=True)


def render():
    segs = json.loads((OUT / "detect.json").read_text(encoding="utf-8"))
    for d in ("clips", "sheets"):
        (OUT / d).mkdir(exist_ok=True)
    rows = []
    for seg in segs:
        clip = OUT / "clips" / f"09_{seg['id']}.mp4"
        render_clip(seg, clip)
        parts = []
        for k, s in enumerate(seg["scenes"]):
            src = cv2.imread(str(OUT / "frames" / f"{seg['id']}_{k}.jpg"))
            parts.append(np.hstack([src, clip_frame(clip, (s["start"] + s["end"]) / 2)]
                                   + ([clip_frame(clip, s["start"] - 0.1), clip_frame(clip, s["start"] + 0.1)] if k else [])))
        width = max(p.shape[1] for p in parts)
        sheet = np.vstack([cv2.copyMakeBorder(p, 0, 0, 0, width - p.shape[1], cv2.BORDER_CONSTANT) for p in parts])
        cv2.imwrite(str(OUT / "sheets" / f"{seg['id']}.jpg"), sheet)
        rows.append([clip.name, seg["rec"], seg["start"], seg["dur"], " -> ".join(s["label"] for s in seg["scenes"]), "", ""])
        print(clip.name, "done", flush=True)
    sheet_path = OUT / "оценка_раскладки.csv"
    if sheet_path.exists():  # the user's marks are not overwritten by a re-render
        print("rating sheet kept:", sheet_path)
        return
    with open(sheet_path, "w", newline="", encoding="utf-8-sig") as f:
        w = csv.writer(f, delimiter=";")
        w.writerow(["клип", "запись", "начало, с", "длина, с", "сцены (программа)", "раскладка верная (да/нет)", "что не так"])
        w.writerows(rows)


def selftest():
    boxes = [[0, 0, 447, 312], [23, 251, 420, 319]]
    assert marked("screen_cam1", boxes) == boxes[1] and marked("face", boxes) is None and marked("screen_cam", []) is None
    imgs = [np.zeros((1080, 1920, 3), np.uint8)] * 3
    r = regions("screen_cam", imgs, [[], [], []], None, 1920, 1080, marked("screen_cam1", boxes))  # no face in the window at all
    assert r["cam_box"] == tuple(boxes[1]) and r["cam_crop"] == (22, 260, 420, 298), r  # even numbers: one pixel out on the left
    r = regions("screen_cam", imgs, [[(60, 300, 90, 90)], [(900, 500, 100, 100)], []], None, 1920, 1080, boxes[1])
    assert r["face"] == (60, 300, 90, 90), r  # a face elsewhere is not the streamer
    print("run: ok")


if __name__ == "__main__":
    if "--data" in sys.argv:
        i = sys.argv.index("--data")
        OUT = DATA / sys.argv[i + 1]
        del sys.argv[i:i + 2]
    OUT.mkdir(exist_ok=True)
    cmd = sys.argv[1] if len(sys.argv) > 1 else ""
    if cmd == "scan" and len(sys.argv) == 3:
        scan(sys.argv[2])
    elif cmd == "detect":
        detect()
    elif cmd == "render":
        render()
    elif cmd == "selftest":
        selftest()
    else:
        sys.exit(__doc__)
