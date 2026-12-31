"""The command "frame_kind": the kind of the scene of one frame, told as the step "layout" tells it (LAY-2, CHN-4).

job: frame - a picture; width, height - its size; cameras - the marked camera windows in its pixels,
[[x, y, width, height]], they may be none; out - the label of scene.py, bare text. Only the processor is used.
"""

from pathlib import Path

import cv2
import numpy as np

from clipforge_worker import scene as sc
from clipforge_worker.layout import detector


def run(job: dict, _progress) -> None:
    # Not cv2.imread: it does not open a path with Russian letters.
    image = cv2.imdecode(np.fromfile(job["frame"], np.uint8), cv2.IMREAD_COLOR)
    if image is None or image.shape[:2] != (job["height"], job["width"]):
        raise ValueError("not a picture of this size")  # of another size: the windows would be looked for elsewhere
    gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    boxes = job["cameras"]
    label = sc.label_at(detector()(image), [sc.edges_seen(gray, box) for box in boxes], boxes, job["width"])
    Path(job["out"]).write_text(label, encoding="utf-8")
