import contextlib
import io
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

WORKER = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(WORKER), str(WORKER / "tests" / "stubs")]  # stubs: an imitation of mediapipe, its face is red
from clipforge_worker.runner import main

FPS = 30
CAMERA = [0, 0, 446, 312]
# The window with a small red face in it and a moving thing on the right of the screen.
SCREEN = (
    "color=c=0x101010:s=1920x1080:r=30,drawbox=0:0:446:312:0x808080:fill,drawbox=150:100:100:100:red:fill[s];"
    "color=c=white:s=300x300:r=30[t];[s][t]overlay=x='1500+80*sin(9*t)':y=400"
)


def face(x):
    """A red square of 240 pixels with its left edge at x, an expression of the time t."""
    return f"color=c=0x202060:s=1920x1080:r=30[b];color=c=red:s=240x240:r=30[f];[b][f]overlay=x='{x}':y=300:eval=frame"


class LayoutTest(unittest.TestCase):
    """The whole step with the real ffmpeg on drawn videos 1920x1080."""

    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.folder = Path(folder.name)

    def draw(self, *pieces: tuple[str, float]) -> None:
        """The pieces one after another: (filter graph, seconds)."""
        names = []
        for n, (graph, seconds) in enumerate(pieces):
            names.append(self.folder / f"{n}.mkv")
            graph += f",trim=duration={seconds},format=yuv420p"
            program = ["ffmpeg", "-nostdin", "-v", "error", "-y", "-filter_complex", graph]
            subprocess.run([*program, "-c:v", "libx264", "-preset", "ultrafast", str(names[-1])], check=True)
        parts = self.folder / "parts.txt"
        parts.write_text("".join(f"file '{name.name}'\n" for name in names), "utf-8")
        program = ["ffmpeg", "-nostdin", "-v", "error", "-y", "-f", "concat", "-i", str(parts), "-c", "copy"]
        subprocess.run([*program, str(self.folder / "video.mkv")], check=True)

    def step(self, start: float, end: float) -> dict:
        given = {
            "version": 1,
            "clip": "id",
            "start": start,
            "end": end,
            "words": [{"text": "Слово"}],
            "style": {"a": 1},
        }
        out = self.folder / "sheet.part.json"
        size = {"width": 1920, "height": 1080, "fps": FPS}
        job = {"video": str(self.folder / "video.mkv"), "ffmpeg": "ffmpeg", "cameras": [CAMERA], "sheet": given, **size}
        file = self.folder / "job.json"
        file.write_text(json.dumps({**job, "out": str(out)}), encoding="utf-8")
        self.said = io.StringIO()
        with contextlib.redirect_stdout(self.said):
            self.assertEqual(main(["layout", str(file)]), 0)
        sheet = json.loads(out.read_text(encoding="utf-8"))
        self.assertEqual({k: v for k, v in sheet.items() if k != "scenes"}, given)
        self.assertEqual((sheet["scenes"][0]["start"], sheet["scenes"][-1]["end"]), (start, end))
        return sheet

    def assert_whole(self, scene: dict, left) -> None:
        """The square is inside the moving crop in every frame."""
        for n in range(round((scene["end"] - scene["start"]) * FPS)):
            time = scene["start"] + n / FPS
            x = scene["path"][0]["x"]
            for a, b in zip(scene["path"], scene["path"][1:], strict=False):
                x += (b["x"] - a["x"]) * min(max((time - a["time"]) / (b["time"] - a["time"]), 0), 1)
            self.assertTrue(x <= left(time) and left(time) + 240 <= x + scene["crop"]["width"], (time, x, left(time)))

    def test_LAY_2_LAY_3_scenes_and_their_crops(self):
        self.draw((face("1000"), 3), (SCREEN, 3), ("color=c=0x303030:s=1920x1080:r=30", 3))
        first, second, third = self.step(0, 9)["scenes"]
        self.assertEqual([first["kind"], second["kind"], third["kind"]], ["face", "screen_cam", "screen"])
        self.assertEqual(first["crop"], {"x": 816, "y": 0, "width": 606, "height": 1080})  # 1120 is its middle
        cam, screen = second["cam_crop"], second["screen_crop"]
        self.assertEqual(cam, {"x": 0, "y": 0, "width": 438, "height": 312})
        self.assertTrue(screen["x"] <= 1420 and screen["x"] + screen["width"] >= 1860, screen)  # LAY-6: where it moves
        self.assertEqual(set(third), {"start", "end", "kind"})
        self.assertIn('{"done": 9, "total": 9}', self.said.getvalue())  # RUN-4

    def test_LAY_4_the_cut_is_found_to_a_frame(self):
        # The change moves over the half a second between two samples, and the clip does not begin with the recording.
        for frames in (90, 93, 96, 98, 100, 103):
            with self.subTest(frames=frames):
                self.draw((face("1000"), frames / FPS), (SCREEN, 3))
                scenes = self.step(0.4, 6)["scenes"]
                self.assertEqual([s["kind"] for s in scenes], ["face", "screen_cam"])
                self.assertAlmostEqual(scenes[1]["start"], frames / FPS, delta=1.01 / FPS)
                self.assertEqual(scenes[0]["end"], scenes[1]["start"])

    def test_LAY_9_the_crop_goes_with_the_face(self):
        self.draw((face("100+120*t"), 12))
        (scene,) = self.step(0, 12)["scenes"]
        self.assertGreater(len(scene["path"]), 4)
        self.assert_whole(scene, lambda time: 100 + 120 * time)

    def test_LAY_9_the_crop_stands(self):
        for name, x in {
            "trembles": "800+40*sin(7*t)",
            "lost for a sample": "if(between(t,2.6,3.1),-300,800)",
        }.items():
            with self.subTest(name):
                self.draw((face(x), 6))
                (scene,) = self.step(0, 6)["scenes"]
                self.assertEqual(len(scene["path"]), 1)

    def test_LAY_9_a_new_scene_begins_at_its_own_place(self):
        self.draw((face("100"), 3), (SCREEN, 3), (face("1600"), 3))
        scenes = self.step(0, 9)["scenes"]
        self.assertEqual([s["kind"] for s in scenes], ["face", "screen_cam", "face"])
        self.assertEqual([[p["x"] for p in s["path"]] for s in scenes[::2]], [[0], [1314]])
        self.assertEqual(scenes[2]["path"][0]["time"], scenes[2]["start"])

    def test_a_broken_video_is_a_failure_of_the_step(self):
        (self.folder / "video.mkv").write_bytes(b"not a video")
        with self.assertRaises(AssertionError), mock.patch("sys.stderr", io.StringIO()):
            self.step(0, 3)
        self.assertFalse((self.folder / "sheet.part.json").exists())


if __name__ == "__main__":
    unittest.main()
