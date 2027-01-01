import contextlib
import io
import json
import random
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
        self,
        start: float,
        end: float,
        cameras=(CAMERA,),
        ffmpeg="ffmpeg",
        zoom=False,
        words=(),
        banners=None,
        faces=True,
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
        job["zoom"], job["faces"] = zoom, faces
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

    def test_LAY_2_a_big_face_of_a_game_does_not_take_the_place_of_the_window(self):
        # The window is at 1400:700, its top is marked 10 points higher; the face of the game comes at 3 s.
        game = (
            face("if(lt(t,3),-300,500)") + ",drawbox=1400:700:400:300:0x808080:fill,drawbox=1550:800:100:100:red:fill"
        )
        self.draw((game, 9))
        (scene,) = self.step(0, 9, cameras=[[1400, 690, 400, 310]])["scenes"]
        self.assertEqual(scene["kind"], "screen_cam")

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

    def test_LAY_10_the_same_picture_is_the_same_scene(self):
        # The face is not found from 0 to 1.9 s, then from 5 to 7 s: the scene is about it from the beginning to the end.
        self.draw((face("if(lt(t,1.9)+between(t,5,7),-300,800)"), 9))
        self.assertEqual([s["kind"] for s in self.step(0, 9)["scenes"]], ["face"])

    def test_LAY_10_a_window_over_the_same_picture_is_a_new_scene(self):
        still = "color=c=0x101010:s=1920x1080:r=30,drawbox=0:0:446:312:0x808080:fill:enable='gte(t,5)'"
        self.draw((still, 8))
        first, second = self.step(0, 8)["scenes"]
        self.assertEqual([first["kind"], second["kind"]], ["screen", "screen_cam"])
        self.assertAlmostEqual(second["start"], 5, delta=1.01 / FPS)

    def held(self, labels, pictures, cameras=(CAMERA,)):
        """The letters of the samples after LAY-10: face, screen, a digit is the number of a window."""
        kinds = {"f": "face", "s": "screen", "0": "screen_cam0", "1": "screen_cam1"}
        job = {"width": 1920, "height": 1080, "cameras": cameras}
        grays = [np.kron(picture, np.ones((6, 6), np.uint8)) for picture in pictures]
        found = layout.hold(job, [kinds[letter] for letter in labels], grays)
        return "".join(letter for kind in found for letter in kinds if kinds[letter] == kind)

    def test_LAY_10_every_sample_of_a_picture_has_a_vote(self):
        a, b = np.zeros((180, 320), np.uint8), np.full((180, 320), 90, np.uint8)
        for labels, pictures, held in (
            ("ffsffsssff", [a] * 10, "f" * 10),
            ("ssssffffff", [a] * 10, "f" * 10),  # an error at the beginning does not stay to the end
            ("ffff0000", [a] * 4 + [b] * 4, "ffff0000"),
            ("fffff000000", [a] * 3 + [b] * 8, "fff00000000"),  # told too late
            ("ffffsfsfss", [a] * 4 + [b] * 6, "ffffssssss"),  # the samples of another picture do not count
            ("ffssssffff", [a] * 2 + [b] * 4 + [a] * 4, "ffssssffff"),
            # a slow fade from one to the other
            (
                "fffff00000",
                [np.full((180, 320), v, np.uint8) for v in (0, 0, 0, 18, 36, 54, 72, 90, 90, 90)],
                "fffff00000",
            ),
            # it gets lighter little by little: every sample is like the one before
            ("fffffsssss", [np.full((180, 320), 7 * i, np.uint8) for i in range(10)], "f" * 10),
        ):
            with self.subTest(labels=labels):
                self.assertEqual(self.held(labels, pictures), held)

    def test_LAY_10_the_streamer_leaves_for_long(self):
        for labels, held in (
            ("f" * 20 + "s" * 20, "f" * 20 + "s" * 20),
            ("f" * 20 + "s" * 19, "f" * 39),
            ("s" * 19 + "f" * 20, "f" * 39),
            ("f" * 24 + "s" * 6 + "f" * 24 + "s" * 30, "f" * 54 + "s" * 30),
            ("sssf" * 6 + "f" * 24, "s" * 23 + "f" * 25),  # the first part is long, with misses in it
            ("sfffff" * 5, "f" * 30),  # no part is long: all of them have a vote
            # the short parts do not outvote the long one they join
            ("s" * 18 + "f" * 30 + "s" * 18, "f" * 66),
            ("f" * 24 + "s" * 18 + "f" * 4 + "s" * 18, "f" * 64),
            ("s" * 18 + "f" * 4 + "s" * 18 + "f" * 24, "f" * 64),
            ("s" * 18 + "f" * 20 + "s" * 18, "f" * 56),
            ("s" * 18 + "f" * 19 + "s" * 18, "s" * 55),  # 9.5 s is not long
            ("s" * 18 + "ffffs" * 3 + "ffff", "s" * 37),  # in a vote the misses count too
            # two long parts of different kinds, short ones around them
            ("f" * 24 + "s" * 18 + "0" * 24 + "s" * 18, "f" * 42 + "0" * 42),
            # the detector flickers next to a long part: it does not outvote it
            ("f" * 20 + "ss0" * 11, "f" * 53),
            ("f" * 20 + "ssf" * 21, "f" * 83),
            ("ss0" * 11 + "f" * 20, "s" * 33 + "f" * 20),
            ("f" * 10 + "s" + "f" * 10 + "ss0" * 20, "f" * 81),  # the same with a miss in the long part
            ("f" * 10 + "s0s" + "f" * 10 + "ss0" * 20, "s" * 83),  # 1.5 s of misses do break it
            ("f" * 10 + "ssf" * 21, "s" * 73),  # 5 s is not long: a vote
            ("ffs" * 10, "f" * 30),  # nothing but misses: the kind of a long part is its most frequent one
        ):
            with self.subTest(labels=labels):
                self.assertEqual(self.held(labels, [np.zeros((180, 320), np.uint8)] * len(labels)), held)
        # the picture before them does not shift the parts
        pictures = [np.zeros((180, 320), np.uint8)] * 5 + [np.full((180, 320), 90, np.uint8)] * 40
        self.assertEqual(self.held("0" * 5 + "f" * 20 + "s" * 20, pictures), "0" * 5 + "f" * 20 + "s" * 20)

    def test_LAY_10_a_long_part_keeps_its_kind_whatever_is_around(self):
        chance = random.Random(10)
        for number in range(500):
            labels, long = "", []
            for _ in range(chance.randint(2, 5)):
                kind, other = chance.sample("fs0", 2)
                what = chance.choice(("long", "long", "short", "flicker"))
                if what == "long":
                    part = kind * chance.randint(3, 25) + other * chance.randint(0, 2) + kind * chance.randint(17, 25)
                    long.append((len(labels), part, kind))
                elif what == "short":
                    part = kind * chance.randint(1, 19)
                else:
                    part = (kind * 2 + other) * chance.randint(2, 25)
                labels += part
            with mock.patch.object(layout, "another", return_value=False):
                held = self.held(labels, [np.zeros((1, 1), np.uint8)] * len(labels))
            for start, part, kind in long:
                self.assertEqual(held[start : start + len(part)], kind * len(part), f"{number}: {labels}")

    def test_LAY_10_how_much_of_the_picture_changes(self):
        def changed(top, left, height, width, by=8):
            picture = np.zeros((180, 320), np.uint8)
            picture[top : top + height, left : left + width] = by
            return [np.zeros((180, 320), np.uint8)] * 4 + [picture] * 5

        # The second window is 100x50 points of the small picture.
        windows = [CAMERA, [1200, 600, 600, 300]]
        for name, pictures, labels, is_new in (
            ("three tenths stay", changed(0, 0, 126, 320), "ffffsssss", False),
            ("less than three tenths", changed(0, 0, 127, 320), "ffffsssss", True),
            ("too little in every point", changed(0, 0, 180, 320, 7), "ffffsssss", False),
            ("three tenths of the window stay", changed(100, 200, 35, 100), "ssss11111", False),
            ("less than that", changed(100, 200, 36, 100), "ssss11111", True),
            ("the window goes away", changed(100, 200, 36, 100), "1111sssss", True),
            ("something else in its place", changed(100, 200, 50, 100), "ffffsssss", False),
            ("in the other window", changed(100, 200, 50, 100), "ssss00000", False),
        ):
            with self.subTest(name):
                self.assertEqual(self.held(labels, pictures, windows), labels if is_new else labels[-1] * 9)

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

    def test_LAY_7_channels_without_a_camera_window(self):
        # A big face that is lost from 0.9 to 2.4 s (LAY-10), then a screen with a small face on it.
        small = "color=c=0x909090:s=1920x1080:r=30,drawbox=1700:120:90:90:red:fill"
        self.draw((face("if(between(t,0.9,2.4),-300,1000)"), 7), (small, 4))
        words = [{"start": 3, "end": 6.2, "text": "Фраза."}]
        on_face, on_screen = [900, 200, 400, 400], [1600, 100, 300, 200]
        given = {
            "zoom": True,
            "words": words,
            "banners": {"face": [[0, 900, 200, 100]], "screen": [on_face, on_screen]},
        }

        sheet = self.step(0, 11, [], **given)
        first, second = sheet["scenes"]
        self.assertEqual((first["kind"], first["crop"]["x"]), ("face", 816))
        self.assertEqual(set(second), {"start", "end", "kind"})
        self.assertEqual(second["kind"], "screen")
        self.assertAlmostEqual(second["start"], 7, delta=1.01 / FPS)
        self.assertEqual([(z["start"], z["end"]) for z in sheet["zooms"]], [(3, 6.2)])
        self.assertIn(layout.named([0, 900, 200, 100]), [b["place"] for b in sheet["blurs"]])

        # No camera at all: the same faces are somebody else's, they change nothing.
        with mock.patch.object(layout, "detector", side_effect=AssertionError):
            sheet = self.step(0, 11, [], faces=False, **given)
        self.assertEqual(sheet["scenes"], [{"start": 0, "end": 11, "kind": "screen"}])
        self.assertEqual(sheet["zooms"], [])
        found = [(b["place"], b["start"], b["end"]) for b in sheet["blurs"]]
        self.assertEqual(found, [(layout.named(place), 0, 11) for place in (on_face, on_screen)])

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

    def blurs(self, scenes, banners, width=1920, height=1080, faces=(), cameras=(CAMERA,)):
        """{place: [(start, end)]} of scenes (start, end, label); faces: [(first second, last one, face)]."""
        job = {"width": width, "height": height, "banners": banners, "cameras": cameras}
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
        a, b, c = (0, 500, 40, 40), (100, 500, 40, 40), (200, 500, 40, 40)  # none on the camera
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

    # Two places of banners and faces on them.
    TOP, LOW = (1500, 0, 400, 200), (1600, 900, 300, 100)
    STREAMER, LOGO = (1700, 150, 90, 90), (1700, 850, 90, 90)

    def test_BAN_6_the_place_with_the_streamer_is_open_all_the_scene(self):
        places, scene = {"screen": [self.TOP, self.LOW]}, [(10, 70, "screen")]
        # all the time; only later; a hand on the face: 3 samples of 19 are seen, the blur does not come back
        rest = [(10, 42, self.STREAMER), (45, 45.5, self.STREAMER), (47, 48, self.STREAMER), (51.5, 70, self.STREAMER)]
        for faces in ([(10, 70, self.STREAMER)], [(40, 70, self.STREAMER)], rest):
            self.assertEqual(self.blurs(scene, places, faces=faces), {self.LOW: [(10, 70)]})
            # a layout the profile does not know leaves a trace
            self.assertEqual(self.said.getvalue().count("BAN-6"), 1)

    def test_BAN_6_how_many_samples_and_how_large_a_face(self):
        places = {"screen": [self.TOP]}
        long, short = [(10, 40, "screen")], [(10, 11.5, "screen")]
        small, beside = (1700, 150, 67, 67), (1700, 200, 90, 90)
        for scene, face, seconds, is_open in (
            (long, self.STREAMER, 2, True),
            (long, self.STREAMER, 1.5, False),
            (short, self.STREAMER, 1.5, True),  # a scene of three samples, the shortest one
            (short, self.STREAMER, 1, False),
            (long, (1700, 150, 68, 68), 30, True),
            (long, small, 30, False),  # an avatar
            (long, beside, 30, False),
        ):
            with self.subTest(scene=scene, face=face, seconds=seconds):
                found = self.blurs(scene, places, faces=[(10, 10 + seconds, face)])
                self.assertEqual(found, {} if is_open else {self.TOP: [scene[0][:2]]})
                self.assertEqual(self.said.getvalue().count("BAN-6"), is_open)

    def test_BAN_6_the_drawing_of_a_banner_is_not_the_streamer(self):
        # 114 samples and 71, wherever the place is in the list
        faces = [(10, 67, self.STREAMER), (10, 45.5, self.LOGO)]
        for places in ([self.TOP, self.LOW], [self.LOW, self.TOP]):
            found = self.blurs([(10, 70, "screen")], {"screen": places}, faces=faces)
            self.assertEqual(found, {self.LOW: [(10, 70)]})

    def test_BAN_6_every_scene_is_counted_by_itself(self):
        places = {"face": [self.TOP], "screen": [self.TOP, self.LOW], "screen_cam0": [self.LOW]}
        scenes = [(10, 20, "face"), (20, 30, "screen"), (30, 40, "face")]
        # the margins of the neighbours do not reach the face, and the open scene gives none of its own
        found = self.blurs(scenes, places, faces=[(20, 30, self.STREAMER)])
        self.assertEqual(found, {self.TOP: [(10, 20), (30, 40)], self.LOW: [(18.9, 31.1)]})
        scenes = [(10, 20, "screen_cam0"), (20, 30, "screen")]
        self.assertEqual(self.blurs(scenes, places, faces=[(20, 30, self.STREAMER)]), {self.LOW: [(10, 30)]})
        # three samples before the change and three after it are not six
        whole = {self.LOW: [(10, 30)], self.TOP: [(18.9, 30)]}
        self.assertEqual(self.blurs(scenes, places, faces=[(18.5, 21.5, self.STREAMER)]), whole)
        # a face on a place of the next scene only: the margin before the change stays, nothing is removed or logged
        self.assertEqual(self.blurs(scenes, places, faces=[(10, 20, self.STREAMER)]), whole)
        self.assertEqual(self.said.getvalue(), "")
        found = self.blurs(
            [(10, 20, "face"), (20, 30, "screen")], {"screen": [self.TOP]}, faces=[(10, 20, self.STREAMER)]
        )
        self.assertEqual((found, self.said.getvalue()), ({self.TOP: [(18.9, 30)]}, ""))

    def test_BAN_6_the_margin_of_a_neighbour_is_not_on_the_marked_camera(self):
        on, part, by = (0, 0, 300, 200), (400, 300, 300, 200), (446, 0, 200, 100)  # by: only touches the window
        others = {"screen": [on, part, by]}
        before, after = (10, 20, "screen"), (30, 40, "screen")
        camera = (20, 30, "screen_cam0")
        self.assertEqual(
            self.blurs([before, camera, after], others),
            {on: [(10, 20), (30, 40)], part: [(10, 20), (30, 40)], by: [(10, 21.1), (28.9, 40)]},
        )
        self.assertEqual(self.said.getvalue(), "")
        # two changes in a row, and nothing but the scene with the camera is open
        short = [(10, 20, "screen"), (20, 20.8, "screen_cam0"), (20.8, 30, "face")]
        self.assertEqual(self.blurs(short, {"screen": [on]}), {on: [(10, 20)]})
        back = [(10, 20, "face"), (20, 20.8, "screen_cam0"), (20.8, 30, "screen")]
        self.assertEqual(self.blurs(back, {"screen": [on]}), {on: [(20.8, 30)]})
        # the user marked a banner over the camera of this scene: it is blurred there, and its margin is as before
        self.assertEqual(self.blurs([before, camera], {**others, "screen_cam0": [on]})[on], [(10, 30)])
        self.assertEqual(self.blurs([before, camera], {"screen_cam0": [on]}), {on: [(18.9, 30)]})
        # no marked camera in the scene: the margin is as before
        for label in ("face", "screen"):
            self.assertEqual(self.blurs([(10, 20, label), (20, 30, "x")], {"x": [on]}), {on: [(18.9, 30)]})

    def test_BAN_6_the_same_camera_in_both_scenes(self):
        place, scenes = (0, 0, 300, 200), [(10, 20, "screen_cam0"), (20, 30, "screen_cam1")]
        found = self.blurs(scenes, {"screen_cam1": [place]}, cameras=[CAMERA, CAMERA])
        self.assertEqual(found, {place: [(20, 30)]})

    def test_BAN_6_only_the_window_of_the_scene_counts(self):
        first, second = (0, 0, 300, 200), (1500, 0, 300, 200)  # each on its own window
        cameras, others = [CAMERA, [1470, 20, 430, 320]], {"screen": [first, second]}
        for label, clean, other in (("screen_cam0", first, second), ("screen_cam1", second, first)):
            found = self.blurs([(10, 20, "screen"), (20, 30, label)], others, cameras=cameras)
            self.assertEqual(found, {clean: [(10, 20)], other: [(10, 21.1)]})

    def test_BAN_6_a_place_beside_a_window_with_an_odd_edge(self):
        scenes, beside, over = [(10, 20, "screen"), (20, 30, "screen_cam0")], (0, 313, 447, 100), (0, 312, 447, 100)
        for place, end in ((beside, 21.1), (over, 20)):
            found = self.blurs(scenes, {"screen": [place]}, cameras=[[0, 0, 447, 313]])
            self.assertEqual(list(found.values()), [[(10, end)]])

    def test_BAN_6_the_face_on_a_place_of_the_scene_and_a_margin_on_its_window(self):
        own, other = (0, 200, 300, 150), (0, 0, 300, 100)
        scenes = [(10, 20, "screen"), (20, 30, "screen_cam0")]
        found = self.blurs(scenes, {"screen": [other], "screen_cam0": [own]}, faces=[(20, 30, (100, 180, 90, 90))])
        self.assertEqual(found, {other: [(10, 20)]})
        self.assertEqual(self.said.getvalue().count("BAN-6"), 1)

    def test_BAN_6_with_a_window_only_the_face_in_it_counts(self):
        under = (300, 200, 300, 150)  # the lower right corner of the window is on it
        places, scene = {"screen_cam0": [self.TOP, under]}, [(10, 40, "screen_cam0")]
        self.assertEqual(self.blurs(scene, places, faces=[(10, 40, self.STREAMER)])[self.TOP], [(10, 40)])
        self.assertEqual(self.said.getvalue(), "")
        for wide in (100, 200):  # the camera may be larger than the marked window
            faces = [(10, 40, self.STREAMER), (10, 30, (300, 150, wide, wide))]
            self.assertEqual(self.blurs(scene, places, faces=faces), {self.TOP: [(10, 40)]})

    def test_BAN_6_a_small_face_beside_the_big_one(self):
        places, scene = {"face": [self.TOP], "screen": [self.TOP]}, (10, 40)
        big = (600, 300, 300, 300)
        for kind, seconds, is_open in (("face", 10, True), ("face", 10.5, False), ("screen", 30, True)):
            with self.subTest(kind=kind, seconds=seconds):
                faces = [(10, 15, self.STREAMER), (10, 10 + seconds, big)]
                found = self.blurs([(*scene, kind)], places, faces=faces)
                self.assertEqual(found, {} if is_open else {self.TOP: [scene]})
        # the big face itself on the place
        self.assertEqual(self.blurs([(*scene, "face")], places, faces=[(10, 40, (1500, 100, 300, 300))]), {})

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
