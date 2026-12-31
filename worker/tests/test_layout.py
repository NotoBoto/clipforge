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
import numpy as np

from clipforge_worker import layout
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

    def step(
        self, start: float, end: float, cameras=(CAMERA,), ffmpeg="ffmpeg", zoom=False, words=(), banners=None
    ) -> dict:
        given = {
            "version": 1,
            "clip": "id",
            "start": start,
            "end": end,
            "words": [*words],
            "style": {"face_tracking": True},
        }
        out = self.folder / "sheet.part.json"
        size = {"width": 1920, "height": 1080, "fps": FPS}
        job = {"video": str(self.folder / "video.mkv"), "ffmpeg": ffmpeg, "cameras": cameras, "sheet": given, **size}
        job["zoom"] = zoom
        if banners:
            job["banners"] = banners
        file = self.folder / "job.json"
        file.write_text(json.dumps({**job, "out": str(out)}), encoding="utf-8")
        self.said = io.StringIO()
        with contextlib.redirect_stdout(self.said):
            self.assertEqual(main(["layout", str(file)]), 0)
        sheet = json.loads(out.read_text(encoding="utf-8"))
        self.assertEqual({k: v for k, v in sheet.items() if k not in ("scenes", "zooms", "blurs")}, given)
        self.assertEqual("blurs" in sheet, bool(banners))
        self.assertFalse(any("label" in scene for scene in sheet["scenes"]))
        self.assertEqual("zooms" in sheet, zoom)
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

    def test_LAY_4_a_fade_after_a_jump_is_cut_in_its_middle(self):
        # At 2.8 s a white box comes up: a bigger jump than any two frames of the fade at 2.9...3.1 s.
        before = face("1000") + ",drawbox=0:600:640:480:white:fill:enable='gte(t,2.8)'[a]"
        self.draw((f"{before};{SCREEN}[c];[a][c]xfade=transition=fade:duration=0.2:offset=2.9", 6))
        scenes = self.step(0, 6)["scenes"]
        self.assertEqual([s["kind"] for s in scenes], ["face", "screen_cam"])
        self.assertAlmostEqual(scenes[1]["start"], 3, delta=1.01 / FPS)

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

    def test_ZOOM_1_ZOOM_5_the_zooms_are_in_the_list(self):
        self.draw((face("1000"), 6), (SCREEN, 3))
        words = [{"start": 1.5, "end": 5, "text": "Фраза."}, {"start": 5.1, "end": 8.6, "text": "Экран."}]
        with mock.patch.object(layout, "detector", wraps=layout.detector) as detector:
            sheet = self.step(0.5, 9, zoom=True, words=words)
        detector.assert_called_once()  # the faces are looked for once
        (zoom,) = sheet["zooms"]
        self.assertEqual((zoom["start"], zoom["end"], zoom["back"], zoom["scale"]), (1.5, 5, 5.6, 1.12))
        self.assertAlmostEqual(zoom["x"], (1120 - 816) * 1080 / 606, delta=4)
        self.assertAlmostEqual(zoom["y"], 540 * 1080 / 606, delta=4)
        same = self.step(0.5, 9, words=words)  # ZOOM-6: switched off, the rest is the same
        self.assertEqual(same["scenes"], sheet["scenes"])

    def test_BAN_2_the_places_of_the_scene_and_of_the_window(self):
        self.draw((face("1000"), 3), (SCREEN, 3))
        other, place = [0, 700, 40, 40], [1500, 900, 200, 100]
        sheet = self.step(
            0, 6, [[1000, 700, 400, 300], CAMERA], banners={"screen_cam0": [other], "screen_cam1": [place]}
        )
        begin = round(sheet["scenes"][1]["start"] - 1.1, 3)
        found = {"place": layout.named(place), "start": begin, "end": 6, "sigma": 30}
        self.assertEqual(sheet["blurs"], [found])

    def test_BAN_6_a_window_that_is_not_marked(self):
        self.draw(("color=c=0x303030:s=1920x1080:r=30,drawbox=1700:120:90:90:red:fill", 4))
        on_face, other = [1530, 0, 390, 210], [1604, 868, 316, 212]
        sheet = self.step(0, 4, banners={"screen": [on_face, other]})
        self.assertEqual(sheet["blurs"], [{"place": layout.named(other), "start": 0, "end": 4, "sigma": 30}])

    def test_LAY_2_LAY_3_the_window_that_is_there_is_taken(self):
        self.draw((SCREEN, 3))
        for cameras in ([CAMERA, [1000, 700, 400, 300]], [[1000, 700, 400, 300], CAMERA]):
            (scene,) = self.step(0, 3, cameras)["scenes"]
            self.assertEqual(scene["cam_crop"], {"x": 0, "y": 0, "width": 438, "height": 312})

    def test_LAY_2_a_place_as_large_as_the_frame(self):
        self.draw((face("1000"), 3), ("color=c=0x303030:s=1920x1080:r=30", 3))
        scenes = self.step(0, 6, [[0, 0, 1920, 1080]])["scenes"]
        self.assertEqual([s["kind"] for s in scenes], ["face", "screen"])

    def test_an_error_of_ffmpeg_after_good_frames_is_a_failure_of_the_step(self):
        self.draw((face("1000"), 3))
        broken = self.folder / "ffmpeg.cmd"
        broken.write_text("@ffmpeg %*\n@exit /b 3\n", encoding="ascii")
        said = io.StringIO()
        with self.assertRaises(AssertionError), mock.patch("sys.stderr", said):
            self.step(0, 3, ffmpeg=str(broken))
        self.assertIn("CalledProcessError", said.getvalue())
        self.assertFalse((self.folder / "sheet.part.json").exists())

    def test_a_broken_video_is_a_failure_of_the_step(self):
        (self.folder / "video.mkv").write_bytes(b"not a video")
        with self.assertRaises(AssertionError), mock.patch("sys.stderr", io.StringIO()):
            self.step(0, 3)
        self.assertFalse((self.folder / "sheet.part.json").exists())


