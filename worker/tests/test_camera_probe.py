"""PROBE-1: the rules of tools/stage03/camera_probe.py on drawn frames; here because CI runs the Python tests of this folder."""

import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools" / "stage03"))
import camera_probe as probe

WINDOW = (1500, 700, 400, 300)
FACE = (1650, 800, 100, 100)
BIG = (800, 300, 400, 400)


def drawn(number, window=None):
    """A smooth picture, another one in every frame; the window is bright with a dark border line."""
    gray = np.tile(np.linspace(20 + number, 90 + number, 1920), (1080, 1)).astype(np.uint8)
    if window:
        x, y, w, h = window
        gray[y : y + h, x : x + w] = 200 - number
    return gray


class CameraProbeTest(unittest.TestCase):
    def test_PROBE_1_every_kind_of_scene(self):
        faces = [[FACE]] * 10 + [[]] * 3 + [[BIG]] * 8 + [[]] * 6 + [[(300, 200, 90, 90)]] * 8
        grays = [drawn(i, WINDOW if i < 13 else None) for i in range(35)]
        boxes, labels = probe.propose(faces, grays)
        self.assertEqual(boxes, [WINDOW])
        # the window without a face is known by its border; a small face without a window is asked about, not passed over
        expected = ["screen_cam0"] * 13 + ["face"] * 8 + ["screen"] * 6 + ["unsure"] * 8
        self.assertEqual(labels, expected)
        found = {k["kind"]: k for k in probe.kinds(boxes, labels, grays)}
        self.assertEqual(
            {k: v["samples"] for k, v in found.items()}, {"screen_cam0": 13, "face": 8, "screen": 6, "unsure": 8}
        )
        self.assertEqual(len(found["screen_cam0"]["show"]), 1)
        self.assertEqual(len(set(found["screen"]["show"])), probe.PLAIN)

    def test_PROBE_1_two_windows_in_one_recording(self):
        other = (0, 0, 440, 300)
        grays = [drawn(i, WINDOW if i < 10 else other) for i in range(20)]
        boxes, labels = probe.propose([[FACE]] * 10 + [[(170, 100, 100, 100)]] * 10, grays)
        self.assertEqual(sorted(boxes), [other, WINDOW])
        self.assertEqual(len(set(labels)), 2)

    def test_PROBE_1_a_strip_at_the_edge_of_the_frame_is_not_the_window(self):
        window = (1500, 0, 405, 300)  # 15 points of something else between the window and the edge
        grays = [drawn(i, window) for i in range(10)]
        for gray in grays[:2]:  # its right side is a little weaker than the others, as in a real recording
            gray[0:300, 1905:] = gray[0, 1904]
        boxes, _ = probe.propose([[(1650, 100, 100, 100)]] * 10, grays)
        self.assertEqual(boxes, [window])

    def test_PROBE_1_a_camera_that_fades_out_is_doubted(self):
        # the camera is lost in the panel on the right of it: the panel begins with a line further on and is as high
        grays = [drawn(i) for i in range(10)]
        for i, gray in enumerate(grays):
            gray[300:700, 0:500] = np.linspace(230 - i, 120, 500)
            gray[300:700, 500:560] = 120
            gray[300:700, 560:1400] = 170
        boxes, labels = probe.propose([[(180, 420, 120, 120)]] * 10, grays)
        self.assertEqual(boxes, [(0, 300, 560, 400)])
        self.assertEqual(probe.kinds(boxes, labels, grays)[0]["doubt"], ["right"])

    def test_PROBE_1_a_faint_side_is_doubted_and_a_clear_window_is_not(self):
        grays = [drawn(i, WINDOW) for i in range(10)]
        self.assertEqual(probe.doubts(grays, WINDOW), [])
        self.assertEqual(probe.doubts(grays, (0, 0, 1920, 1080)), [])  # nothing to judge on the edges of the frame
        for gray in grays[:4]:  # the left side shows in 6 frames of 10
            gray[700:1000, 1300:1501] = gray[700, 1501]
        self.assertEqual(probe.doubts(grays, WINDOW), ["left"])

    def test_PROBE_1_a_rare_window_after_many_other_places(self):
        places = [(100 + 400 * (n % 4), 100 + 300 * (n // 4), 90, 90) for n in range(9)]
        faces = [[place] for place in places for _ in range(12)] + [[FACE]] * 9
        window = (1530, 700, 380, 300)
        boxes, _ = probe.propose(faces, [drawn(i % 50, window if i >= 108 else None) for i in range(117)])
        self.assertEqual(boxes, [window])

    def test_PROBE_1_the_picture_shows_the_window(self):
        # a face where the window would be is enough for the label, but the border is not there in most of the frames
        grays = [drawn(i, WINDOW if i in (2, 11) else None) for i in range(12)]
        kind = probe.kinds([WINDOW], ["screen_cam0"] * 12, grays)[0]
        self.assertEqual((kind["samples"], kind["show"], kind["doubt"]), (12, [11], []))

    def test_PROBE_1_a_rare_kind_is_shown(self):
        grays = [drawn(i) for i in range(20)]
        boxes, labels = probe.propose([[BIG]] * 19 + [[]], grays)
        self.assertEqual({k["kind"]: k["show"] for k in probe.kinds(boxes, labels, grays)}["screen"], [19])

    def test_PROBE_1_page_and_count(self):
        cards = [
            {"id": "c0", "recording": "p1", "kind": "screen_cam0", "box": WINDOW},
            {"id": "c1", "recording": "p1", "kind": "unsure", "box": None},
            {"id": "c2", "recording": "p1", "kind": "face", "box": None},
            {"id": "c3", "recording": "p1", "kind": "face", "box": None},
        ]
        page = json.dumps(probe.shown(cards))
        for hidden in ("unsure", "screen_cam", "1500", "kind", "p1"):
            self.assertNotIn(hidden, page)
        with tempfile.TemporaryDirectory() as tmp:
            for cid, answer in (("c0", "away"), ("c1", "window")):
                probe.save(Path(tmp), cid, {"answer": answer})
            with self.assertRaises(ValueError):
                probe.save(Path(tmp), "c2", {})
            answers = probe.read(Path(tmp) / "answers.json")
        self.assertEqual(len(probe.count(cards, answers)), 1)  # no numbers until the end
        lines = probe.count(cards, {**answers, "c2": {"answer": "window"}, "c3": {"answer": "window"}})
        self.assertIn("right 0, not there 1", lines[0])
        self.assertIn("with a window 1, look at ['c1']", lines[1])
        self.assertIn("kinds of scenes 1, with a window 1, look at ['c2', 'c3']", lines[2])

    def test_PROBE_1_no_check_before_the_bar(self):
        for part in ("check", "check2"):
            with (
                self.subTest(part),
                tempfile.TemporaryDirectory() as tmp,
                mock.patch.object(probe, "OUT", Path(tmp)),
                mock.patch.object(sys, "argv", ["camera_probe.py", "propose", part]),
                mock.patch.object(probe, "look", side_effect=AssertionError("must not run")),
            ):
                with self.assertRaises(SystemExit) as stopped:
                    probe.main()
                self.assertIn("bar", str(stopped.exception))


if __name__ == "__main__":
    unittest.main()
