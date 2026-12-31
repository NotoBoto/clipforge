"""PROBE-1: the comparison of tools/stage03/camera_truth.py on drawn data; here because CI runs the tests of this folder."""

import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools" / "stage03"))
import camera_truth as truth

PLACE = [1000, 600, 400, 300]
OTHER = [0, 0, 500, 400]


def kind(name, show, box=None):
    return {"kind": name, "box": box, "samples": 9, "show": show}


def moved(box, by):
    return [box[0] + by, *box[1:]]


class CameraTruthTest(unittest.TestCase):
    def compare(self, *kinds):
        known = {
            "cards": [{"id": "a", "box": PLACE}, {"id": "b", "box": OTHER}, {"id": "none", "box": None}],
            "layouts": [
                {"recording": "p1", "card": "a", "ranges": [[0, 100], [300, 400]]},
                {"recording": "p1", "card": "b", "ranges": [[100.5, 200]]},
                {"recording": "p1", "card": "none", "ranges": [[200.5, 299]]},
            ],
        }
        return truth.compare(known, [{"id": "p1", "kinds": list(kinds)}])

    def test_PROBE_1_every_outcome(self):
        lines = self.compare(kind("screen_cam0", [50], moved(PLACE, 12)), kind("unsure", [150]))
        self.assertIn("window 2, silent mistakes 0: right 1", lines[0])
        self.assertIn("asked 1", lines[0])
        # 13 points away is another place; the window nobody asked about is a silent mistake
        lines = self.compare(kind("screen_cam0", [350], moved(PLACE, 13)), kind("face", [150]))
        self.assertIn("window 2, silent mistakes 2: right 0", lines[0])
        self.assertIn("wrong without a warning 1, asked 0, missed without a question 1", lines[0])
        self.assertIn("no window 0", lines[0])

    def test_PROBE_1_the_width_counts_too(self):
        self.assertIn(
            "right 0, wrong with a warning 0, wrong without a warning 1",
            self.compare(kind("screen_cam0", [50], [*PLACE[:2], 413, 300]))[0],
        )

    def test_PROBE_1_a_warning_keeps_a_wrong_frame_from_being_silent(self):
        right = kind("screen_cam1", [150], OTHER)
        wrong = kind("screen_cam0", [50], moved(PLACE, 40))
        self.assertIn("silent mistakes 1", self.compare(right, {**wrong, "doubt": []})[0])
        self.assertIn("silent mistakes 0", self.compare(right, {**wrong, "doubt": ["left"]})[0])
        self.assertIn("silent mistakes 0", self.compare(right, wrong, kind("unsure", [350]))[0])
        self.assertIn(
            "silent mistakes 1", self.compare(right, wrong, kind("unsure", [250]))[0]
        )  # asked in another scene
        warned = self.compare({**right, "doubt": ["top"]}, kind("screen_cam0", [50], PLACE))[0]
        self.assertIn("warnings on right frames 1", warned)

    def test_PROBE_1_extra_frames(self):
        lines = self.compare(
            kind("screen_cam0", [50], PLACE),
            kind("screen_cam1", [60], moved(PLACE, 5)),
            kind("screen_cam2", [250], [600, 100, 300, 200]),
            kind("screen_cam3", [150], OTHER),
            kind("screen", [310, 250]),
        )
        self.assertIn("silent mistakes 0: right 2", lines[0])
        self.assertIn("no window 1, the same window twice 1", lines[0])
        self.assertEqual([line for line in lines if "look at it" in line], [lines[2]])
        self.assertTrue(lines[2].startswith("p1, a"))

    def test_PROBE_1_only_a_confirmed_truth(self):
        cards = [{"id": "a"}, {"id": "b"}]
        for answers in ({}, {"a": {"answer": "right"}}, {"a": {"answer": "right"}, "b": {"answer": "wrong"}}):
            with self.assertRaises(SystemExit):
                truth.confirmed(cards, answers)
        truth.confirmed(cards, {"a": {"answer": "right"}, "b": {"answer": "right"}})

    def test_PROBE_1_the_second_check_has_its_own_folder_and_port(self):
        for part, name, port in (("check", "truth", 8737), ("check2", "truth2", 8738)):
            with (
                mock.patch.object(sys, "argv", ["camera_truth.py", "serve", part]),
                mock.patch.object(truth.ctypes, "windll", create=True),
                mock.patch.object(truth.probe, "read", return_value=[]) as read,
                mock.patch.object(truth.probe.swipe, "serve") as serve,
            ):
                truth.main()
            read.assert_called_once_with(truth.probe.OUT / name / "cards.json")
            self.assertEqual(serve.call_args.args[0], port)

    def test_PROBE_1_other_recordings_are_refused(self):
        with self.assertRaises(SystemExit):
            truth.compare({"cards": [], "layouts": []}, [{"id": "p1", "kinds": []}])

    @unittest.skipUnless(shutil.which("ffmpeg"), "no ffmpeg")
    def test_PROBE_1_every_frame_of_a_card_is_shown(self):
        card = {"id": "a", "box": PLACE, "text": "", "frames": [["p1", 40], ["p1", 120], ["p1", 220]]}
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            truth.probe.swipe.write_json(folder / "truth.json", {"cards": [card]})
            drawn = mock.patch.object(truth.probe, "picture", lambda _, at: np.full((1080, 1920, 3), at, np.uint8))
            with drawn, mock.patch("builtins.print"):
                truth.make(folder, {"p1": "drawn"})
            for n, brightness in enumerate((40, 120, 220)):
                command = [
                    "ffmpeg",
                    "-v",
                    "error",
                    "-ss",
                    str((n + 0.5) * truth.SHOWN),
                    "-i",
                    str(folder / "clips" / "a.mp4"),
                ]
                command += ["-frames:v", "1", "-vf", "crop=20:20:300:300", "-f", "rawvideo", "-pix_fmt", "gray", "-"]
                raw = subprocess.run(command, check=True, capture_output=True).stdout
                self.assertAlmostEqual(np.frombuffer(raw, np.uint8).mean(), brightness, delta=6)


if __name__ == "__main__":
    unittest.main()
