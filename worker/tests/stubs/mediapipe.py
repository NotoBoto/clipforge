"""Stands for mediapipe in tests, also in those of the engine: the "face" is everything red in the picture."""

from types import SimpleNamespace

import numpy as np


class FaceDetection:
    def __init__(self, **_):
        pass

    def process(self, image):
        red = (image[:, :, 0] > 180) & (image[:, :, 1:].max(axis=2) < 80)
        rows, cols = np.flatnonzero(red.any(axis=1)), np.flatnonzero(red.any(axis=0))
        if not len(rows):
            return SimpleNamespace(detections=None)
        h, w = red.shape
        box = SimpleNamespace(
            xmin=cols[0] / w,
            ymin=rows[0] / h,
            width=(cols[-1] + 1 - cols[0]) / w,
            height=(rows[-1] + 1 - rows[0]) / h,
        )
        return SimpleNamespace(detections=[SimpleNamespace(location_data=SimpleNamespace(relative_bounding_box=box))])


solutions = SimpleNamespace(face_detection=SimpleNamespace(FaceDetection=FaceDetection))
