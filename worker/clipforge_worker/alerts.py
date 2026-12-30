"""The step "alerts": when a donation is on the screen, and a picture of each one (DON-1, DON-2).

job: video; ffmpeg - the program; area - [x, y, width, height] of the donation in points of a 1920x1080 frame;
template - a PNG in base64 or absent: a piece every donation of the channel has ("RUB"), white on black;
any_currency - look for the line "name - sum currency" itself, too; out - the list of windows; frames - an existing folder.
"""

import base64
import json
import subprocess
from pathlib import Path

STEP = 2  # seconds between the frames looked at: recordings of Twitch have a key frame every 2 s
WHITE = 200  # the line is white: a pixel counts when its darkest channel is brighter
HIT = 0.6  # the score of the template from which a frame shows a donation
# The line is at the top of the area, the text of the viewer is below it.
STRIP_HEIGHT, STRIP_SIDE = 70 / 260, 84 / 1320
# shortcut: letters 20-30 points high, as on К1; another channel with letters of another size needs a field in the profile
LOW, HIGH = 20, 30
ALIGNED = 3  # points between the tops of letters of one line
LETTERS, AFTER_DASH = 4, 3  # letters and digits of one height: in the line, and of them after the dash
OFF_CENTRE = 60


def white(image):
    import numpy as np

    return (image.min(axis=2) > WHITE).astype(np.uint8) * 255


def has_line(mask) -> bool:
    """A line of letters of one height around the centre with " - " in it: "name - sum currency"."""
    import cv2
    import numpy as np

    pieces = cv2.connectedComponentsWithStats(mask, connectivity=8)[2][1:, :4]  # x, y, width, height
    _, y, w, h = pieces.T
    letters = pieces[(h >= LOW) & (h <= HIGH) & (w >= 4) & (w <= 45)]
    for top in np.unique(letters[:, 1]):
        line = letters[abs(letters[:, 1] - top) <= ALIGNED]
        starts, ends, size = line[:, 0], line[:, 0] + line[:, 2], np.median(line[:, 3])
        if len(line) < LETTERS or abs((starts.min() + ends.max()) / 2 - mask.shape[1] / 2) > OFF_CENTRE:
            continue
        flat = (w >= 0.25 * size) & (w <= 0.7 * size) & (h >= 0.08 * size) & (h <= 0.35 * size)
        for start, width in pieces[flat & (abs(y + h / 2 - top - size / 2) <= 0.25 * size)][:, [0, 2]]:
            before, after = ends[ends <= start], starts[starts >= start + width]
            gap = 0.15 * size  # a hyphen inside a name has no spaces around it
            if len(before) and len(after) >= AFTER_DASH and start - before.max() >= gap <= after.min() - start - width:
                return True
    return False


def is_shown(image, template, any_currency: bool) -> bool:
    import cv2
    import numpy as np

    height, width = image.shape[:2]
    side = round(width * STRIP_SIDE)
    mask = white(image[: round(height * STRIP_HEIGHT), side : width - side])
    if any_currency and has_line(mask):
        return True
    if template is None:
        return False
    # an even picture has no score
    score = np.nan_to_num(cv2.matchTemplate(mask, template, cv2.TM_CCOEFF_NORMED), posinf=0, neginf=0).max()
    return round(float(score), 3) >= HIT  # rounded as in stage 1: over a white page the score is 0.5996


def pictures(ffmpeg: str, video: str, area: list[int]):
    """The area of one key frame every STEP seconds, in points of a 1920x1080 frame whatever the size of the video."""
    import numpy as np

    x, y, w, h = area
    place = f"crop=iw*{w}/1920:ih*{h}/1080:iw*{x}/1920:ih*{y}/1080,scale={w}:{h}"
    command = [ffmpeg, "-nostdin", "-v", "error", "-skip_frame", "nokey", "-i", video, "-an"]
    command += ["-vf", f"fps=1/{STEP},{place}", "-f", "rawvideo", "-pix_fmt", "bgr24", "-"]
    with subprocess.Popen(command, stdout=subprocess.PIPE) as program:
        while len(data := program.stdout.read(w * h * 3)) == w * h * 3:
            yield np.frombuffer(data, np.uint8).reshape(h, w, 3)
    if program.returncode:
        raise RuntimeError("ffmpeg failed: a part of a recording is not the whole of it")


def run(job: dict, progress) -> None:
    import cv2
    import numpy as np

    template = None
    if job.get("template"):
        template = cv2.imdecode(np.frombuffer(base64.b64decode(job["template"]), np.uint8), cv2.IMREAD_GRAYSCALE)
    windows, shown = [], []  # shown: the last two pictures of the window that is open

    def close(end: int) -> None:
        if not shown:
            return
        # Only the line itself was seen, and on one frame: not a donation (DON-2). A window of the template stays.
        if len(shown) == 1 and not is_shown(shown[0], template, False):
            windows.pop()
            shown.clear()
            return
        name = f"{windows[-1]['start']:06}.jpg"
        # the last picture but one: the text is fully there by then
        Path(job["frames"], name).write_bytes(cv2.imencode(".jpg", shown[0], [cv2.IMWRITE_JPEG_QUALITY, 95])[1])
        windows[-1] |= {"end": end, "frame": name}
        shown.clear()

    count = 0
    for count, picture in enumerate(pictures(job["ffmpeg"], job["video"], job["area"]), 1):
        at = (count - 1) * STEP
        if is_shown(picture, template, job["any_currency"]):
            if not shown:
                windows.append({"start": at})
            shown[:] = [*shown[-1:], picture]
        else:  # donations of a queue follow each other with one empty frame between them
            close(at)
        if count % 30 == 0:
            progress(count * STEP)
    if not count:
        raise RuntimeError("no frames in the video")
    close(count * STEP)
    Path(job["out"]).write_text(json.dumps(windows), encoding="utf-8")
