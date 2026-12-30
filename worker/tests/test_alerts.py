import base64
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import cv2
import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from clipforge_worker import alerts
from clipforge_worker.runner import main

AREA = [300, 8, 1320, 260]


def drawn(text: str, centre: int = 960, size=(1920, 1080), shade=(255, 255, 255)):
    """A frame with a line in capitals at the place of К1; the dash is drawn apart: that of the font is too long."""
    image = np.full((1080, 1920, 3), 60, np.uint8)
    parts, font = text.split(" - "), (cv2.FONT_HERSHEY_DUPLEX, 1.1)
    widths = [cv2.getTextSize(part, *font, 3)[0][0] for part in parts]
    x = centre - (sum(widths) + 32 * (len(parts) - 1)) // 2
    for n, (part, width) in enumerate(zip(parts, widths, strict=True)):
        if n:
            cv2.rectangle(image, (x - 21, 46), (x - 11, 50), shade, -1)
        cv2.putText(image, part, (x, 60), *font, shade, 3)
        x += width + 32
    return cv2.resize(image, size, interpolation=cv2.INTER_AREA)


def area(image):
    x, y, w, h = AREA
    return image[y : y + h, x : x + w]


def rouble_template():
    mask = alerts.white(drawn("RUB"))
    rows, columns = np.nonzero(mask)
    return mask[rows.min() - 4 : rows.max() + 5, columns.min() - 4 : columns.max() + 5]


class LineTest(unittest.TestCase):
    def shown(self, text: str, **place) -> bool:
        return alerts.is_shown(area(drawn(text, **place)), None, True)

    def test_DON_2_any_currency(self):
        for text in ("NAME - 250 RUB", "NAME - 5.00 USD", "NAME - 0,013576 BNB", "NAME-3000 - 6 EUR"):
            self.assertTrue(self.shown(text), text)

    def test_DON_2_what_is_not_a_donation(self):
        self.assertFalse(self.shown("NAME WROTE 250 RUB"))
        self.assertFalse(self.shown("NAME-SURNAME"))  # a hyphen, not a dash
        self.assertFalse(self.shown("NAME - 250 RUB", centre=750))
        self.assertFalse(self.shown("NAME - 250 RUB", shade=(150, 255, 255)))
        self.assertFalse(alerts.is_shown(np.full((260, 1320, 3), 255, np.uint8), rouble_template(), True))

    def test_DON_2_the_template_works_by_itself(self):
        image = area(drawn("NAME: 250 RUB"))  # no dash: only the template knows it
        self.assertTrue(alerts.is_shown(image, rouble_template(), False))
        self.assertTrue(alerts.is_shown(image, rouble_template(), True))
        self.assertFalse(alerts.is_shown(image, None, True))
        self.assertFalse(alerts.is_shown(area(drawn("NAME - 5 USD")), rouble_template(), False))

    def test_DON_2_the_score_is_rounded_as_in_stage_1(self):
        for score, shown in ((0.5996, True), (0.5994, False)):
            with mock.patch("cv2.matchTemplate", return_value=np.array([[score]], np.float32)):
                self.assertEqual(alerts.is_shown(area(drawn("")), rouble_template(), False), shown)


