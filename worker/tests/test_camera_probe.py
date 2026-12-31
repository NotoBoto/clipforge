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
        with (
            tempfile.TemporaryDirectory() as tmp,
            mock.patch.object(probe, "OUT", Path(tmp)),
            mock.patch.object(sys, "argv", ["camera_probe.py", "propose", "check"]),
            mock.patch.object(probe, "look", side_effect=AssertionError("must not run")),
            self.assertRaises(SystemExit) as stopped,
        ):
            probe.main()
        self.assertIn("bar", str(stopped.exception))


if __name__ == "__main__":
    unittest.main()
