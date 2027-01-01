"""The command "mark_seen": does the step "layout" know a marked camera window by its border (CAM-14, LAY-2)?

job: frames - a file with pictures 1920x1080 one after another, three bytes a point, blue first; mark - [x, y, width,
height]; out - a digit for every picture: 1 - the window is known, 0 - it is not. Only the processor is used.
"""

from pathlib import Path

import cv2
import numpy as np

from clipforge_worker import scene as sc


def run(job: dict, _progress) -> None:
    pictures = np.fromfile(job["frames"], np.uint8).reshape(-1, 1080, 1920, 3)
    # Without the faces: a big one may be anywhere on the screen, and only the border tells the window then.
    labels = [
        sc.label_at([], [sc.edges_seen(cv2.cvtColor(p, cv2.COLOR_BGR2GRAY), job["mark"])], [job["mark"]], 1920)
        for p in pictures
    ]
    Path(job["out"]).write_text("".join("0" if label == "screen" else "1" for label in labels), encoding="utf-8")