class AlertsTest(unittest.TestCase):
    """The whole step on a drawn video with the real ffmpeg."""

    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.folder = Path(folder.name)
        self.frames = self.folder / "кадры"
        self.frames.mkdir()
        self.job = {"video": str(self.folder / "video.mkv"), "ffmpeg": "ffmpeg", "area": AREA, "any_currency": True}
        self.job |= {"out": str(self.folder / "alerts.part.json"), "frames": str(self.frames)}

    def video(self, texts: list[str], size=(1920, 1080)) -> None:
        """One text for every 2 seconds, each begins with a key frame."""
        command = [
            "ffmpeg",
            "-v",
            "error",
            "-f",
            "rawvideo",
            "-pix_fmt",
            "bgr24",
            "-s",
            "{}x{}".format(*size),
            "-r",
            "0.5",
        ]
        command += ["-i", "-", "-r", "10", "-c:v", "libx264", "-preset", "ultrafast", "-g", "20", "-keyint_min", "20"]
        command += ["-sc_threshold", "0", "-pix_fmt", "yuv420p", self.job["video"]]
        frames = b"".join(drawn(text, size=size).tobytes() for text in texts)
        subprocess.run(command, input=frames, check=True)

    def step(self) -> tuple[int, list]:
        file = self.folder / "job.json"
        file.write_text(json.dumps(self.job), encoding="utf-8")
        code = main(["alerts", str(file)])
        return code, json.loads(Path(self.job["out"]).read_text("utf-8")) if code == 0 else []

    def test_DON_1_windows(self):
        one, two = "ONE - 250 RUB", "OTHER - 5 USD"
        for size in ((1920, 1080), (1280, 720)):  # CH-3
            self.video(["", one, one, one, "", two, two, "", "", two, two, two], size)
            self.assertEqual(
                self.step(),
                (
                    0,
                    [  # one empty frame between two windows; the last one is open at the end, where ffmpeg drops the last frame
                        {"start": 2, "end": 8, "frame": "000002.jpg"},
                        {"start": 10, "end": 14, "frame": "000010.jpg"},
                        {"start": 18, "end": 22, "frame": "000018.jpg"},
                    ],
                ),
                size,
            )
            Path(self.job["video"]).unlink()

    def test_DON_3_the_picture_is_the_last_but_one(self):
        texts = ["", "NNNN - 100 USD", "OOOO - 200 USD", "CCCC - 300 USD", ""]
        self.video(texts)
        self.step()
        picture = cv2.imdecode(np.frombuffer((self.frames / "000002.jpg").read_bytes(), np.uint8), cv2.IMREAD_COLOR)
        self.assertEqual(picture.shape, (260, 1320, 3))
        differences = [np.abs(picture.astype(int) - area(drawn(text))).mean() for text in texts[1:4]]
        self.assertEqual(int(np.argmin(differences)), 1)

    def test_DON_2_only_the_template(self):
        self.video(["ONE - 250 RUB", "", "OTHER - 5 USD", ""])
        self.job |= {"any_currency": False}
        self.job["template"] = base64.b64encode(cv2.imencode(".png", rouble_template())[1]).decode()
        self.assertEqual([w["start"] for w in self.step()[1]], [0])

    def test_DON_2_one_frame_is_enough_only_for_the_template(self):
        rouble, other = "ONE - 250 RUB", "OTHER - 5 USD"
        self.video([other, "", rouble, "", other, other, "", other, rouble, "", other, ""])
        self.job["template"] = base64.b64encode(cv2.imencode(".png", rouble_template())[1]).decode()
        windows = self.step()[1]
        self.assertEqual([(w["start"], w["end"]) for w in windows], [(4, 6), (8, 12), (14, 18)])
        self.assertEqual(sorted(f.name for f in self.frames.iterdir()), [w["frame"] for w in windows])

    def test_a_broken_video_is_a_failure(self):
        Path(self.job["video"]).write_bytes(b"not a video")
        self.assertEqual(self.step()[0], 1)
        self.assertFalse(Path(self.job["out"]).exists())

    def test_ffmpeg_stopped_halfway_is_a_failure(self):  # a part of a recording is not a whole one
        script, program = self.folder / "ffmpeg.py", self.folder / "ffmpeg.cmd"
        script.write_text(f"import sys; sys.stdout.buffer.write(bytes({3 * 1320 * 260 * 3})); sys.exit(1)", "utf-8")
        program.write_text(f'@"{sys.executable}" "{script}" %*\n', "utf-8")
        self.job["ffmpeg"] = str(program)
        self.assertEqual(self.step()[0], 1)


if __name__ == "__main__":
    unittest.main()