class PartsTest(unittest.TestCase):
    """Parts of the step on made-up pictures and faces."""

    def setUp(self):
        self.job = {"width": 1920, "height": 1080}

    def test_LAY_1_faces_are_looked_for_in_the_quarters_too(self):
        image = np.zeros((1080, 1920, 3), np.uint8)
        image[100:200, 150:250] = image[700:900, 1300:1500] = (0, 0, 255)
        found = layout.detector()(image)  # the imitation takes everything red in a picture for one face
        self.assertEqual(found, [(150, 100, 1350, 800), (150, 100, 100, 100), (1300, 700, 200, 200)])

    def test_LAY_4_no_change_between_the_first_and_the_last_frame(self):
        # the kind of the scene is told wrongly, the picture is the same at both ends of the window
        still, moved = np.zeros((180, 320, 3), np.uint8), np.full((180, 320, 3), 9, np.uint8)
        with mock.patch.object(layout, "frames", return_value=[still, moved, still]):
            self.assertEqual(layout.cut_time({"fps": FPS}, 5.0), 5.0)

    def blurs(self, scenes, banners, width=1920, height=1080, faces=()):
        """{place: [(start, end)]} of scenes (start, end, label); faces: [(first second, last one, face)]."""
        job = {"width": width, "height": height, "banners": banners, "cameras": [CAMERA]}
        times = [scenes[0][0] + i / 2 for i in range(round(2 * (scenes[-1][1] - scenes[0][0])))]
        seen = [[face for a, b, face in faces if a <= t < b] for t in times]
        self.said = io.StringIO()
        with contextlib.redirect_stderr(self.said):
            found = layout.blurs(
                job, [{"start": a, "end": b} for a, b, _ in scenes], [label for _, _, label in scenes], seen
            )
        self.assertTrue(all(b["sigma"] == 30 * width / 1920 for b in found))
        result = {}
        for b in found:
            result.setdefault(tuple(b["place"].values()), []).append((b["start"], b["end"]))
        return result

    def test_BAN_2_near_a_change_the_places_of_both_scenes(self):
        a, b, c = (0, 0, 40, 40), (100, 0, 40, 40), (200, 0, 40, 40)
        scenes = [(10, 20, "face"), (20, 23, "screen_cam0"), (23, 30, "face"), (30, 40, "screen")]
        self.assertEqual(
            self.blurs(scenes, {"face": [a, b], "screen_cam0": [b, c]}),
            {a: [(10, 21.1), (21.9, 31.1)], b: [(10, 31.1)], c: [(18.9, 24.1)]},
        )
        self.assertEqual(self.blurs(scenes, {"screen": [a]}), {a: [(28.9, 40)]})
        # shorter than the fades around it: one time, not two over each other
        short = [(10, 20, "face"), (20, 20.8, "screen"), (20.8, 30, "face")]
        self.assertEqual(self.blurs(short, {"face": [a]}), {a: [(10, 30)]})

    def test_BAN_2_odd_edges_go_outwards_but_not_out_of_the_frame(self):
        found = self.blurs([(0, 9, "face")], {"face": [(1001, 601, 100, 101), (1181, 621, 99, 99)]}, 1280, 720)
        self.assertEqual(list(found), [(1000, 600, 102, 102), (1180, 620, 100, 100)])

    def test_BAN_6_the_face_of_the_streamer_is_never_blurred(self):
        a, b, streamer = (1500, 0, 400, 200), (1600, 900, 300, 100), (1700, 150, 90, 90)
        places = {"face": [a], "screen": [a, b], "screen_cam0": [b]}
        scene = [(10, 40, "screen")]
        self.assertEqual(self.blurs(scene, places, faces=[(10, 40, streamer)]), {b: [(10, 40)]})
        self.assertEqual(self.said.getvalue().count("BAN-6"), 1)  # a layout the profile does not know leaves a trace
        # the layout comes in the middle of a scene; two seconds more on both sides, a hand may hide the face there
        self.assertEqual(self.blurs(scene, places, faces=[(20, 30, streamer)])[a], [(10, 18.25), (31.75, 40)])
        # the hand hides it in the middle
        hidden = [(10, 20, streamer), (22, 40, streamer)]
        self.assertEqual(self.blurs(scene, places, faces=hidden), {b: [(10, 40)]})
        # the neighbours blur a too, near the change as well (BAN-2), but not over the face; a new scene is not touched
        around = [(10, 20, "face"), (20, 30, "screen_cam0"), (30, 40, "face")]
        self.assertEqual(self.blurs(around, places, faces=[(20, 30, streamer)])[a], [(10, 20), (30, 40)])

    def test_BAN_6_other_faces_leave_the_blur(self):
        a, b = (1500, 0, 400, 200), (1600, 900, 300, 100)
        streamer, logo = (1700, 150, 90, 90), (1700, 850, 90, 90)
        places = {"screen": [a, b], "screen_cam0": [a, (300, 200, 300, 100)]}
        whole = {a: [(10, 40)], b: [(10, 40)]}
        scene = [(10, 40, "screen")]
        self.assertEqual(self.blurs(scene, places, faces=[(20, 21.5, streamer)]), whole)  # three samples
        self.assertEqual(self.blurs(scene, places, faces=[(20, 30, (1700, 150, 60, 60))]), whole)  # an avatar
        self.assertEqual(self.blurs(scene, places, faces=[(20, 30, (1700, 200, 90, 90))]), whole)  # beside the place
        self.assertEqual(self.said.getvalue(), "")
        # the drawing of the banner itself passes for a face while the streamer is on the other place
        both = [(10, 40, streamer), (20, 34, logo)]
        self.assertEqual(self.blurs(scene, places, faces=both), {b: [(10, 40)]})
        # in the marked layout only the face in the window counts
        scene, in_window = [(10, 40, "screen_cam0")], (320, 180, 100, 100)
        self.assertEqual(self.blurs(scene, places, faces=[(10, 40, streamer)])[a], [(10, 40)])
        self.assertEqual(list(self.blurs(scene, places, faces=[(10, 40, in_window)])), [a])

    def test_LAY_6_the_camera_window_is_not_the_screen(self):
        grays = [np.zeros((1080, 1920), np.uint8) for _ in range(4)]
        for gray in grays[::2]:
            gray[:312, :446] = 255  # the streamer waves
            gray[400:450, 1500:1700] = 100  # a little thing moves on the screen
        scene = layout.window_scene(self.job, CAMERA, [[]] * 4, grays)
        left = scene["screen_crop"]["x"]
        self.assertTrue(left <= 1500 and 1700 <= left + scene["screen_crop"]["width"], left)

    def test_LAY_9_a_scene_begins_with_the_face_of_the_still_crop(self):
        for wide, other in (
            ((200, 300, 310, 310), (1400, 300, 300, 300)),
            ((1400, 300, 310, 310), (200, 300, 300, 300)),
        ):
            scene = layout.face_scene(self.job, 0, [[other, wide]] * 6, [0.25 + i / 2 for i in range(6)])
            self.assertEqual([p["x"] for p in scene["path"]], [wide[0] + 155 - 303])

    def test_ZOOM_4_of_two_faces_the_one_the_crop_goes_with(self):
        near, wider = (200, 300, 300, 300), (1400, 300, 310, 310)
        scene = {"kind": "face", "start": 0, "end": 3, "crop": {"x": 47, "y": 0, "width": 606, "height": 1080}}
        seen = layout.followed({**self.job, "sheet": {"start": 0}}, [scene], [[wider, near]] * 6)
        self.assertEqual(seen, [(0.25 + i / 2, near) for i in range(6)])

    def test_LAY_9_no_face_near_the_still_crop_it_stands_there(self):
        scene = layout.face_scene(
            self.job, 0, [[(0, 300, 300, 300)], [(1600, 300, 300, 300)], [], []], [0.25, 0.75, 1.25, 1.75]
        )
        self.assertEqual(scene["path"], [{"time": 0, "x": scene["crop"]["x"]}])


if __name__ == "__main__":
    unittest.main()
