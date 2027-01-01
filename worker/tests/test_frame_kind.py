import json
import sys
import tempfile
import unittest
from pathlib import Path

WORKER = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(WORKER), str(WORKER / "tests" / "stubs")]  # stubs: an imitation of mediapipe, its face is red
import cv2
import numpy as np

from clipforge_worker.runner import main

FIRST, SECOND = [0, 0, 446, 312], [1400, 700, 400, 300]
BIG, SMALL, OUTSIDE = [900, 300, 240, 240], [150, 100, 100, 100], [900, 300, 100, 100]
RED, GRAY = (0, 0, 255), (128, 128, 128)


class FrameKindTest(unittest.TestCase):
    """The whole command on drawn frames 1920x1080."""

    def kind(self, *drawn, cameras=(FIRST, SECOND), width=1920):
        """drawn: (place, colour) one over another; the answer is None when the command failed."""
        image = np.full((1080, 1920, 3), 16, np.uint8)
        for (x, y, w, h), colour in drawn:
            image[y : y + h, x : x + w] = colour
        with tempfile.TemporaryDirectory(prefix="кадр ") as folder:
            frame, out, file = (Path(folder, name) for name in ("frame.png", "out.txt", "job.json"))
            frame.write_bytes(cv2.imencode(".png", image)[1])
            job = {"frame": str(frame), "width": width, "height": 1080, "cameras": cameras, "out": str(out)}
            file.write_text(json.dumps(job), encoding="utf-8")
            return out.read_text(encoding="utf-8") if main(["frame_kind", str(file)]) == 0 else None

    def test_LAY_2_without_a_window_on_the_frame(self):
        self.assertEqual(self.kind((BIG, RED)), "face")
        self.assertEqual(self.kind((OUTSIDE, RED)), "screen")
        self.assertEqual(self.kind(), "screen")

    def test_LAY_2_a_window_is_told_by_its_border_or_by_the_face_in_it(self):
        self.assertEqual(self.kind((FIRST, GRAY), (SMALL, RED)), "screen_cam0")
        self.assertEqual(self.kind((FIRST, GRAY)), "screen_cam0")
        self.assertEqual(self.kind((SMALL, RED)), "screen_cam0")

    def test_LAY_2_a_big_face_of_a_game_and_a_window_marked_inexactly(self):
        mine, his = [1400, 690, 400, 310], [1550, 800, 100, 100]
        game = ([860, 280, 320, 320], GRAY), (BIG, RED)
        self.assertEqual(self.kind(*game, (SECOND, GRAY), (his, RED), cameras=[mine]), "screen_cam0")
        self.assertEqual(self.kind(*game, (SECOND, GRAY), cameras=[mine]), "screen_cam0")  # his face is not found

    def test_LAY_2_the_streamer_on_the_whole_frame_and_things_on_the_shelf(self):
        # A toy where the window would be, and the edge of the shelf along one side of it.
        shelf = [0, 310, 1920, 20]
        self.assertEqual(self.kind((shelf, GRAY), (SMALL, RED), (BIG, RED)), "face")

    def test_LAY_2_which_of_two_windows(self):
        self.assertEqual(self.kind((SECOND, GRAY)), "screen_cam1")
        # Both are there: the one with the clearer border.
        self.assertEqual(self.kind(([0, 0, 446, 200], GRAY), (SMALL, RED), (SECOND, GRAY)), "screen_cam1")

    def test_LAY_7_no_windows_are_marked_and_none_is_looked_for(self):
        self.assertEqual(self.kind((FIRST, GRAY), (SMALL, RED), cameras=()), "screen")
        self.assertEqual(self.kind((BIG, RED), cameras=()), "face")

    def test_a_frame_of_another_size_is_a_failure(self):
        self.assertIsNone(self.kind((BIG, RED), width=1280))


if __name__ == "__main__":
    unittest.main()
