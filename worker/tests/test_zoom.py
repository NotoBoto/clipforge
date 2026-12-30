import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from clipforge_worker import zoom

CROP = {"x": 600, "y": 0, "width": 606, "height": 1080}
FACE = (823, 400, 160, 200)  # the middle of the crop: 903


def said(*pieces):
    """Phrases (start, end) of two words each."""
    return [
        word
        for a, b in pieces
        for word in (
            {"start": a, "end": (a + b) / 2, "text": "раз"},
            {"start": (a + b) / 2, "end": b, "text": "два."},
        )
    ]


def scene(start, end, *moves):
    """A face scene; moves: (time, x) of the path after its start."""
    path = [{"time": start, "x": 600}, *({"time": t, "x": x} for t, x in moves)]
    return {"kind": "face", "start": start, "end": end, "crop": CROP, "path": path}


def found(words, scenes=None, faces=None, follows=True):
    """(start, end) of the zooms of a clip from 100 to 160 s; faces: time -> box or None."""
    sheet = {"start": 100, "end": 160, "words": words, "style": {"face_tracking": follows}}
    sheet["scenes"] = scenes or [scene(100, 160)]
    seen = [(100.25 + i / 2, (faces or (lambda _: FACE))(100.25 + i / 2)) for i in range(120)]
    return [(z["start"], z["end"]) for z in zoom.zooms(sheet, seen)]


class ZoomTest(unittest.TestCase):
    def test_ZOOM_1_a_phrase_ends_with_its_mark_or_at_a_pause(self):
        words = [
            {"start": s, "end": e, "text": t}
            for s, e, t in [(0, 1, "а"), (1, 2, "б. "), (2, 4, "в"), (4.6, 5, "г"), (5.8, 6, "д!"), (6, 7, "е")]
        ]
        self.assertEqual(zoom.phrases(words), [(0, 2), (2, 5), (5.8, 6), (6, 7)])

    def test_ZOOM_1_from_three_to_eight_seconds_the_longest_that_fits(self):
        self.assertEqual(found(said((110, 112.9))), [])
        self.assertEqual(found(said((110, 113))), [(110, 113)])
        self.assertEqual(found(said((110, 118))), [(110, 118)])
        self.assertEqual(found(said((110, 118.1))), [])
        self.assertEqual(found(said((110, 112), (112, 114), (114, 117.5), (117.5, 119))), [(110, 117.5)])

    def test_ZOOM_2_not_in_the_first_second(self):
        self.assertEqual(found(said((100.9, 104.5))), [])
        self.assertEqual(found(said((101, 104.5))), [(101, 104.5)])

    def test_ZOOM_2_six_seconds_after_the_last_one_is_back(self):
        self.assertEqual(found(said((110, 114), (120.5, 124))), [(110, 114)])
        self.assertEqual(found(said((110, 114), (120.6, 124))), [(110, 114), (120.6, 124)])

    def test_ZOOM_3_only_a_large_face(self):
        screen = {"kind": "screen", "start": 100, "end": 160}
        window = {**screen, "kind": "screen_cam", "cam_crop": CROP, "screen_crop": CROP}
        words = said((110, 114))
        for other in (screen, window):
            self.assertEqual(found(words, [other]), [])
        # the way back is inside the scene too
        for end, zooms in ((114.5, []), (114.6, [(110, 114)])):
            self.assertEqual(found(words, [scene(100, end), {**screen, "start": end}]), zooms)

    def test_ZOOM_3_only_while_the_crop_stands(self):
        words = said((110, 114))
        for start, zooms in ((114.5, []), (114.6, [(110, 114)]), (109, [(110, 114)]), (109.5, [])):
            moving = [scene(100, 160, (start, 600), (start + 1, 640))]
            with self.subTest(start=start):
                self.assertEqual(found(words, moving), zooms)
        # the style does not follow the face: the crop stands all the time
        moving = [scene(100, 160, (112, 600), (113, 640))]
        self.assertEqual(found(words, moving), [])
        self.assertEqual(found(words, moving, follows=False), [(110, 114)])

    def test_ZOOM_3_ZOOM_4_the_face_is_measured_from_where_the_crop_went(self):
        words, moved = said((110, 114)), [scene(100, 160, (102, 600), (103, 1000))]
        there = (FACE[0] + 400, *FACE[1:])
        self.assertEqual(found(words, moved, lambda _: there), [(110, 114)])
        self.assertEqual(found(words, moved), [])  # it would fit only where the crop stood at first
        sheet = {"start": 100, "end": 160, "words": words, "scenes": moved, "style": {"face_tracking": True}}
        (one,) = zoom.zooms(sheet, [(t, there) for t in range(109, 116)])
        self.assertEqual(one["x"], round(303 * 1080 / 606, 1))

    def test_ZOOM_4_the_head_with_its_margin_is_never_cut(self):
        words = said((110, 114))
        # the zoomed crop shows 541 of 606 pixels around the face; the head takes 0.15 of its width more at each side
        for box, zooms in [
            ((823, 200, 160, 200), [(110, 114)]),
            ((600, 400, 160, 200), []),  # at the edge of the crop
            ((1040, 400, 160, 200), []),
            # the box itself fits in all of these, with its margin only in every second one
            ((632, 400, 160, 200), []),
            ((640, 400, 160, 200), [(110, 114)]),
            ((1014, 400, 160, 200), []),
            ((1006, 400, 160, 200), [(110, 114)]),
            ((823, 80, 160, 200), []),
            ((823, 105, 160, 200), [(110, 114)]),
            ((823, 865, 160, 200), []),
            ((823, 850, 160, 200), [(110, 114)]),
        ]:
            with self.subTest(box=box):
                self.assertEqual(found(words, faces=lambda _, box=box: box), zooms)
        # one sample is enough, also half a second before and after
        for time in (109.75, 112.25, 114.75):
            with self.subTest(time=time):
                self.assertEqual(
                    found(words, faces=lambda t, time=time: (600, 400, 160, 200) if t == time else FACE), []
                )

    def test_ZOOM_4_the_face_is_seen(self):
        words = said((110, 117))  # with half a second around: 17 samples from 109.75 to 117.75
        for lost, zooms in [
            ((112.25, 112.75), [(110, 117)]),
            ((112.25, 112.75, 113.25), []),  # three in a row
            ((109.75,), []),
            ((117.75,), []),
            ((111.25, 113.25, 115.25), [(110, 117)]),
            ((111.25, 112.75, 114.25, 115.75), []),  # 13 of 17 are less than 0.8
        ]:
            with self.subTest(lost=lost):
                self.assertEqual(found(words, faces=lambda t, lost=lost: None if t in lost else FACE), zooms)
        self.assertEqual(found(words, faces=lambda _: None), [])

    def test_ZOOM_5_the_chin_stays_in_its_place(self):
        sheet = {"start": 100, "end": 160, "words": said((110, 114)), "scenes": [scene(100, 160)]}
        (one,) = zoom.zooms({**sheet, "style": {"face_tracking": True}}, [(t, FACE) for t in range(109, 116)])
        k = 1080 / 606
        self.assertEqual((one["x"], one["y"]), (round(303 * k, 1), round(600 * k, 1)))
        self.assertEqual((one["back"], one["scale"]), (114.6, 1.12))


if __name__ == "__main__":
    unittest.main()
