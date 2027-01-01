import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import numpy as np

from clipforge_worker.runner import main

WINDOW = (600, 400, 500, 300)


class MarkSeenTest(unittest.TestCase):
    """The whole command on drawn frames."""

    def seen(self, mark, *windows):
        """windows: one on each frame; None: there is none."""
        frames = np.full((len(windows), 1080, 1920, 3), 16, np.uint8)
        for frame, window in zip(frames, windows, strict=True):
            if window:
                x, y, w, h = window
                frame[y : y + h, x : x + w] = 128
        with tempfile.TemporaryDirectory(prefix="кадр ") as folder:
            pictures, out, file = (Path(folder, name) for name in ("frames", "out", "job.json"))
            frames.tofile(pictures)
            file.write_text(json.dumps({"frames": str(pictures), "mark": mark, "out": str(out)}), encoding="utf-8")
            self.assertEqual(main(["mark_seen", str(file)]), 0)
            return out.read_text(encoding="utf-8")

    def test_CAM_14_a_digit_for_every_frame(self):
        self.assertEqual(self.seen(WINDOW, WINDOW, None, WINDOW), "101")

    def test_CAM_14_the_limit_is_the_one_of_LAY_2(self):
        x, y, w, h = WINDOW
        for off, seen in (14, "1"), (15, "0"):
            self.assertEqual(self.seen((x, y + off, w, h - off), WINDOW), seen)
        self.assertEqual(self.seen((x, y + 38, w - 19, h - 38), WINDOW), "0")  # the mark of the live check

    def test_CAM_14_a_window_close_to_the_edge_of_the_frame(self):
        self.assertEqual(self.seen((0, 0, 400, 300), (0, 0, 400, 300)), "1")
        self.assertEqual(self.seen((0, 380, 400, 300), (0, 380, 400, 300)), "1")


if __name__ == "__main__":
    unittest.main()
