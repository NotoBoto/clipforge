import sys
import unittest
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from clipforge_worker import scene as sc

W, H = 1920, 1080
BOXES = [(0, 0, 447, 312), (23, 251, 420, 319)]
SMALL, BIG = (140, 120, 90, 90), (1100, 330, 300, 300)
THING = (1200, 640, 125, 125)  # a small "face" outside the windows: an emoji, a photo


class SceneTest(unittest.TestCase):
    """The self-check of stage01/check09_frame/scene.py, without what a channel with marked windows does not use."""

    def test_LAY_1_the_thresholds_are_those_of_the_source(self):
        self.assertIsNone(sc.big_face([(0, 0, 153, 153)], W))
        self.assertEqual(sc.big_face([(0, 0, 154, 154), BIG], W), BIG)
        self.assertEqual(sc.face_in([(10, 10, 153, 153)], BOXES[0], W), (10, 10, 153, 153))
        for face in [(10, 10, 154, 154), (10, 10, 67, 67), (403, 10, 90, 90)]:  # too big, too small, centre outside
            self.assertIsNone(sc.face_in([face], BOXES[0], W))

    def test_LAY_2_the_border_of_the_window(self):
        gray = np.zeros((H, W), np.uint8)
        gray[251:570, 23:443] = 60
        seen = [sc.edges_seen(gray, box) for box in BOXES]
        self.assertEqual(seen[1], 1)
        self.assertLess(seen[0], 0.5)
        self.assertEqual(sc.edges_seen(np.zeros((H, W), np.uint8), BOXES[0]), 0)
        self.assertEqual(sc.edges_seen(gray, (0, 0, W, H)), 0)  # a place as large as the frame has no border
        self.assertEqual(sc.label_at([], seen, BOXES, W), "screen_cam1")  # the window is there, the face is covered

    def test_LAY_2_a_side_is_marked_past_the_border(self):
        window = (600, 400, 400, 300)
        gray = np.zeros((H, W), np.uint8)
        gray[400:700, 600:1000] = 60
        for off in (0, 10, 14, 15):
            for side, mine in {
                "left": (600 - off, 400, 400 + off, 300),
                "right": (600, 400, 400 + off, 300),
                "top": (600, 400 - off, 400, 300 + off),
                "bottom": (600, 400, 400, 300 + off),
                "inside": (600 + off, 400, 400 - off, 300),
            }.items():
                with self.subTest(off=off, side=side):
                    seen = sc.edges_seen(gray, mine)
                    self.assertEqual(seen > 0.9, off <= 14)
                    self.assertEqual(
                        sc.label_at([SMALL, BIG], [seen], [mine], W), "screen_cam0" if off <= 14 else "face"
                    )
        # In a video 1280 wide the same distance has fewer points.
        small = gray[::2, ::2][:, :1280]
        small = np.pad(small, ((0, 720 - len(small)), (0, 1280 - small.shape[1])))
        self.assertGreater(sc.edges_seen(small, (300, 191, 200, 159)), 0.9)
        self.assertEqual(sc.edges_seen(small, (300, 190, 200, 160)), 0)
        # Of two marks of almost the same place the nearer one is taken, whichever is the first.
        other = (600, 390, 400, 310)
        for boxes, label in (([window, other], "screen_cam0"), ([other, window], "screen_cam1")):
            self.assertEqual(sc.label_at([], [sc.edges_seen(gray, b) for b in boxes], boxes, W), label)

    def test_LAY_2_one_side_of_the_window_is_faint(self):
        def seen(box, *shares):
            """A white window over a picture that hides a part of its sides: left, right, top, bottom."""
            x, y, w, h = box
            gray = np.zeros((H, W), np.uint8)
            gray[y : y + h, x : x + w] = 60
            left, right, top, bottom = (
                round((1 - share) * size) for share, size in zip(shares, (h, h, w, w), strict=True)
            )
            gray[y : y + left, max(x - 20, 0) : x] = gray[y : y + right, x + w : x + w + 20] = 60
            gray[max(y - 20, 0) : y, x : x + top] = gray[y + h : y + h + 20, x : x + bottom] = 60
            return sc.edges_seen(gray, box)

        window, edge, corner = (600, 400, 400, 300), (0, 400, 400, 300), (0, 0, 400, 300)
        self.assertEqual(sc.label_at([], [seen(window, 1, 1, 1, 0.4)], [window], W), "screen_cam0")
        self.assertEqual(sc.label_at([BIG], [seen(window, 1, 1, 1, 0.4)], [window], W), "screen_cam0")
        self.assertEqual(
            sc.label_at([BIG], [seen(window, 1, 1, 1, 0.1)], [window], W), "face"
        )  # no border there at all
        self.assertEqual(sc.label_at([BIG], [seen(window, 1, 1, 0.4, 0.4)], [window], W), "face")
        # 64 and 63 points of the 320 that are looked at: the limit is 0.2.
        self.assertEqual(sc.label_at([BIG], [seen(window, 1, 1, 1, 0.26)], [window], W), "screen_cam0")
        self.assertEqual(sc.label_at([BIG], [seen(window, 1, 1, 1, 0.2575)], [window], W), "face")
        # At an edge of the frame it has three sides, and one of them may be faint too.
        self.assertEqual(sc.label_at([BIG], [seen(edge, 1, 1, 1, 0.4)], [edge], W), "screen_cam0")
        self.assertEqual(seen((5, 400, 400, 300), 1, 1, 1, 1), 1)  # closer to the edge than the search goes
        # In a corner of the frame the window has two sides: both are needed.
        self.assertEqual(sc.label_at([BIG], [seen(corner, 1, 1, 1, 0.4)], [corner], W), "face")

    def test_LAY_2_the_label_of_a_frame(self):
        for faces, seen, label in [
            ([SMALL], [0, 0], "screen_cam0"),  # a dark border, but the face is in its place
            ([SMALL, BIG], [0.1, 0], "face"),  # a toy on the shelf behind the streamer
            ([SMALL, BIG], [0.3, 0], "screen_cam0"),
            ([THING], [0, 0], "screen"),
            ([THING, BIG], [0, 0], "face"),
            ([THING, BIG], [0.9, 0], "screen_cam0"),  # a photo on the screen is not the camera
            ([], [0, 0], "screen"),
        ]:
            with self.subTest(label=label, seen=seen):
                self.assertEqual(sc.label_at(faces, seen, BOXES, W), label)

    def test_LAY_2_a_short_scene_joins_its_neighbour(self):
        self.assertEqual(sc.scenes(["face"] * 10, 0.5), [[0, 5.0, "face"]])
        found = sc.scenes(["face"] * 6 + ["screen"] + ["face"] * 4 + ["screen_cam0"] * 8, 0.5)
        self.assertEqual(found, [[0, 5.5, "face"], [5.5, 9.5, "screen_cam0"]])
        self.assertEqual(sc.scenes(["screen"] + ["face"] * 9, 0.5), [[0, 5.0, "face"]])
        self.assertEqual(sc.scenes(["face"] * 4 + ["screen"] * 2 + ["face"] * 4, 0.5), [[0, 5.0, "face"]])  # 1.0 s
        self.assertEqual(len(sc.scenes(["face"] * 4 + ["screen"] * 3 + ["face"] * 4, 0.5)), 3)  # 1.5 s
        self.assertEqual(sc.scenes(["face", "screen"], 0.5), [[0, 1.0, "screen"]])

    def test_LAY_3_crops(self):
        self.assertEqual(sc.crop_face(BIG, W, H), (946, 0, 606, 1080))
        self.assertEqual(sc.crop_face((1800, 300, 100, 100), W, H)[0], 1312)  # not out of the frame
        self.assertEqual(
            sc.fit((0, 0, 460, 390), sc.centre((180, 130, 90, 90)), sc.OUT_W / sc.TOP_H), (0, 10, 460, 326)
        )

    def test_LAY_6_the_screen_is_cut_where_it_moves(self):
        energy = np.zeros(W)
        energy[700:1200] = 5
        x, y, w, h = sc.crop_screen(energy, W, H)
        self.assertEqual((y, w, h), (0, 1012, 1080))
        self.assertTrue(188 <= x <= 700)
        self.assertEqual(sc.crop_screen(np.ones(W), W, H)[0], (W - 1012) // 2)


class FollowTest(unittest.TestCase):
    """LAY-9 on places alone; the same on a drawn video is in test_layout.py."""

    def follow(self, places):
        """places: the centre of the face every half a second, None - not seen."""
        return sc.follow([(0.25 + i / 2, x) for i, x in enumerate(places) if x is not None], 0, 606, W)

    def test_LAY_9_stands_until_the_face_is_15_percent_away(self):
        self.assertEqual(self.follow([960] * 5 + [1050] * 5), [(0, 657)])  # 90 of 90.9
        self.assertEqual(self.follow([960] * 5 + [1052] * 5), [(0, 657), (2.75, 657), (3.75, 749)])

    def test_LAY_9_one_false_or_lost_face_moves_nothing(self):
        for odd in (1700, None):
            for at in range(10):
                with self.subTest(odd=odd, at=at):
                    self.assertEqual(self.follow([960] * at + [odd] + [960] * (9 - at)), [(0, 657)])

    def test_LAY_9_a_face_that_comes_back_moves_nothing(self):
        # Two samples in a row away, by a false face or a lean; back almost to the place, never exactly.
        for at in range(2, 7):
            with self.subTest(at=at):
                path = self.follow([960] * at + [1300, 1300] + [975] * (8 - at))
                self.assertEqual(path, [(0, 657)])
        # Three samples are a move, and then a move back.
        self.assertEqual(
            self.follow([960] * 4 + [1300] * 4 + [975] * 5),
            [(0, 657), (2.25, 657), (3.25, 997), (4.25, 997), (5.25, 672)],
        )

    def test_LAY_9_of_two_alike_faces_one_is_followed(self):
        faces = [[(800 + 5 * i, 300, 300, 300), (1500, 300, 300 + 40 * (-1) ** i, 300)] for i in range(10)]
        self.assertEqual([f[0] for f in sc.one_face(faces, 900, W)], [800 + 5 * i for i in range(10)])
        self.assertEqual([f[0] for f in sc.one_face(faces, 1600, W)], [1500] * 10)
        # A much smaller one beside it is not the streamer, and no face is no face.
        self.assertEqual(sc.one_face([[(1000, 0, 160, 160), BIG], [], [BIG]], 1080, W), [BIG, None, BIG])

    def test_LAY_9_a_lost_face_is_not_changed_for_another(self):
        his, other = (447, 300, 300, 300), (1500, 300, 250, 250)
        for lost in (1, 2, 3):
            for at in range(21 - lost):
                with self.subTest(lost=lost, at=at):
                    faces = [[other] if at <= i < at + lost else [his, other] for i in range(20)]
                    expected = [None if at <= i < at + lost else his for i in range(20)]
                    self.assertEqual(sc.one_face(faces, 597, W), expected)
        # The other one sits close: a width and a half away is already another place.
        close = (897, 300, 300, 300)
        self.assertEqual(sc.one_face([[his, close], [close], [his, close]], 597, W), [his, None, his])
        # Lost twice, and a sample with nobody in between: never four in a row.
        faces = [[his, other], [other], [other], [], [other], [his, other], [other], [other], [his]]
        self.assertEqual([i for i, f in enumerate(sc.one_face(faces, 597, W)) if f], [0, 5, 8])

    def test_LAY_9_a_far_move_is_followed_from_its_first_sample(self):
        faces = [(x, 300, 300, 300) for x in (100, 100, 700, 1200, 1500, 1500)]
        self.assertEqual(sc.one_face([[f] for f in faces], 250, W), faces)
        # The one who moved, not the one who stands on the other side.
        other = (0, 300, 250, 250)
        faces = [(x, 300, 300, 300) for x in (600, 1050, 1300, 1400, 1400)]
        self.assertEqual(sc.one_face([[f, other] for f in faces], 750, W), faces)
        # Too few samples to tell.
        self.assertEqual(sc.one_face([[BIG]] * 3, 200, W), [None] * 3)

    def test_LAY_9_stands_while_there_is_no_face(self):
        path = self.follow([960] * 4 + [None] * 6 + [1400] * 6)
        self.assertEqual(path, [(0, 657), (5.25, 657), (6.25, 1097)])
        self.assertEqual(self.follow([None] * 6 + [1400] * 3), [(0, 1097)])

    def test_LAY_9_goes_to_where_the_face_will_be(self):
        path = self.follow([960] * 4 + [1100, 1300, 1500] + [1500] * 4)
        self.assertEqual(path, [(0, 657), (2.25, 657), (3.25, 1197)])

    def test_LAY_9_stays_in_the_frame(self):
        self.assertEqual(self.follow([100] * 4 + [1900] * 6), [(0, 0), (2.25, 0), (3.25, 1314)])
        self.assertEqual(self.follow([100] * 4 + [250] * 4), [(0, 0)])

    def test_LAY_9_few_samples(self):
        self.assertEqual(self.follow([960]), [(0, 657)])
        self.assertEqual(self.follow([960, 962]), [(0, 658)])


if __name__ == "__main__":
    unittest.main()
